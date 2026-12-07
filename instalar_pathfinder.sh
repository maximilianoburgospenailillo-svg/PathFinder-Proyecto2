#!/usr/bin/env bash
# =====================================================================
#  PathFinder - preparación de la Raspberry Pi 4 (Raspberry Pi OS 64 bits)
#  Uso:  bash instalar_pathfinder.sh
#  Ejecutar DENTRO de la carpeta donde copiaste el publish (ej: ~/pathfinder)
# =====================================================================
set -uo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
VOSK_VER="0.3.45"
MODELO="vosk-model-small-es-0.42"

ok()   { echo -e "\e[32m[OK]\e[0m $*"; }
warn() { echo -e "\e[33m[AVISO]\e[0m $*"; }
err()  { echo -e "\e[31m[ERROR]\e[0m $*"; }

echo "=============================================="
echo "  PathFinder - instalación en $DIR"
echo "=============================================="

# ---------------------------------------------------------------------
# 0. Arquitectura: OpenCvSharp solo tiene binarios ARM64
# ---------------------------------------------------------------------
ARCH="$(uname -m)"
if [ "$ARCH" != "aarch64" ]; then
  err "Tu sistema es '$ARCH' (32 bits). PathFinder necesita Raspberry Pi OS de 64 bits."
  err "Graba de nuevo la SD con Raspberry Pi Imager eligiendo 'Raspberry Pi OS (64-bit)'."
  exit 1
fi
ok "Sistema de 64 bits (aarch64)."

# Archivos con fin de línea de Windows rompen bash
sed -i 's/\r$//' "$DIR"/*.sh 2>/dev/null || true

# ---------------------------------------------------------------------
# 1. Paquetes del sistema
# ---------------------------------------------------------------------
echo; echo "== 1/6 Instalando paquetes (pide tu contraseña) =="
sudo apt-get update
sudo apt-get install -y espeak-ng alsa-utils v4l-utils unzip wget curl ffmpeg libgomp1 osmium-tool \
  || warn "Algún paquete base no se instaló."

# rpicam-vid, por si se usa la cámara de cinta CSI (PATHFINDER_CSI=1)
sudo apt-get install -y rpicam-apps 2>/dev/null || sudo apt-get install -y libcamera-apps 2>/dev/null || true

sudo usermod -aG video,audio,dialout "$USER"   # dialout: GPS y ESP32 por USB
ok "Paquetes listos."

# ---------------------------------------------------------------------
# 2. Vosk (reconocimiento de voz offline)
# ---------------------------------------------------------------------
echo; echo "== 2/6 Librería de reconocimiento de voz (Vosk) =="
if [ -f /usr/local/lib/libvosk.so ]; then
  ok "libvosk.so ya estaba instalada."
else
  TMP="$(mktemp -d)"
  if wget -q --show-progress -O "$TMP/vosk.zip" \
      "https://github.com/alphacep/vosk-api/releases/download/v${VOSK_VER}/vosk-linux-aarch64-${VOSK_VER}.zip"; then
    unzip -q "$TMP/vosk.zip" -d "$TMP"
    sudo cp "$TMP"/vosk-linux-aarch64-*/libvosk.so /usr/local/lib/
    sudo ldconfig
    ok "libvosk.so instalada en /usr/local/lib."
  else
    err "No se pudo descargar Vosk (¿hay internet?)."
  fi
  rm -rf "$TMP"
fi

# ---------------------------------------------------------------------
# 3. Modelo de voz en español (~40 MB)
# ---------------------------------------------------------------------
echo; echo "== 3/6 Modelo de voz en español =="
if [ -d "$DIR/modelo-vosk" ]; then
  ok "El modelo ya existe."
else
  TMP="$(mktemp -d)"
  if wget -q --show-progress -O "$TMP/modelo.zip" "https://alphacephei.com/vosk/models/${MODELO}.zip"; then
    unzip -q "$TMP/modelo.zip" -d "$TMP"
    mv "$TMP/$MODELO" "$DIR/modelo-vosk"
    ok "Modelo instalado en $DIR/modelo-vosk."
  else
    err "No se pudo descargar el modelo de voz."
  fi
  rm -rf "$TMP"
fi

# ---------------------------------------------------------------------
# 3b. Voz natural (Piper)
# ---------------------------------------------------------------------
echo; echo "== 3b Voz natural (Piper) =="
sudo apt-get install -y python3-venv python3-pip || warn "No se instaló python3-venv."

if [ -x "$DIR/piper-env/bin/python" ] && "$DIR/piper-env/bin/python" -c "import piper.http_server" 2>/dev/null; then
  ok "Piper ya estaba instalado."
else
  echo "Instalando Piper (puede tardar unos minutos)..."
  python3 -m venv "$DIR/piper-env" \
    && "$DIR/piper-env/bin/pip" install --upgrade pip -q \
    && "$DIR/piper-env/bin/pip" install 'piper-tts[http]' \
    && ok "Piper instalado." \
    || err "No se pudo instalar Piper. PathFinder usará espeak (voz robótica)."
fi

VOZ_DEF="es_MX-ald-medium"
mkdir -p "$DIR/voces"
if [ -f "$DIR/voces/$VOZ_DEF.onnx" ] && [ -f "$DIR/voces/$VOZ_DEF.onnx.json" ]; then
  ok "Voz $VOZ_DEF ya descargada."
else
  BASE="https://huggingface.co/rhasspy/piper-voices/resolve/main/es/es_MX/ald/medium"
  wget -q --show-progress -O "$DIR/voces/$VOZ_DEF.onnx"      "$BASE/$VOZ_DEF.onnx?download=true" \
  && wget -q --show-progress -O "$DIR/voces/$VOZ_DEF.onnx.json" "$BASE/$VOZ_DEF.onnx.json?download=true" \
  && ok "Voz $VOZ_DEF descargada." \
  || err "No se pudo descargar la voz."
fi

# ---------------------------------------------------------------------
# 4. Configuración (API key, cámara, micrófono)
# ---------------------------------------------------------------------
echo; echo "== 4/6 Configuración =="
if [ -f "$DIR/pathfinder.env" ]; then
  ok "pathfinder.env ya existe (edítalo con: nano $DIR/pathfinder.env)."
else
  read -rp "Pega tu GEMINI_API_KEY y presiona Enter: " KEY
  cat > "$DIR/pathfinder.env" <<EOF
GEMINI_API_KEY=$KEY
PATHFINDER_VOSK_MODEL=$DIR/modelo-vosk
# Número de cámara (/dev/videoN). 0 = primera webcam USB
PATHFINDER_CAMARA=0
# Micrófono ALSA: "default" o, por ejemplo, "plughw:1,0" (mira 'arecord -l')
PATHFINDER_MIC=default
# 1 = cámara de cinta CSI (usa rpicam-vid)
PATHFINDER_CSI=0
# Voz natural (archivo en la carpeta voces/, sin .onnx). Prueba otras con: bash probar_voces.sh
PATHFINDER_VOZ=es_MX-ald-medium
# Variantes extra de "oye pathfinder" tal como las escribe el micrófono, separadas por coma
PATHFINDER_ALIAS=
EOF
  chmod 600 "$DIR/pathfinder.env"
  ok "Creado pathfinder.env"
fi

# Agrega las opciones nuevas a un pathfinder.env antiguo
grep -q '^PATHFINDER_VOZ=' "$DIR/pathfinder.env"   || echo 'PATHFINDER_VOZ=es_MX-ald-medium' >> "$DIR/pathfinder.env"
grep -q '^PATHFINDER_ALIAS=' "$DIR/pathfinder.env" || echo 'PATHFINDER_ALIAS=' >> "$DIR/pathfinder.env"
# Navegación: cada cuántos segundos revisa la cámara buscando peligros (0 = apagado)
grep -q '^PATHFINDER_VIGILANCIA_SEG=' "$DIR/pathfinder.env" || echo 'PATHFINDER_VIGILANCIA_SEG=5' >> "$DIR/pathfinder.env"
# Correo de contacto que se envía a los servidores de OpenStreetMap (lo exigen sus políticas)
grep -q '^PATHFINDER_CONTACTO=' "$DIR/pathfinder.env" || echo 'PATHFINDER_CONTACTO=' >> "$DIR/pathfinder.env"
# ESP32: puerto USB (vacío = la busca sola) y si se dicen por voz sus obstáculos (0 = solo vibra)
grep -q '^PATHFINDER_ESP32=' "$DIR/pathfinder.env" || echo 'PATHFINDER_ESP32=' >> "$DIR/pathfinder.env"
grep -q '^PATHFINDER_VOZ_OBSTACULOS=' "$DIR/pathfinder.env" || echo 'PATHFINDER_VOZ_OBSTACULOS=1' >> "$DIR/pathfinder.env"
# Zona del mapa sin internet: Arica + Azapa + Lluta + costa (oeste,sur,este,norte)
grep -q '^PATHFINDER_BBOX=' "$DIR/pathfinder.env" || echo 'PATHFINDER_BBOX=-70.42,-18.63,-69.90,-18.32' >> "$DIR/pathfinder.env"
# Cámara: giro de la imagen (0/90/180/270, sentido del reloj) y versión NoIR (1 = sí)
grep -q '^PATHFINDER_ROTACION=' "$DIR/pathfinder.env" || echo 'PATHFINDER_ROTACION=0' >> "$DIR/pathfinder.env"
grep -q '^PATHFINDER_NOIR=' "$DIR/pathfinder.env" || echo 'PATHFINDER_NOIR=0' >> "$DIR/pathfinder.env"
# Modo sin GPS: largo de un paso de la persona, en metros (para estimar distancia con el MPU)
grep -q '^PATHFINDER_PASO_M=' "$DIR/pathfinder.env" || echo 'PATHFINDER_PASO_M=0.65' >> "$DIR/pathfinder.env"

# ---------------------------------------------------------------------
# 4b. Mapa de Arica para navegar sin internet + actualización semanal
# ---------------------------------------------------------------------
echo; echo "== 4b Mapa de Arica (sin internet) =="
chmod +x "$DIR/actualizar_mapa.sh" 2>/dev/null || true
if [ -f "$DIR/mapa/arica.osm" ]; then
  ok "Ya hay mapa ($(cat "$DIR/mapa/ultima_actualizacion.txt" 2>/dev/null || echo 'fecha desconocida'))."
else
  bash "$DIR/actualizar_mapa.sh" && ok "Mapa descargado." || warn "No se pudo bajar el mapa. Prueba después: ./actualizar_mapa.sh"
fi

mkdir -p "$HOME/.config/systemd/user"
cat > "$HOME/.config/systemd/user/pathfinder-mapa.service" <<EOF_MAPA
[Unit]
Description=PathFinder - actualizar mapa de Arica
After=network-online.target

[Service]
Type=oneshot
Nice=10
ExecStart=$DIR/actualizar_mapa.sh
EOF_MAPA
cat > "$HOME/.config/systemd/user/pathfinder-mapa.timer" <<EOF_MAPA
[Unit]
Description=PathFinder - actualizar el mapa una vez por semana (si hay wifi)

[Timer]
OnCalendar=Sun 04:00
RandomizedDelaySec=1h
Persistent=true

[Install]
WantedBy=timers.target
EOF_MAPA
sudo loginctl enable-linger "$USER" || true
systemctl --user daemon-reload
systemctl --user enable --now pathfinder-mapa.timer \
  && ok "Actualización semanal del mapa programada (domingos, si hay internet)." \
  || warn "No pude programar la actualización semanal (puedes correr ./actualizar_mapa.sh a mano)."

# ---------------------------------------------------------------------
# 5. Verificar el programa y la librería nativa de OpenCV
# ---------------------------------------------------------------------
echo; echo "== 5/6 Verificando el programa =="
if [ -f "$DIR/PathFinderApp" ]; then
  chmod +x "$DIR/PathFinderApp" "$DIR"/*.sh
  ok "PathFinderApp con permiso de ejecución."
else
  err "No está PathFinderApp en $DIR. Copia aquí el contenido de la carpeta 'publish'."
fi

# Restos de la versión con OpenCV (ya no se usan)
rm -f "$DIR"/libOpenCvSharpExtern.so "$DIR"/OpenCvSharp*.dll 2>/dev/null || true

command -v ffmpeg    >/dev/null && ok "ffmpeg instalado."    || err "Falta ffmpeg: sudo apt install ffmpeg"
command -v espeak-ng >/dev/null && ok "espeak-ng instalado." || err "Falta espeak-ng: sudo apt install espeak-ng"
command -v arecord   >/dev/null && ok "arecord instalado."   || err "Falta arecord: sudo apt install alsa-utils"
[ -f /usr/local/lib/libvosk.so ] && ok "libvosk.so instalada." || err "Falta libvosk.so (paso 2)."
[ -d "$DIR/modelo-vosk" ] && ok "Modelo de voz presente." || err "Falta el modelo de voz (paso 3)."
[ -x "$DIR/piper-env/bin/python" ] && ok "Piper instalado (voz natural)." || err "Falta Piper (paso 3b): se usará espeak."

echo; echo "Cámaras detectadas:"; v4l2-ctl --list-devices 2>/dev/null || echo "  (ninguna)"
echo; echo "Micrófonos detectados:"; arecord -l 2>/dev/null || echo "  (ninguno)"

# ---------------------------------------------------------------------
# 6. Inicio automático al encender (opcional)
# ---------------------------------------------------------------------
echo; echo "== 6/6 Inicio automático =="
read -rp "¿Quieres que PathFinder parta solo al encender la Raspberry? (s/n): " RESP
if [[ "$RESP" =~ ^[sS]$ ]]; then
  mkdir -p "$HOME/.config/systemd/user"
  cat > "$HOME/.config/systemd/user/pathfinder.service" <<EOF
[Unit]
Description=PathFinder - asistente visual
After=sound.target pipewire.service

[Service]
WorkingDirectory=$DIR
Environment=PATHFINDER_SIN_VENTANA=1
ExecStart=$DIR/ejecutar.sh
Restart=on-failure
RestartSec=5

[Install]
WantedBy=default.target
EOF
  sudo loginctl enable-linger "$USER"
  systemctl --user daemon-reload
  systemctl --user enable pathfinder.service
  ok "Servicio instalado. Comandos útiles:"
  echo "   systemctl --user start pathfinder     # iniciar"
  echo "   systemctl --user stop pathfinder      # detener"
  echo "   journalctl --user -u pathfinder -f    # ver lo que imprime"
fi

echo
ok "Listo. Reinicia una vez (sudo reboot) para que se apliquen los grupos video/audio."
echo "   Para probar a mano:  cd $DIR && ./ejecutar.sh"

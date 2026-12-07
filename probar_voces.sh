#!/usr/bin/env bash
# Descarga 3 voces en español y las hace hablar para que elijas la que más te guste.
# Uso: bash probar_voces.sh
cd "$(dirname "$0")" || exit 1
DIR="$(pwd)"
PIPER="$DIR/piper-env/bin/piper"
FRASE="Hola, soy PathFinder. Delante tuyo hay una puerta abierta a dos metros, y una silla a tu derecha."

if [ ! -x "$PIPER" ]; then
  echo "Primero instala Piper con: bash instalar_pathfinder.sh"
  exit 1
fi

mkdir -p voces

# nombre | ruta en Hugging Face | descripción
VOCES=(
  "es_MX-ald-medium|es/es_MX/ald/medium|Hombre, México (rápida)"
  "es_MX-claude-high|es/es_MX/claude/high|México, alta calidad (más lenta)"
  "es_AR-daniela-high|es/es_AR/daniela/high|Mujer, Argentina, alta calidad (más lenta)"
)

for v in "${VOCES[@]}"; do
  IFS='|' read -r NOMBRE RUTA DESC <<< "$v"
  BASE="https://huggingface.co/rhasspy/piper-voices/resolve/main/$RUTA"

  if [ ! -f "voces/$NOMBRE.onnx.json" ]; then
    echo "Descargando $NOMBRE..."
    wget -q --show-progress -O "voces/$NOMBRE.onnx"      "$BASE/$NOMBRE.onnx?download=true" &&
    wget -q --show-progress -O "voces/$NOMBRE.onnx.json" "$BASE/$NOMBRE.onnx.json?download=true" ||
    { echo "  (no se pudo descargar $NOMBRE)"; rm -f "voces/$NOMBRE.onnx"*; continue; }
  fi

  echo
  echo ">>> $NOMBRE — $DESC"
  INICIO=$(date +%s.%N)
  echo "$FRASE" | "$PIPER" -m "voces/$NOMBRE.onnx" -f /tmp/pathfinder_voz.wav 2>/dev/null
  FIN=$(date +%s.%N)
  awk -v a="$INICIO" -v b="$FIN" 'BEGIN { printf "    (tardó %.1f s en generarse)\n", b - a }'
  aplay -q /tmp/pathfinder_voz.wav
  sleep 1
done

echo
echo "Para elegir una:  nano $DIR/pathfinder.env"
echo "y cambia la línea PATHFINDER_VOZ=... por el nombre (ej: PATHFINDER_VOZ=es_AR-daniela-high)"

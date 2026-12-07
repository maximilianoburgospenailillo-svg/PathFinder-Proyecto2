#!/usr/bin/env bash
# =============================================================================
#  PathFinder - descarga o actualiza el mapa de Arica para navegar SIN internet
#
#  Qué hace:
#   1. Baja el mapa de Chile de OpenStreetMap (Geofabrik, gratis).
#   2. Recorta solo Arica: ciudad, Valle de Azapa, Valle de Lluta y la costa.
#   3. Deja solo lo que usa PathFinder (calles, veredas, cruces, lugares, direcciones).
#   4. Guarda el resultado en mapa/arica.osm. PathFinder lo detecta solo (aunque esté corriendo).
#
#  Uso:
#   ./actualizar_mapa.sh                 # descarga y actualiza
#   ./actualizar_mapa.sh chile.osm.pbf   # usa un archivo ya descargado (por ejemplo desde un pendrive)
#
#  Datos © colaboradores de OpenStreetMap, licencia ODbL.
# =============================================================================
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MAPA_DIR="$DIR/mapa"

# Zona (oeste,sur,este,norte). Se puede cambiar en pathfinder.env con PATHFINDER_BBOX.
# (se leen solo estas dos líneas: un error en otra parte de pathfinder.env no detiene el script)
leer_env() { [ -f "$DIR/pathfinder.env" ] && grep -E "^$1=" "$DIR/pathfinder.env" | tail -1 | cut -d= -f2- | tr -d ' "'"'"'' || true; }
BBOX="${PATHFINDER_BBOX:-$(leer_env PATHFINDER_BBOX)}"
BBOX="${BBOX:--70.42,-18.63,-69.90,-18.32}"
URL="${PATHFINDER_MAPA_URL:-$(leer_env PATHFINDER_MAPA_URL)}"
URL="${URL:-https://download.geofabrik.de/south-america/chile-latest.osm.pbf}"
FUENTE="${1:-}"

mkdir -p "$MAPA_DIR"
cd "$MAPA_DIR"

if ! command -v osmium >/dev/null 2>&1; then
  echo "[MAPA] Falta osmium. Instálalo con: sudo apt install -y osmium-tool"
  exit 1
fi

# Solo una actualización a la vez
exec 9>"$MAPA_DIR/.actualizando"
flock -n 9 || { echo "[MAPA] Ya hay una actualización en curso."; exit 0; }

limpiar() { rm -f "$MAPA_DIR/chile.osm.pbf.part" "$MAPA_DIR/arica.osm.pbf" "$MAPA_DIR/arica_nuevo.osm"; }
trap limpiar EXIT

if [ -z "$FUENTE" ]; then
  if ! curl -sfI --max-time 20 "$URL" >/dev/null; then
    echo "[MAPA] No hay internet (o Geofabrik no responde). Se mantiene el mapa actual."
    exit 0
  fi
  echo "[MAPA] Descargando el mapa de Chile (varios cientos de MB, puede tardar)..."
  curl -fL --retry 3 --retry-delay 10 -o chile.osm.pbf.part "$URL"
  mv -f chile.osm.pbf.part chile.osm.pbf
  FUENTE="$MAPA_DIR/chile.osm.pbf"
  BORRAR_FUENTE=1
else
  FUENTE="$(cd "$(dirname "$FUENTE")" && pwd)/$(basename "$FUENTE")"
  BORRAR_FUENTE=0
fi

echo "[MAPA] Recortando la zona de Arica ($BBOX)..."
osmium extract -b "$BBOX" --strategy=complete_ways "$FUENTE" -o arica.osm.pbf --overwrite

echo "[MAPA] Dejando solo lo que usa PathFinder..."
osmium tags-filter arica.osm.pbf \
  w/highway n/highway n/crossing n/barrier n/kerb \
  nw/name nw/addr:housenumber n/place r/name \
  -f osm -o arica_nuevo.osm --overwrite

# Reemplazo "atómico": PathFinder nunca ve un archivo a medio escribir
mv -f arica_nuevo.osm arica.osm
[ "$BORRAR_FUENTE" = "1" ] && rm -f chile.osm.pbf

# Apodos de lugares (se puede editar a mano)
if [ ! -f alias.txt ]; then
  cat > alias.txt <<'EOF'
# Apodos -> nombre en el mapa. Una línea por apodo:  apodo = nombre como aparece en OpenStreetMap
# Ejemplos:
# el morro = morro de arica
# la vega = terminal agropecuario
EOF
fi

date '+%d-%m-%Y %H:%M' > ultima_actualizacion.txt
echo "[MAPA] Listo: $MAPA_DIR/arica.osm ($(du -h arica.osm | cut -f1)). Datos © OpenStreetMap (ODbL)."

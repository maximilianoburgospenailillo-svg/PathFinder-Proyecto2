#!/usr/bin/env bash
# Ejecuta PathFinder cargando la configuración de pathfinder.env
cd "$(dirname "$0")" || exit 1

if [ -f pathfinder.env ]; then
  set -a
  # shellcheck disable=SC1091
  source pathfinder.env
  set +a
else
  echo "[AVISO] No existe pathfinder.env. Ejecuta primero: bash instalar_pathfinder.sh"
fi

# Cámara de cinta (CSI): con PATHFINDER_CSI=1 el programa usa rpicam-vid directamente
# (ya no se usa libcamerify: no se lleva bien con ffmpeg).

exec ./PathFinderApp "$@"

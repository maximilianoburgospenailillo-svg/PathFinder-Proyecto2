using System;
using System.Globalization;
using System.Linq;

namespace PathFinderApp
{
    /// <summary>
    /// Pruebas del mapa local desde la terminal, sin micrófono ni GPS:
    ///   ./ejecutar.sh --mapa                                 → resumen del mapa
    ///   ./ejecutar.sh --buscar "hospital"                     → busca un destino
    ///   ./ejecutar.sh --buscar "farmacia" -18.478,-70.312     → ... cerca de un punto
    ///   ./ejecutar.sh --donde -18.478,-70.312                 → "¿dónde estoy?"
    ///   ./ejecutar.sh --ruta -18.478,-70.312 -18.490,-70.300  → ruta con indicaciones
    ///   ./ejecutar.sh --origen "18 de septiembre con baquedano" → punto de partida sin GPS
    /// </summary>
    public static class PruebaMapa
    {
        public static bool Ejecutar(string[] args)
        {
            if (args.Length == 0 || args[0] is not ("--mapa" or "--buscar" or "--donde" or "--ruta" or "--origen"))
                return false;

            Console.WriteLine($"[MAPA] Leyendo {MapaLocal.RutaArchivo} ...");
            MapaLocal mapa;
            try
            {
                var reloj = System.Diagnostics.Stopwatch.StartNew();
                mapa = MapaLocal.Leer(MapaLocal.RutaArchivo);
                Console.WriteLine($"[MAPA] {mapa.KmDeVias:0} km caminables, {mapa.CantidadNodos} nodos, " +
                                  $"{mapa.Calles.Count} calles, {mapa.Lugares.Count} lugares, " +
                                  $"{mapa.Direcciones.Count} direcciones, {mapa.Sectores.Count} sectores " +
                                  $"({reloj.Elapsed.TotalSeconds:0.0} s).");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ERROR] {ex.Message}. ¿Corriste ./actualizar_mapa.sh?");
                return true;
            }

            try
            {
                switch (args[0])
                {
                    case "--buscar" when args.Length >= 2:
                    {
                        string consulta = NumerosEnTexto.Convertir(args[1]);
                        (double, double)? desde = args.Length >= 3 ? Punto(args[2]) : null;
                        var r = mapa.Buscar(consulta, desde?.Item1, desde?.Item2);
                        Console.WriteLine(r is { } l
                            ? $"Encontrado: {l.Nombre}  ({l.Lat.ToString("0.000000", CultureInfo.InvariantCulture)}," +
                              $"{l.Lon.ToString("0.000000", CultureInfo.InvariantCulture)})"
                            : "No encontrado.");
                        break;
                    }
                    case "--origen" when args.Length >= 2:
                    {
                        var r = mapa.BuscarOrigen(NumerosEnTexto.Convertir(args[1]));
                        Console.WriteLine(r is { } l
                            ? $"Partida: {l.Nombre}  ({l.Lat.ToString("0.000000", CultureInfo.InvariantCulture)}," +
                              $"{l.Lon.ToString("0.000000", CultureInfo.InvariantCulture)})"
                            : "No encontrado.");
                        break;
                    }
                    case "--donde" when args.Length >= 2:
                    {
                        var p = Punto(args[1]);
                        Console.WriteLine(mapa.DescribirPosicion(p.Lat, p.Lon));
                        break;
                    }
                    case "--ruta" when args.Length >= 3:
                    {
                        var a = Punto(args[1]);
                        var b = Punto(args[2]);
                        Ruta ruta = mapa.CalcularRuta(a.Lat, a.Lon, b.Lat, b.Lon, Array.Empty<(double, double)>());
                        Console.WriteLine($"Ruta de {Navegador.TextoDistancia(ruta.LargoM)}, " +
                                          $"unos {Math.Max(1, Math.Round(ruta.TiempoS / 60))} min. Puntos: {ruta.Forma.Count}");
                        foreach (Maniobra m in ruta.Maniobras)
                            Console.WriteLine($"  [{ruta.Acumulado[m.IndiceInicio],6:0} m] tipo {m.Tipo,2}: {m.Instruccion}" +
                                              (m.LargoM > 0 ? $"  (luego {m.LargoM:0} m, {m.Cuadras} cuadras)" : ""));
                        Console.WriteLine($"  Esquinas en la ruta: {string.Join(", ", ruta.Esquinas.Select(e => e.ToString("0")))} m");
                        foreach (string frase in Navegador.TramosSinGps(ruta))
                            Console.WriteLine($"  Sin GPS: {frase}");
                        foreach (PuntoSensible s in ruta.Sensibles)
                            Console.WriteLine($"  [{ruta.Acumulado[s.IndiceRuta],6:0} m] ¡{s.Descripcion}!" +
                                              (s.AvisoAlLlegar != null ? $" → {s.AvisoAlLlegar}" : ""));
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ERROR] {ex.Message}");
            }
            return true;
        }

        private static (double Lat, double Lon) Punto(string s)
        {
            string[] p = s.Split(',', StringSplitOptions.TrimEntries);
            return (double.Parse(p[0], CultureInfo.InvariantCulture), double.Parse(p[1], CultureInfo.InvariantCulture));
        }
    }
}

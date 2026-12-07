using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace PathFinderApp
{
    // =========================================================================
    //  Piezas del mapa
    // =========================================================================

    /// <summary>Una calle, vereda o sendero por donde se puede caminar (un "way" de OSM).</summary>
    public sealed class ViaMapa
    {
        public string? Nombre;
        public string Highway = "";
        public float Factor = 1f;          // multiplica el largo: <1 se prefiere, >1 se evita
        public float ExtraPorTramo;        // metros "de castigo" por tramo (escaleras, cruces sin señalizar)
        public bool Peatonal;              // vereda, sendero, escalera (no es calzada de autos)
        public bool Escalera, SinVereda;
        public Dictionary<string, string> Tags = new();
    }

    public sealed class LugarMapa
    {
        public string Nombre = "";
        public string? Categoria;          // "hospital", "farmacia"... (en español)
        public int Peso;                   // importancia: 3 hospital/universidad ... 0 edificio
        public string? Calle;              // addr:street, si viene
        public bool EsZona;                // pueblo, población, villa (no se usa para "junto a")
        public double Lat, Lon;
        public List<string[]> Variantes = new();   // tokens de name, alt_name, short_name...
        public string[] TokensCategoria = Array.Empty<string>();
    }

    public sealed class SectorMapa
    {
        public string Nombre = "";
        public string Tipo = "";           // city, town, village, hamlet, suburb, neighbourhood, residential
        public double Lat, Lon;
    }

    public sealed class DireccionMapa
    {
        public string Calle = "";
        public string CalleNorm = "";
        public int Numero;
        public string NumeroTexto = "";
        public double Lat, Lon;
    }

    /// <summary>Nodo con algo importante: cruce, semáforo, bolardo, portón, solera.</summary>
    public sealed class EspecialMapa
    {
        public double Lat, Lon;
        public int Nodo = -1;              // índice en el grafo, o -1 si no está en una vía caminable
        public Dictionary<string, string> Tags = new();
    }

    public sealed class ObraMapa
    {
        public List<(double Lat, double Lon)> Puntos = new();
        public Dictionary<string, string> Tags = new();
    }

    public sealed class CalleMapa
    {
        public string Nombre = "";
        public string[] Tokens = Array.Empty<string>();
        public List<int> Nodos = new();
    }

    // =========================================================================
    //  Mapa de Arica guardado en la Raspberry (archivo OpenStreetMap .osm)
    // =========================================================================

    /// <summary>
    /// Carga mapa/arica.osm (lo genera actualizar_mapa.sh) y arma:
    ///  - el grafo peatonal (nodos + tramos) para calcular rutas con A*,
    ///  - los lugares con nombre y las direcciones, para buscar destinos,
    ///  - los sectores (poblaciones, villas, pueblos), para decir "dónde estoy",
    ///  - los cruces, semáforos, bolardos y obras, para los avisos de la ruta.
    /// Todo queda en memoria: no se necesita internet para navegar.
    /// </summary>
    public sealed partial class MapaLocal
    {
        // ---------------- Grafo (formato compacto "CSR") ----------------
        internal double[] NLat = Array.Empty<double>(), NLon = Array.Empty<double>();
        internal int[] Primer = Array.Empty<int>();     // arcos del nodo i: [Primer[i], Primer[i+1])
        internal int[] ArcDest = Array.Empty<int>();
        internal int[] ArcSeg = Array.Empty<int>();
        internal float[] PenalNodo = Array.Empty<float>();
        internal EspecialMapa?[] EspecialDeNodo = Array.Empty<EspecialMapa?>();

        // Tramos (segmento entre dos nodos consecutivos de una vía)
        internal int[] SegA = Array.Empty<int>(), SegB = Array.Empty<int>(), SegVia = Array.Empty<int>();
        internal float[] SegLargo = Array.Empty<float>();
        internal readonly List<ViaMapa> Vias = new();

        // ---------------- Datos para buscar y avisar ----------------
        internal readonly List<EspecialMapa> Especiales = new();
        internal readonly List<ObraMapa> Obras = new();
        public readonly List<LugarMapa> Lugares = new();
        public readonly List<SectorMapa> Sectores = new();
        public readonly List<DireccionMapa> Direcciones = new();
        public readonly Dictionary<string, CalleMapa> Calles = new();

        // Índice espacial: celdas de ~160 m con los tramos que pasan por cada una
        private const double Celda = 0.0015;
        private readonly Dictionary<long, List<int>> celdas = new();

        public string Archivo { get; private set; } = "";
        public DateTime FechaArchivoUtc { get; private set; }
        public int CantidadNodos => NLat.Length;
        public double KmDeVias { get; private set; }

        // =====================================================================
        //  Carga en segundo plano + recarga cuando el script actualiza el archivo
        // =====================================================================

        private static volatile MapaLocal? actual;
        private static readonly TaskCompletionSource<bool> primeraCarga =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static int iniciado;

        /// <summary>El mapa cargado, o null si todavía no hay (o no existe el archivo).</summary>
        public static MapaLocal? Actual => actual;

        public static string RutaArchivo =>
            Environment.GetEnvironmentVariable("PATHFINDER_MAPA") is { Length: > 0 } r
                ? r
                : Path.Combine(AppContext.BaseDirectory, "mapa", "arica.osm");

        /// <summary>Empieza a cargar el mapa sin bloquear el arranque y revisa cada 10 min si cambió.</summary>
        public static void IniciarCarga()
        {
            if (Interlocked.Exchange(ref iniciado, 1) == 1) return;

            var hilo = new Thread(() =>
            {
                CargarSiCambio();
                primeraCarga.TrySetResult(actual != null);
                while (true)
                {
                    Thread.Sleep(TimeSpan.FromMinutes(10));
                    CargarSiCambio();
                }
            })
            { IsBackground = true, Name = "PathFinder-Mapa", Priority = ThreadPriority.BelowNormal };
            hilo.Start();
        }

        /// <summary>Espera (máx. N s) a que termine la primera carga. Devuelve el mapa o null.</summary>
        public static async Task<MapaLocal?> ObtenerAsync(int maxSegundos = 60)
        {
            if (actual != null || iniciado == 0) return actual;
            await Task.WhenAny(primeraCarga.Task, Task.Delay(TimeSpan.FromSeconds(maxSegundos)));
            return actual;
        }

        private static void CargarSiCambio()
        {
            string archivo = RutaArchivo;
            try
            {
                if (!File.Exists(archivo))
                {
                    if (actual == null)
                        Console.WriteLine($"[MAPA] No encontré {archivo}. Descárgalo con ./actualizar_mapa.sh " +
                                          "(mientras tanto uso los servicios por internet).");
                    return;
                }

                DateTime fecha = File.GetLastWriteTimeUtc(archivo);
                if (actual != null && actual.Archivo == archivo && actual.FechaArchivoUtc == fecha) return;

                var reloj = Stopwatch.StartNew();
                MapaLocal nuevo = Leer(archivo);
                nuevo.FechaArchivoUtc = fecha;
                bool recarga = actual != null;
                actual = nuevo; // las rutas en curso siguen usando su propia copia de la forma

                Console.WriteLine($"[MAPA] {(recarga ? "Mapa actualizado" : "Mapa local listo")}: " +
                                  $"{nuevo.KmDeVias:0} km caminables, {nuevo.Calles.Count} calles, " +
                                  $"{nuevo.Lugares.Count} lugares, {nuevo.Direcciones.Count} direcciones " +
                                  $"({reloj.Elapsed.TotalSeconds:0.0} s). Datos del {fecha.ToLocalTime():dd-MM-yyyy}.");
                GC.Collect();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MAPA] No pude leer {archivo}: {ex.Message}");
            }
        }

        // =====================================================================
        //  Lectura del archivo .osm (XML) en una sola pasada
        // =====================================================================

        public static MapaLocal Leer(string archivo)
        {
            var m = new MapaLocal { Archivo = archivo };

            var idNodo = new Dictionary<long, int>(400_000);
            var lat = new List<double>(400_000);
            var lon = new List<double>(400_000);
            var especialesOsm = new List<(int IdxOsm, EspecialMapa E)>();
            var viasRuteables = new List<(List<int> Nodos, int Via)>();
            var centroWay = new Dictionary<long, (double Lat, double Lon)>();

            var ajustes = new XmlReaderSettings
            {
                IgnoreWhitespace = true,
                IgnoreComments = true,
                DtdProcessing = DtdProcessing.Ignore
            };

            using XmlReader xr = XmlReader.Create(archivo, ajustes);
            var refs = new List<long>();
            var miembros = new List<(string Tipo, long Ref)>();

            while (xr.Read())
            {
                if (xr.NodeType != XmlNodeType.Element) continue;

                switch (xr.Name)
                {
                    case "node":
                    {
                        long id = long.Parse(xr.GetAttribute("id")!, CultureInfo.InvariantCulture);
                        double la = double.Parse(xr.GetAttribute("lat")!, CultureInfo.InvariantCulture);
                        double lo = double.Parse(xr.GetAttribute("lon")!, CultureInfo.InvariantCulture);
                        int idx = lat.Count;
                        idNodo[id] = idx;
                        lat.Add(la);
                        lon.Add(lo);

                        Dictionary<string, string>? tags = LeerHijos(xr, "node", null, null);
                        if (tags == null) break;

                        m.RegistrarConTags(tags, la, lo, esVia: false);
                        if (EsEspecial(tags))
                            especialesOsm.Add((idx, new EspecialMapa { Lat = la, Lon = lo, Tags = tags }));
                        break;
                    }

                    case "way":
                    {
                        long id = long.Parse(xr.GetAttribute("id")!, CultureInfo.InvariantCulture);
                        refs.Clear();
                        Dictionary<string, string> tags = LeerHijos(xr, "way", refs, null) ?? new();

                        var nodos = new List<int>(refs.Count);
                        foreach (long r in refs)
                            if (idNodo.TryGetValue(r, out int ix)) nodos.Add(ix);
                        if (nodos.Count == 0) break;

                        double cLat = 0, cLon = 0;
                        foreach (int ix in nodos) { cLat += lat[ix]; cLon += lon[ix]; }
                        cLat /= nodos.Count;
                        cLon /= nodos.Count;
                        centroWay[id] = (cLat, cLon);
                        if (tags.Count == 0) break;

                        ViaMapa? via = ViaCaminable(tags);
                        if (via != null && nodos.Count >= 2)
                        {
                            m.Vias.Add(via);
                            viasRuteables.Add((nodos, m.Vias.Count - 1));
                        }
                        else if (Valor(tags, "highway") == "construction" || Valor(tags, "construction") != "")
                        {
                            m.Obras.Add(new ObraMapa
                            {
                                Tags = tags,
                                Puntos = nodos.Select(ix => (lat[ix], lon[ix])).ToList()
                            });
                        }

                        // Las calles no se registran como "lugar" (van al índice de calles)
                        if (via == null || Valor(tags, "highway") == "pedestrian" && Valor(tags, "area") == "yes")
                            m.RegistrarConTags(tags, cLat, cLon, esVia: true);
                        break;
                    }

                    case "relation":
                    {
                        miembros.Clear();
                        Dictionary<string, string>? tags = LeerHijos(xr, "relation", null, miembros);
                        if (tags == null || Valor(tags, "type") != "multipolygon") break;

                        double cLat = 0, cLon = 0;
                        int n = 0;
                        foreach (var (tipo, r) in miembros)
                        {
                            if (tipo == "way" && centroWay.TryGetValue(r, out var c))
                            {
                                cLat += c.Lat;
                                cLon += c.Lon;
                                n++;
                            }
                        }
                        if (n > 0) m.RegistrarConTags(tags, cLat / n, cLon / n, esVia: true);
                        break;
                    }
                }
            }

            m.ArmarGrafo(lat, lon, viasRuteables, especialesOsm);
            return m;
        }

        /// <summary>Lee las etiquetas &lt;tag&gt; (y &lt;nd&gt; / &lt;member&gt;) de un elemento. Null si no tiene tags.</summary>
        private static Dictionary<string, string>? LeerHijos(XmlReader xr, string fin,
            List<long>? refs, List<(string Tipo, long Ref)>? miembros)
        {
            if (xr.IsEmptyElement) return null;

            Dictionary<string, string>? tags = null;
            while (xr.Read())
            {
                if (xr.NodeType == XmlNodeType.EndElement && xr.Name == fin) break;
                if (xr.NodeType != XmlNodeType.Element) continue;

                switch (xr.Name)
                {
                    case "tag":
                        tags ??= new Dictionary<string, string>();
                        string? k = xr.GetAttribute("k");
                        if (k != null) tags[k] = xr.GetAttribute("v") ?? "";
                        break;
                    case "nd" when refs != null:
                        refs.Add(long.Parse(xr.GetAttribute("ref")!, CultureInfo.InvariantCulture));
                        break;
                    case "member" when miembros != null:
                        miembros.Add((xr.GetAttribute("type") ?? "",
                                      long.Parse(xr.GetAttribute("ref")!, CultureInfo.InvariantCulture)));
                        break;
                }
            }
            return tags;
        }

        // =====================================================================
        //  Qué se puede caminar y cuánto "cuesta"
        // =====================================================================

        /// <summary>
        /// Decide si una vía sirve para caminar y cuánto conviene. Mismas ideas del perfil "blind"
        /// que usábamos en Valhalla: preferir veredas, evitar pasajes, accesos de autos, escaleras,
        /// calles de servicio, huellas de tierra y avenidas sin vereda.
        /// </summary>
        internal static ViaMapa? ViaCaminable(Dictionary<string, string> t)
        {
            string hw = Valor(t, "highway");
            if (hw == "") return null;

            string foot = Valor(t, "foot"), access = Valor(t, "access");
            if (foot is "no" or "private" or "use_sidepath") return null;
            bool pieExplicito = foot is "yes" or "designated" or "permissive";
            if (access is "no" or "private" && !pieExplicito) return null;

            var v = new ViaMapa { Highway = hw, Tags = t };
            string nombre = Valor(t, "name");
            v.Nombre = nombre != "" ? nombre : null;

            switch (hw)
            {
                case "footway":
                    v.Peatonal = true;
                    v.Factor = Valor(t, "footway") == "sidewalk" ? 0.8f : 0.9f;
                    break;
                case "pedestrian":
                case "corridor":
                case "platform":
                    v.Peatonal = true;
                    v.Factor = 0.9f;
                    break;
                case "path":
                    v.Peatonal = true;
                    v.Factor = Valor(t, "surface") is "dirt" or "sand" or "ground" or "gravel" or "earth" or "grass"
                        ? 1.5f : 0.95f;
                    break;
                case "steps":
                    v.Peatonal = true;
                    v.Escalera = true;
                    v.Factor = 1f;
                    v.ExtraPorTramo = 60;        // como el step_penalty de Valhalla
                    break;
                case "living_street":
                    v.Factor = 1.1f;
                    break;
                case "residential":
                case "unclassified":
                case "road":
                    v.Factor = 1f;
                    break;
                case "tertiary": case "tertiary_link":
                case "secondary": case "secondary_link":
                case "primary": case "primary_link":
                    v.Factor = 1.1f;             // avenidas: más tránsito
                    break;
                case "trunk": case "trunk_link":
                    v.Factor = 2f;
                    break;
                case "service":
                    v.Factor = Valor(t, "service") switch
                    {
                        "alley" => 5f,           // pasaje estrecho
                        "driveway" => 10f,       // acceso de autos
                        "parking_aisle" => 3f,
                        _ => 2f
                    };
                    break;
                case "track":
                    v.Factor = 3f;
                    break;
                case "cycleway":
                    v.Factor = pieExplicito ? 1f : 1.3f;
                    break;
                case "bridleway":
                    if (!pieExplicito) return null;
                    v.Factor = 1.5f;
                    break;
                default:
                    return null;                 // autopistas, obras, propuestas, etc.
            }

            if (!v.Peatonal)
            {
                string vereda = Valor(t, "sidewalk");
                if (vereda is "both" or "left" or "right" or "yes")
                    v.Factor *= 0.9f;
                else if (vereda is "no" or "none")
                {
                    v.Factor *= 1.5f;
                    v.SinVereda = true;
                }
                else if (vereda == "separate")
                    v.Factor *= 1.3f;            // mejor usar la vereda dibujada aparte
            }

            // Cruces dibujados como tramo (footway=crossing)
            if (Valor(t, "footway") == "crossing" || hw == "crossing")
            {
                string cr = Valor(t, "crossing");
                v.ExtraPorTramo += cr switch
                {
                    "traffic_signals" => 0f,
                    "unmarked" => 20f,
                    _ => 5f
                };
            }

            return v;
        }

        private static bool EsEspecial(Dictionary<string, string> t)
        {
            string hw = Valor(t, "highway");
            string barrier = Valor(t, "barrier");
            return hw is "crossing" or "traffic_signals" ||
                   Valor(t, "crossing") != "" ||
                   barrier is "bollard" or "gate" or "kerb" or "block" ||
                   Valor(t, "kerb") == "raised";
        }

        private static float PenalizacionNodo(Dictionary<string, string> t)
        {
            string barrier = Valor(t, "barrier");
            if (barrier == "gate") return 30;
            if (barrier is "bollard" or "block") return 3;
            if (barrier == "kerb" || Valor(t, "kerb") == "raised")
                return Valor(t, "kerb") is "lowered" or "flush" ? 0 : 10;
            return 0;
        }

        // =====================================================================
        //  Lugares, direcciones y sectores
        // =====================================================================

        private void RegistrarConTags(Dictionary<string, string> t, double la, double lo, bool esVia)
        {
            // Sectores: ciudad, pueblos, poblaciones y villas
            string place = Valor(t, "place");
            string nombre = Valor(t, "name");
            if (nombre != "" &&
                (place is "city" or "town" or "village" or "hamlet" or "suburb" or "neighbourhood" or "quarter" or "isolated_dwelling" ||
                 Valor(t, "landuse") == "residential"))
            {
                Sectores.Add(new SectorMapa
                {
                    Nombre = nombre,
                    Tipo = place != "" ? place : "residential",
                    Lat = la,
                    Lon = lo
                });
            }

            // Direcciones con número
            string numero = Valor(t, "addr:housenumber");
            string calleDir = Valor(t, "addr:street");
            if (numero != "" && calleDir != "")
            {
                string digitos = new string(numero.TakeWhile(char.IsDigit).ToArray());
                if (int.TryParse(digitos, out int n))
                {
                    Direcciones.Add(new DireccionMapa
                    {
                        Calle = calleDir,
                        CalleNorm = string.Join(" ", TextoMapa.Tokens(calleDir)),
                        Numero = n,
                        NumeroTexto = numero,
                        Lat = la,
                        Lon = lo
                    });
                }
            }

            // Lugares con nombre (o marca)
            var (esLugar, categoria, peso) = CategoriaDe(t);
            string nombreLugar = nombre != "" ? nombre : Valor(t, "brand");
            if (!esLugar || nombreLugar == "") return;

            var lugar = new LugarMapa
            {
                Nombre = nombreLugar,
                Categoria = categoria,
                Peso = peso,
                Calle = calleDir != "" ? (numero != "" ? $"{calleDir} {numero}" : calleDir) : null,
                EsZona = place is "city" or "town" or "village" or "hamlet" or "suburb" or "neighbourhood" or "quarter" ||
                         Valor(t, "landuse") == "residential",
                Lat = la,
                Lon = lo,
                TokensCategoria = categoria != null ? TextoMapa.Tokens(categoria) : Array.Empty<string>()
            };
            foreach (string clave in new[] { "name", "alt_name", "short_name", "official_name", "old_name", "brand", "name:es" })
            {
                string v = Valor(t, clave);
                if (v == "") continue;
                foreach (string parte in v.Split(';'))
                {
                    string[] tok = TextoMapa.Tokens(parte);
                    if (tok.Length > 0) lugar.Variantes.Add(tok);
                }
            }
            if (lugar.Variantes.Count > 0) Lugares.Add(lugar);
        }

        /// <summary>¿Es un lugar al que alguien querría ir? + categoría en español + importancia.</summary>
        private static (bool EsLugar, string? Categoria, int Peso) CategoriaDe(Dictionary<string, string> t)
        {
            string amenity = Valor(t, "amenity");
            if (amenity != "")
            {
                return amenity switch
                {
                    "hospital" => (true, "hospital", 3),
                    "clinic" => (true, "clinica consultorio", 2),
                    "doctors" => (true, "consultorio medico", 1),
                    "dentist" => (true, "dentista", 1),
                    "pharmacy" => (true, "farmacia", 1),
                    "university" => (true, "universidad", 3),
                    "college" => (true, "instituto", 2),
                    "school" => (true, "colegio escuela liceo", 2),
                    "kindergarten" => (true, "jardin infantil", 1),
                    "bank" => (true, "banco", 1),
                    "atm" => (true, "cajero", 0),
                    "police" => (true, "carabineros comisaria", 2),
                    "fire_station" => (true, "bomberos", 2),
                    "townhall" => (true, "municipalidad", 2),
                    "post_office" => (true, "correos", 1),
                    "bus_station" => (true, "terminal buses", 3),
                    "place_of_worship" => (true, "iglesia", 1),
                    "restaurant" => (true, "restaurante", 0),
                    "fast_food" => (true, "comida rapida", 0),
                    "cafe" => (true, "cafe cafeteria", 0),
                    "bar" or "pub" => (true, "bar", 0),
                    "marketplace" => (true, "feria mercado", 2),
                    "library" => (true, "biblioteca", 1),
                    "cinema" => (true, "cine", 1),
                    "theatre" or "arts_centre" => (true, "teatro", 1),
                    "courthouse" => (true, "tribunal", 1),
                    "fuel" => (true, "bencinera", 0),
                    "community_centre" or "social_centre" => (true, "sede social", 1),
                    "social_facility" => (true, "centro social", 1),
                    "public_building" => (true, "edificio publico", 1),
                    "parking" or "bench" or "waste_basket" or "toilets" or "drinking_water" => (false, null, 0),
                    _ => (true, null, 0)
                };
            }

            string shop = Valor(t, "shop");
            if (shop != "")
            {
                return shop switch
                {
                    "supermarket" => (true, "supermercado", 2),
                    "mall" => (true, "mall", 3),
                    "department_store" => (true, "tienda multitienda", 1),
                    "convenience" => (true, "almacen", 0),
                    "bakery" => (true, "panaderia", 0),
                    "hardware" or "doityourself" => (true, "ferreteria", 1),
                    "optician" => (true, "optica", 0),
                    "clothes" => (true, "tienda ropa", 0),
                    _ => (true, "tienda", 0)
                };
            }

            string leisure = Valor(t, "leisure");
            if (leisure != "")
            {
                return leisure switch
                {
                    "park" => (true, "parque plaza", 1),
                    "playground" => (true, "juegos", 0),
                    "stadium" => (true, "estadio", 2),
                    "sports_centre" or "fitness_centre" => (true, "gimnasio polideportivo", 1),
                    "pitch" => (true, "cancha", 0),
                    "swimming_pool" => (true, "piscina", 1),
                    _ => (true, null, 0)
                };
            }

            string tourism = Valor(t, "tourism");
            if (tourism != "")
            {
                return tourism switch
                {
                    "museum" => (true, "museo", 2),
                    "hotel" or "hostel" or "guest_house" or "motel" => (true, "hotel hostal", 1),
                    "viewpoint" => (true, "mirador", 1),
                    "attraction" => (true, "atraccion", 1),
                    "information" => (false, null, 0),
                    _ => (true, null, 0)
                };
            }

            string place = Valor(t, "place");
            if (place == "square") return (true, "plaza", 1);
            if (place is "city" or "town" or "village" or "hamlet" or "suburb" or "neighbourhood" or "quarter")
                return (true, null, 2);

            string natural = Valor(t, "natural");
            if (natural == "beach") return (true, "playa", 2);
            if (natural is "peak" or "hill") return (true, "cerro", 1);
            if (natural is "bay" or "cape" or "cliff" or "valley") return (true, null, 1);

            if (Valor(t, "historic") != "") return (true, "monumento historico", 1);
            if (Valor(t, "healthcare") != "") return (true, "salud", 1);
            if (Valor(t, "office") is string of && of != "")
                return (true, of == "government" ? "oficina publica" : "oficina", 0);
            if (Valor(t, "railway") is "station" or "halt" || Valor(t, "public_transport") == "station")
                return (true, "estacion", 1);
            if (Valor(t, "building") != "") return (true, null, 0);
            if (Valor(t, "landuse") == "residential") return (true, "poblacion villa", 1);

            return (false, null, 0);
        }

        // =====================================================================
        //  Grafo
        // =====================================================================

        private void ArmarGrafo(List<double> lat, List<double> lon,
                                List<(List<int> Nodos, int Via)> viasRuteables,
                                List<(int IdxOsm, EspecialMapa E)> especialesOsm)
        {
            // Solo los nodos que usan las vías caminables pasan al grafo
            var aGrafo = new Dictionary<int, int>();
            var gLat = new List<double>();
            var gLon = new List<double>();
            int AGrafo(int osm)
            {
                if (!aGrafo.TryGetValue(osm, out int g))
                {
                    g = gLat.Count;
                    aGrafo[osm] = g;
                    gLat.Add(lat[osm]);
                    gLon.Add(lon[osm]);
                }
                return g;
            }

            var segA = new List<int>();
            var segB = new List<int>();
            var segVia = new List<int>();
            var segLargo = new List<float>();
            double total = 0;

            foreach (var (nodos, via) in viasRuteables)
            {
                ViaMapa v = Vias[via];
                for (int i = 0; i + 1 < nodos.Count; i++)
                {
                    int a = AGrafo(nodos[i]), b = AGrafo(nodos[i + 1]);
                    if (a == b) continue;
                    float largo = (float)Geo.Distancia(gLat[a], gLon[a], gLat[b], gLon[b]);
                    segA.Add(a);
                    segB.Add(b);
                    segVia.Add(via);
                    segLargo.Add(largo);
                    total += largo;

                    if (v.Nombre != null)
                    {
                        string clave = string.Join(" ", TextoMapa.Tokens(v.Nombre));
                        if (clave != "")
                        {
                            if (!Calles.TryGetValue(clave, out CalleMapa? c))
                            {
                                c = new CalleMapa { Nombre = v.Nombre, Tokens = TextoMapa.Tokens(v.Nombre) };
                                Calles[clave] = c;
                            }
                            if (i == 0) c.Nodos.Add(a);
                            c.Nodos.Add(b);
                        }
                    }
                }
            }

            int n = gLat.Count;
            NLat = gLat.ToArray();
            NLon = gLon.ToArray();
            SegA = segA.ToArray();
            SegB = segB.ToArray();
            SegVia = segVia.ToArray();
            SegLargo = segLargo.ToArray();
            KmDeVias = total / 1000;

            // Arcos en ambos sentidos (a pie no hay calles de un solo sentido)
            var grado = new int[n + 1];
            for (int s = 0; s < SegA.Length; s++) { grado[SegA[s]]++; grado[SegB[s]]++; }
            Primer = new int[n + 1];
            for (int i = 0; i < n; i++) Primer[i + 1] = Primer[i] + grado[i];
            ArcDest = new int[Primer[n]];
            ArcSeg = new int[Primer[n]];
            var pos = (int[])Primer.Clone();
            for (int s = 0; s < SegA.Length; s++)
            {
                int a = SegA[s], b = SegB[s];
                ArcDest[pos[a]] = b; ArcSeg[pos[a]++] = s;
                ArcDest[pos[b]] = a; ArcSeg[pos[b]++] = s;
            }

            // Cruces, semáforos y barreras: en el grafo (si están sobre una vía) o sueltos
            PenalNodo = new float[n];
            EspecialDeNodo = new EspecialMapa?[n];
            foreach (var (osm, e) in especialesOsm)
            {
                if (aGrafo.TryGetValue(osm, out int g))
                {
                    e.Nodo = g;
                    EspecialDeNodo[g] = e;
                    PenalNodo[g] = PenalizacionNodo(e.Tags);
                }
                Especiales.Add(e);
            }

            // Índice espacial de tramos
            for (int s = 0; s < SegA.Length; s++)
            {
                int a = SegA[s], b = SegB[s];
                int y0 = (int)Math.Floor(Math.Min(NLat[a], NLat[b]) / Celda), y1 = (int)Math.Floor(Math.Max(NLat[a], NLat[b]) / Celda);
                int x0 = (int)Math.Floor(Math.Min(NLon[a], NLon[b]) / Celda), x1 = (int)Math.Floor(Math.Max(NLon[a], NLon[b]) / Celda);
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        long k = Clave(y, x);
                        if (!celdas.TryGetValue(k, out List<int>? l)) celdas[k] = l = new List<int>(4);
                        l.Add(s);
                    }
            }
        }

        private static long Clave(int y, int x) => ((long)y << 32) | (uint)x;

        internal int Grado(int nodo) => Primer[nodo + 1] - Primer[nodo];

        /// <summary>Tramo más cercano a un punto (dentro de maxM metros), con la fracción t y la distancia.</summary>
        internal (int Seg, double T, double Dist) TramoMasCercano(double la, double lo, double maxM,
                                                                  Func<int, bool>? sirve = null)
        {
            int cy = (int)Math.Floor(la / Celda), cx = (int)Math.Floor(lo / Celda);
            int radio = (int)Math.Ceiling(maxM / 160.0) + 1;

            int mejor = -1;
            double mejorD = double.MaxValue, mejorT = 0;
            for (int y = cy - radio; y <= cy + radio; y++)
                for (int x = cx - radio; x <= cx + radio; x++)
                {
                    if (!celdas.TryGetValue(Clave(y, x), out List<int>? l)) continue;
                    foreach (int s in l)
                    {
                        if (sirve != null && !sirve(s)) continue;
                        double d = Geo.DistanciaASegmento(la, lo,
                            NLat[SegA[s]], NLon[SegA[s]], NLat[SegB[s]], NLon[SegB[s]], out double t);
                        if (d < mejorD) { mejorD = d; mejor = s; mejorT = t; }
                    }
                }

            return mejor >= 0 && mejorD <= maxM ? (mejor, mejorT, mejorD) : (-1, 0, double.MaxValue);
        }

        /// <summary>Todos los tramos que pasan a menos de r metros de un punto.</summary>
        internal IEnumerable<int> TramosCerca(double la, double lo, double r)
        {
            int cy = (int)Math.Floor(la / Celda), cx = (int)Math.Floor(lo / Celda);
            int radio = (int)Math.Ceiling(r / 160.0);
            var vistos = new HashSet<int>();
            for (int y = cy - radio; y <= cy + radio; y++)
                for (int x = cx - radio; x <= cx + radio; x++)
                {
                    if (!celdas.TryGetValue(Clave(y, x), out List<int>? l)) continue;
                    foreach (int s in l)
                    {
                        if (!vistos.Add(s)) continue;
                        double d = Geo.DistanciaASegmento(la, lo,
                            NLat[SegA[s]], NLon[SegA[s]], NLat[SegB[s]], NLon[SegB[s]], out _);
                        if (d <= r) yield return s;
                    }
                }
        }

        internal static string Valor(Dictionary<string, string> t, string clave) =>
            t.TryGetValue(clave, out string? v) ? v : "";
    }

    // =========================================================================
    //  Texto: normalizar para comparar nombres ("Av. Santa María" ~ "avenida santa maria")
    // =========================================================================

    internal static class TextoMapa
    {
        private static readonly HashSet<string> Vacias = new()
        {
            "el", "la", "los", "las", "de", "del", "al", "a", "en", "y", "e", "por", "para",
            "un", "una", "lo", "calle", "avenida", "pasaje", "numero", "nro", "num"
        };

        private static readonly Dictionary<string, string> Abreviaturas = new()
        {
            ["av"] = "avenida", ["avda"] = "avenida", ["pje"] = "pasaje", ["psje"] = "pasaje",
            ["pza"] = "plaza", ["hosp"] = "hospital", ["dr"] = "doctor", ["dra"] = "doctora",
            ["sta"] = "santa", ["sto"] = "santo", ["gral"] = "general", ["cdte"] = "comandante",
            ["pdte"] = "presidente", ["univ"] = "universidad", ["esc"] = "escuela", ["n"] = "numero",
            ["supermercados"] = "supermercado", ["farmacias"] = "farmacia"
        };

        /// <summary>Minúsculas, sin tildes ni signos, y separa números pegados a letras ("n°500" → "n 500").</summary>
        public static string Normalizar(string s)
        {
            var sb = new StringBuilder(s.Length + 8);
            char previo = ' ';
            foreach (char c0 in s.ToLowerInvariant())
            {
                char c = c0 switch
                {
                    'á' or 'à' or 'ä' or 'â' or 'ã' => 'a',
                    'é' or 'è' or 'ë' or 'ê' => 'e',
                    'í' or 'ì' or 'ï' or 'î' => 'i',
                    'ó' or 'ò' or 'ö' or 'ô' or 'õ' => 'o',
                    'ú' or 'ù' or 'ü' or 'û' => 'u',
                    'ñ' => 'n',
                    'ç' => 'c',
                    _ => c0
                };
                if (!char.IsLetterOrDigit(c)) c = ' ';
                if (c != ' ' && previo != ' ' && char.IsDigit(c) != char.IsDigit(previo)) sb.Append(' ');
                sb.Append(c);
                previo = c;
            }
            return string.Join(" ", sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }

        /// <summary>Palabras útiles para comparar (sin artículos ni "calle"/"avenida").</summary>
        public static string[] Tokens(string s)
        {
            var res = new List<string>();
            foreach (string p in Normalizar(s).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string t = Abreviaturas.TryGetValue(p, out string? largo) ? largo : p;
                if (!Vacias.Contains(t)) res.Add(t);
            }
            return res.ToArray();
        }

        public static int Levenshtein(string a, string b)
        {
            if (a == b) return 0;
            if (a.Length == 0) return b.Length;
            if (b.Length == 0) return a.Length;
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int costo = a[i - 1] == b[j - 1] ? 0 : 1;
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + costo);
                }
                (prev, cur) = (cur, prev);
            }
            return prev[b.Length];
        }
    }
}

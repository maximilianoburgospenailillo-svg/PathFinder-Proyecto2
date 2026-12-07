using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PathFinderApp
{
    // =========================================================================
    //  Modelos
    // =========================================================================

    public sealed class Maniobra
    {
        /// <summary>Cuántas esquinas hay desde esta indicación hasta la siguiente (-1 = no se sabe).</summary>
        public int Cuadras = -1;
        public int Tipo;                 // 1-3 = inicio, 4-6 = destino, 10 = derecha, 15 = izquierda...
        public string Instruccion = "";  // texto completo
        public string? Alerta;           // "Gira a la derecha en Calle X."
        public string? Antes;            // se dice justo antes del giro
        public string? Despues;          // se dice después del giro ("Continúa por 200 metros.")
        public double LargoM;            // largo del tramo que empieza en esta maniobra
        public int IndiceInicio;         // índice en la forma de la ruta
        public double? RumboDespues;     // hacia dónde hay que caminar (grados)
        public string? Calle;
    }

    public sealed class PuntoSensible
    {
        public string Tipo = "";                          // cruce, escalera, sin_vereda, pasaje, obra, barrera, semaforo
        public string Descripcion = "";                   // "Paso de cebra sin semáforo" (+ " en 20 metros.")
        public string? AvisoAlLlegar;                     // se dice a ~6 m (solo cruces): cómo cruzar
        public List<(double Lat, double Lon)> Puntos = new();
        public int IndiceRuta;                            // dónde queda dentro de la ruta
        public bool AvisoLejos, AvisoCerca;
    }

    public sealed class Ruta
    {
        public List<(double Lat, double Lon)> Forma = new();
        public List<double> Acumulado = new();            // metros recorridos hasta cada punto de la forma
        public List<Maniobra> Maniobras = new();
        public List<PuntoSensible> Sensibles = new();
        public double LargoM;
        public double TiempoS;
        public bool Local;                                // calculada con el mapa de la Raspberry (sin internet)
        /// <summary>Distancia desde el inicio (m) de cada esquina por la que pasa la ruta (para guiar por cuadras).</summary>
        public List<double> Esquinas = new();
        /// <summary>Nombre de la calle que cruza en cada esquina (null si no tiene nombre).</summary>
        public List<string?> EsquinasCalle = new();

        /// <summary>
        /// Cuadras entre dos puntos de la ruta (metros desde el inicio). Si el tramo termina en un giro,
        /// esa esquina siempre cuenta (aunque el mapa no la marque como cruce).
        /// </summary>
        public int CuadrasEntre(double desde, double hasta, bool terminaEnGiro) =>
            Esquinas.Count(e => e > desde + 5 && e < hasta - 10) + (terminaEnGiro ? 1 : 0);
    }

    // =========================================================================
    //  Geometría básica sobre la Tierra
    // =========================================================================

    public static class Geo
    {
        private const double R = 6371000;

        public static double Distancia(double lat1, double lon1, double lat2, double lon2)
        {
            double dLat = Rad(lat2 - lat1), dLon = Rad(lon2 - lon1);
            double h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                       Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(h)));
        }

        /// <summary>Rumbo de A hacia B en grados (0 = norte, 90 = este).</summary>
        public static double Rumbo(double lat1, double lon1, double lat2, double lon2)
        {
            double y = Math.Sin(Rad(lon2 - lon1)) * Math.Cos(Rad(lat2));
            double x = Math.Cos(Rad(lat1)) * Math.Sin(Rad(lat2)) -
                       Math.Sin(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Cos(Rad(lon2 - lon1));
            return (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360;
        }

        /// <summary>Cuánto hay que girar desde "actual" para quedar en "objetivo": + derecha, − izquierda.</summary>
        public static double DiferenciaAngulo(double actual, double objetivo)
        {
            double d = (objetivo - actual + 540) % 360 - 180;
            return d;
        }

        /// <summary>
        /// Distancia (m) de P al segmento AB y fracción t (0..1) del punto más cercano.
        /// Usa una proyección plana local: suficiente para distancias de calles.
        /// </summary>
        public static double DistanciaASegmento(double pLat, double pLon,
            double aLat, double aLon, double bLat, double bLon, out double t)
        {
            double k = Math.Cos(Rad(pLat)) * 111320;
            double ax = (aLon - pLon) * k, ay = (aLat - pLat) * 110540;
            double bx = (bLon - pLon) * k, by = (bLat - pLat) * 110540;
            double dx = bx - ax, dy = by - ay;
            double largo2 = dx * dx + dy * dy;

            t = largo2 < 1e-9 ? 0 : Math.Clamp(-(ax * dx + ay * dy) / largo2, 0, 1);
            double cx = ax + t * dx, cy = ay + t * dy;
            return Math.Sqrt(cx * cx + cy * cy);
        }

        private static double Rad(double g) => g * Math.PI / 180;
    }

    // =========================================================================
    //  Cálculo de rutas: mapa local (A*, sin internet). Si todavía no hay mapa
    //  descargado, se usa Valhalla + Overpass por internet como respaldo.
    // =========================================================================

    public sealed class ServicioRutas : IDisposable
    {
        private readonly HttpClient http = ServiciosMapa.CrearCliente(25);

        /// <summary>
        /// Ruta peatonal con el perfil "blind" de Valhalla: anuncia calles que se cruzan,
        /// escaleras, puentes, portones, bolardos y semáforos de los cruces peatonales.
        /// Además se castigan pasajes, accesos de autos, escaleras y calles de servicio
        /// (normalmente estrechas y sin vereda), y se prefieren las veredas.
        /// </summary>
        public async Task<Ruta> CalcularAsync(double lat0, double lon0, double lat1, double lon1,
                                              IReadOnlyList<(double Lat, double Lon)> zonasEvitar)
        {
            MapaLocal? mapa = await MapaLocal.ObtenerAsync();
            if (mapa != null)
                return await Task.Run(() => mapa.CalcularRuta(lat0, lon0, lat1, lon1, zonasEvitar));

            Console.WriteLine("[RUTA] Sin mapa local: uso Valhalla por internet.");
            return await CalcularEnLineaAsync(lat0, lon0, lat1, lon1, zonasEvitar);
        }

        private async Task<Ruta> CalcularEnLineaAsync(double lat0, double lon0, double lat1, double lon1,
                                                      IReadOnlyList<(double Lat, double Lon)> zonasEvitar)
        {
            if (!ServiciosMapa.Habilitados)
                throw new InvalidOperationException("los servicios de mapas están desactivados");

            var poligonos = zonasEvitar.Select(z => CuadradoAlrededor(z.Lat, z.Lon, 15)).ToList();

            var cuerpo = new Dictionary<string, object>
            {
                ["locations"] = new object[]
                {
                    new { lat = lat0, lon = lon0, type = "break" },
                    new { lat = lat1, lon = lon1, type = "break" }
                },
                ["costing"] = "pedestrian",
                ["costing_options"] = new
                {
                    pedestrian = new
                    {
                        type = "blind",
                        walking_speed = 3.6,      // km/h: más realista para calcular tiempos
                        sidewalk_factor = 0.8,    // preferir calles con vereda
                        walkway_factor = 0.9,     // preferir senderos peatonales
                        alley_factor = 5.0,       // evitar pasajes estrechos
                        driveway_factor = 10.0,   // evitar accesos de autos
                        step_penalty = 60,        // evitar escaleras si hay alternativa
                        service_penalty = 30,     // calles de servicio: estrechas y sin vereda
                        service_factor = 2.0,
                        use_living_streets = 0.3,
                        use_tracks = 0.0,
                        use_ferry = 0.0
                    }
                },
                ["directions_options"] = new { units = "kilometers", language = "es-ES" },
                ["language"] = "es-ES"
            };
            if (poligonos.Count > 0)
                cuerpo["exclude_polygons"] = poligonos;

            await ServiciosMapa.RespetarLimiteAsync("valhalla");
            using var contenido = new StringContent(JsonSerializer.Serialize(cuerpo), Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await http.PostAsync($"{ServiciosMapa.UrlValhalla}/route", contenido);
            string json = await resp.Content.ReadAsStringAsync();

            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement raiz = doc.RootElement;

            if (!resp.IsSuccessStatusCode || !raiz.TryGetProperty("trip", out JsonElement trip))
            {
                string error = raiz.TryGetProperty("error", out JsonElement e) ? e.GetString() ?? "" : $"HTTP {(int)resp.StatusCode}";
                Console.WriteLine($"[RUTA] Valhalla respondió: {json}");
                throw new InvalidOperationException(error);
            }

            JsonElement pierna = trip.GetProperty("legs")[0];
            var ruta = new Ruta { Forma = DecodificarPolyline6(pierna.GetProperty("shape").GetString() ?? "") };

            ruta.Acumulado.Add(0);
            for (int i = 1; i < ruta.Forma.Count; i++)
                ruta.Acumulado.Add(ruta.Acumulado[i - 1] + Geo.Distancia(
                    ruta.Forma[i - 1].Lat, ruta.Forma[i - 1].Lon, ruta.Forma[i].Lat, ruta.Forma[i].Lon));

            ruta.LargoM = ruta.Acumulado.Count > 0 ? ruta.Acumulado[^1] : 0;
            ruta.TiempoS = trip.TryGetProperty("summary", out JsonElement s) && s.TryGetProperty("time", out JsonElement tt)
                ? tt.GetDouble() : ruta.LargoM / 1.0;

            foreach (JsonElement m in pierna.GetProperty("maneuvers").EnumerateArray())
            {
                string? Texto(string campo) =>
                    m.TryGetProperty(campo, out JsonElement v) && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

                ruta.Maniobras.Add(new Maniobra
                {
                    Tipo = m.TryGetProperty("type", out JsonElement tp) ? tp.GetInt32() : 0,
                    Instruccion = Texto("instruction") ?? "",
                    Alerta = Texto("verbal_transition_alert_instruction"),
                    Antes = Texto("verbal_pre_transition_instruction"),
                    Despues = Texto("verbal_post_transition_instruction"),
                    LargoM = m.TryGetProperty("length", out JsonElement lg) ? lg.GetDouble() * 1000 : 0,
                    IndiceInicio = Math.Min(m.GetProperty("begin_shape_index").GetInt32(), ruta.Forma.Count - 1),
                    RumboDespues = m.TryGetProperty("bearing_after", out JsonElement ba) ? ba.GetDouble() : null,
                    Calle = m.TryGetProperty("street_names", out JsonElement sn) && sn.GetArrayLength() > 0
                        ? sn[0].GetString() : null
                });
            }

            Console.WriteLine($"[RUTA] {ruta.LargoM:0} m, {ruta.Maniobras.Count} indicaciones. {ServiciosMapa.Atribucion}");
            return ruta;
        }

        /// <summary>
        /// Busca en OpenStreetMap lo que es delicado para una persona ciega a lo largo de la ruta:
        /// cruces (con o sin semáforo, sonoro, botón, baldosa podotáctil), escaleras, bolardos,
        /// soleras altas, obras, tramos sin vereda y pasajes estrechos.
        /// </summary>
        public async Task AgregarPuntosSensiblesAsync(Ruta ruta)
        {
            if (ruta.Local) return; // el mapa local ya los agregó al calcular la ruta
            if (!ServiciosMapa.Habilitados || ruta.Forma.Count < 2) return;

            // Se toma un punto cada ~25 m de la ruta (máx. 120) para la consulta
            var muestra = new List<(double Lat, double Lon)> { ruta.Forma[0] };
            double ultimo = 0;
            for (int i = 1; i < ruta.Forma.Count; i++)
            {
                if (ruta.Acumulado[i] - ultimo >= 25 || i == ruta.Forma.Count - 1)
                {
                    muestra.Add(ruta.Forma[i]);
                    ultimo = ruta.Acumulado[i];
                }
            }
            if (muestra.Count > 120)
            {
                int paso = (int)Math.Ceiling(muestra.Count / 120.0);
                muestra = muestra.Where((_, i) => i % paso == 0 || i == muestra.Count - 1).ToList();
            }
            string coords = string.Join(",", muestra.Select(p => $"{ServiciosMapa.Num(p.Lat)},{ServiciosMapa.Num(p.Lon)}"));

            string consulta =
                "[out:json][timeout:20];(" +
                $"node(around:15,{coords})[\"highway\"=\"crossing\"];" +
                $"node(around:15,{coords})[\"crossing\"];" +
                $"node(around:15,{coords})[\"highway\"=\"traffic_signals\"];" +
                $"way(around:10,{coords})[\"highway\"=\"steps\"];" +
                $"node(around:6,{coords})[\"barrier\"~\"^(bollard|gate|kerb|block)$\"];" +
                $"node(around:6,{coords})[\"kerb\"=\"raised\"];" +
                $"way(around:10,{coords})[\"highway\"=\"construction\"];" +
                $"way(around:6,{coords})[\"sidewalk\"~\"^(no|none)$\"];" +
                $"way(around:6,{coords})[\"service\"=\"alley\"];" +
                ");out geom tags;";

            await ServiciosMapa.RespetarLimiteAsync("overpass");
            using var contenido = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("data", consulta) });
            using HttpResponseMessage resp = await http.PostAsync(ServiciosMapa.UrlOverpass, contenido);
            if (!resp.IsSuccessStatusCode)
            {
                Console.WriteLine($"[RUTA] Overpass respondió HTTP {(int)resp.StatusCode}; sigo sin puntos sensibles.");
                return;
            }

            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var semaforos = new List<(double Lat, double Lon)>();

            foreach (JsonElement el in doc.RootElement.GetProperty("elements").EnumerateArray())
            {
                var tags = new Dictionary<string, string>();
                if (el.TryGetProperty("tags", out JsonElement t))
                    foreach (JsonProperty p in t.EnumerateObject())
                        tags[p.Name] = p.Value.GetString() ?? "";

                var puntos = new List<(double Lat, double Lon)>();
                if (el.TryGetProperty("lat", out JsonElement la) && el.TryGetProperty("lon", out JsonElement lo))
                    puntos.Add((la.GetDouble(), lo.GetDouble()));
                if (el.TryGetProperty("geometry", out JsonElement geom))
                    foreach (JsonElement g in geom.EnumerateArray())
                        puntos.Add((g.GetProperty("lat").GetDouble(), g.GetProperty("lon").GetDouble()));
                if (puntos.Count == 0) continue;

                // Semáforos de autos: solo si no hay un cruce peatonal ya mapeado al lado (se revisa al final)
                if (Valor(tags, "highway") == "traffic_signals" && !tags.ContainsKey("crossing"))
                {
                    semaforos.Add(puntos[0]);
                    continue;
                }

                PuntoSensible? ps = Clasificar(tags);
                if (ps == null) continue;
                ps.Puntos = puntos;
                AgregarSinDuplicar(ruta, ps);
            }

            CompletarSensibles(ruta, semaforos);
        }

        /// <summary>
        /// Semáforos sin cruce peatonal mapeado al lado = "Cruce con semáforo".
        /// Luego ubica cada punto dentro de la ruta y los ordena (para avisar solo lo que viene).
        /// </summary>
        internal static void CompletarSensibles(Ruta ruta, List<(double Lat, double Lon)> semaforos)
        {
            foreach (var s in semaforos)
            {
                bool yaHayCruce = ruta.Sensibles.Any(p => p.Tipo == "cruce" &&
                    p.Puntos.Any(q => Geo.Distancia(q.Lat, q.Lon, s.Lat, s.Lon) < 20));
                if (!yaHayCruce)
                {
                    AgregarSinDuplicar(ruta, new PuntoSensible
                    {
                        Tipo = "cruce",
                        Descripcion = "Cruce con semáforo",
                        AvisoAlLlegar = "Espera la luz verde y escucha el tránsito.",
                        Puntos = new List<(double, double)> { s }
                    });
                }
            }

            foreach (PuntoSensible p in ruta.Sensibles)
                p.IndiceRuta = p.Puntos.Select(q => IndiceMasCercano(ruta, q.Lat, q.Lon)).Min();

            ruta.Sensibles.Sort((a, b) => a.IndiceRuta.CompareTo(b.IndiceRuta));
            Console.WriteLine($"[RUTA] Puntos sensibles en la ruta: {ruta.Sensibles.Count} " +
                              $"({string.Join(", ", ruta.Sensibles.GroupBy(p => p.Tipo).Select(g => $"{g.Count()} {g.Key}"))}).");
        }

        /// <summary>
        /// Frases cortas: la descripción se dice como "{Descripcion} en 20 metros." y, en los cruces,
        /// al llegar se dice cómo cruzar (AvisoAlLlegar).
        /// </summary>
        internal static PuntoSensible? Clasificar(Dictionary<string, string> tags)
        {
            string highway = Valor(tags, "highway");
            string crossing = Valor(tags, "crossing");

            if (highway == "crossing" || crossing != "")
            {
                if (crossing == "no") return null;

                bool semaforo = crossing == "traffic_signals" || Valor(tags, "crossing:signals") == "yes";
                bool boton = Valor(tags, "button_operated") == "yes";
                string d;
                string alLlegar;

                if (semaforo)
                {
                    d = Valor(tags, "traffic_signals:sound") == "yes" ? "Cruce con semáforo sonoro" : "Cruce con semáforo";
                    if (boton) d += " y botón";
                    alLlegar = boton ? "Presiona el botón y espera la luz verde." : "Espera la luz verde y escucha el tránsito.";
                }
                else if (crossing == "unmarked")
                {
                    d = "Cruce sin señalizar";
                    alLlegar = "Escucha bien el tránsito antes de cruzar.";
                }
                else
                {
                    d = "Paso de cebra sin semáforo";
                    alLlegar = "Escucha el tránsito antes de cruzar.";
                }

                if (Valor(tags, "crossing:island") == "yes") alLlegar += " Hay una isla al medio.";

                return new PuntoSensible { Tipo = "cruce", Descripcion = d, AvisoAlLlegar = alLlegar };
            }

            if (highway == "steps")
            {
                string d = int.TryParse(Valor(tags, "step_count"), out int n) && n > 0
                    ? $"Escalera de {n} escalones" : "Escalera";
                if (Valor(tags, "handrail") == "yes" || Valor(tags, "handrail:left") == "yes" || Valor(tags, "handrail:right") == "yes")
                    d += " con pasamanos";
                return new PuntoSensible { Tipo = "escalera", Descripcion = d };
            }

            string barrier = Valor(tags, "barrier");
            if (barrier == "bollard" || barrier == "block")
                return new PuntoSensible { Tipo = "barrera", Descripcion = "Postes bajos" };
            if (barrier == "gate")
                return new PuntoSensible { Tipo = "barrera", Descripcion = "Portón" };
            if (barrier == "kerb" || Valor(tags, "kerb") == "raised")
            {
                if (Valor(tags, "kerb") is "lowered" or "flush") return null; // rebaje: no es peligro
                return new PuntoSensible { Tipo = "barrera", Descripcion = "Solera alta" };
            }

            if (highway == "construction")
                return new PuntoSensible { Tipo = "obra", Descripcion = "Obra" };

            if (Valor(tags, "sidewalk") is "no" or "none")
                return new PuntoSensible { Tipo = "sin_vereda", Descripcion = "Tramo sin vereda" };

            if (Valor(tags, "service") == "alley")
                return new PuntoSensible { Tipo = "pasaje", Descripcion = "Pasaje estrecho" };

            return null;
        }

        internal static void AgregarSinDuplicar(Ruta ruta, PuntoSensible nuevo)
        {
            // Dos elementos del mismo tipo a menos de 12 m se consideran el mismo lugar
            bool repetido = ruta.Sensibles.Any(p => p.Tipo == nuevo.Tipo &&
                p.Puntos.Any(a => nuevo.Puntos.Any(b => Geo.Distancia(a.Lat, a.Lon, b.Lat, b.Lon) < 12)));
            if (!repetido) ruta.Sensibles.Add(nuevo);
        }

        public static int IndiceMasCercano(Ruta ruta, double lat, double lon)
        {
            int mejor = 0;
            double dMin = double.MaxValue;
            for (int i = 0; i < ruta.Forma.Count; i++)
            {
                double d = Geo.Distancia(lat, lon, ruta.Forma[i].Lat, ruta.Forma[i].Lon);
                if (d < dMin) { dMin = d; mejor = i; }
            }
            return mejor;
        }

        private static string Valor(Dictionary<string, string> tags, string clave) =>
            tags.TryGetValue(clave, out string? v) ? v : "";

        /// <summary>Cuadrado de "mitad" metros alrededor de un punto, como anillo [lon, lat] cerrado.</summary>
        private static double[][] CuadradoAlrededor(double lat, double lon, double mitad)
        {
            double dLat = mitad / 110540.0;
            double dLon = mitad / (111320.0 * Math.Cos(lat * Math.PI / 180));
            return new[]
            {
                new[] { lon - dLon, lat - dLat }, new[] { lon + dLon, lat - dLat },
                new[] { lon + dLon, lat + dLat }, new[] { lon - dLon, lat + dLat },
                new[] { lon - dLon, lat - dLat }
            };
        }

        /// <summary>Decodifica la forma de Valhalla (polyline con 6 decimales).</summary>
        public static List<(double Lat, double Lon)> DecodificarPolyline6(string s)
        {
            var res = new List<(double Lat, double Lon)>();
            int i = 0;
            long lat = 0, lon = 0;
            while (i < s.Length)
            {
                lat += Siguiente(s, ref i);
                lon += Siguiente(s, ref i);
                res.Add((lat / 1e6, lon / 1e6));
            }
            return res;
        }

        private static long Siguiente(string s, ref int i)
        {
            long resultado = 0;
            int corrimiento = 0;
            int b;
            do
            {
                b = s[i++] - 63;
                resultado |= (long)(b & 0x1f) << corrimiento;
                corrimiento += 5;
            } while (b >= 0x20 && i < s.Length);
            return (resultado & 1) != 0 ? ~(resultado >> 1) : resultado >> 1;
        }

        public void Dispose() => http.Dispose();
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PathFinderApp
{
    /// <summary>
    /// Lee la posición del GPS NEO-6M a través de gpsd (localhost:2947):
    /// latitud, longitud, velocidad y rumbo de avance.
    /// Además traduce posiciones a direcciones y nombres de lugares a coordenadas:
    /// con el mapa local de Arica (sin internet) y, solo si no hay mapa descargado, con Nominatim.
    /// </summary>
    public sealed class GpsService : IDisposable
    {
        private static readonly TimeSpan PosicionVigente = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan DireccionVigente = TimeSpan.FromMinutes(2);
        private const double DistanciaParaReusar = 25; // metros

        private readonly Thread hilo;
        private readonly HttpClient http;
        private volatile bool activo = true;
        private TcpClient? cliente;

        private readonly object lockPos = new object();
        private double lat, lon;
        private double? velocidad; // m/s
        private double? rumbo;     // grados (0 = norte, 90 = este)
        private DateTime fixUtc = DateTime.MinValue;

        private readonly object lockDir = new object();
        private (double Lat, double Lon, DateTime Cuando, string Texto)? ultimaDireccion;
        private readonly Dictionary<string, (string Nombre, double Lat, double Lon)?> cacheLugares = new();

        public GpsService()
        {
            http = ServiciosMapa.CrearCliente(10);
            hilo = new Thread(Ciclo) { IsBackground = true, Name = "PathFinder-GPS" };
            hilo.Start();
        }

        /// <summary>True si hay una posición GPS de los últimos 15 s.</summary>
        public bool TienePosicion(out double latitud, out double longitud)
        {
            return ObtenerLectura(out latitud, out longitud, out _, out _);
        }

        /// <summary>Posición + velocidad (m/s) + rumbo (grados) si el usuario se está moviendo.</summary>
        public bool ObtenerLectura(out double latitud, out double longitud, out double? vel, out double? rum)
        {
            lock (lockPos)
            {
                latitud = lat;
                longitud = lon;
                vel = velocidad;
                rum = rumbo;
                return DateTime.UtcNow - fixUtc < PosicionVigente;
            }
        }

        public string? UltimaDireccionConocida
        {
            get
            {
                lock (lockDir)
                {
                    if (ultimaDireccion is { } d && DateTime.UtcNow - d.Cuando < TimeSpan.FromMinutes(10))
                        return d.Texto;
                    return null;
                }
            }
        }

        // =====================================================================
        //  Lectura de gpsd
        // =====================================================================

        private void Ciclo()
        {
            bool avisado = false;
            bool teniaFix = false;

            while (activo)
            {
                try
                {
                    using var c = new TcpClient();
                    c.Connect("127.0.0.1", 2947);
                    cliente = c;

                    using NetworkStream stream = c.GetStream();
                    using var lector = new StreamReader(stream);
                    using var escritor = new StreamWriter(stream) { AutoFlush = true };
                    escritor.Write("?WATCH={\"enable\":true,\"json\":true};\n");

                    Console.WriteLine("[GPS] Conectado a gpsd. Esperando señal de satélites...");
                    avisado = false;

                    string? linea;
                    while (activo && (linea = lector.ReadLine()) != null)
                    {
                        bool hayFix = Procesar(linea);
                        if (hayFix && !teniaFix)
                        {
                            TienePosicion(out double la, out double lo);
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                "[GPS] Posición obtenida: {0:F5}, {1:F5}", la, lo));
                        }
                        if (hayFix) teniaFix = true;
                    }
                }
                catch (Exception ex)
                {
                    if (!activo) break; // se está cerrando PathFinder: el corte de la conexión es esperado
                    if (!avisado)
                    {
                        Console.WriteLine($"[GPS] No pude conectarme a gpsd ({ex.Message}). " +
                                          "¿Está instalado y corriendo? Reintento cada 5 s.");
                        avisado = true;
                    }
                }

                if (activo) Thread.Sleep(5000);
            }
        }

        private bool Procesar(string linea)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(linea);
                JsonElement r = doc.RootElement;

                if (!r.TryGetProperty("class", out JsonElement clase) || clase.GetString() != "TPV")
                    return false;

                // mode: 0/1 = sin posición, 2 = 2D, 3 = 3D
                int modo = r.TryGetProperty("mode", out JsonElement m) ? m.GetInt32() : 0;
                if (modo < 2 ||
                    !r.TryGetProperty("lat", out JsonElement la) ||
                    !r.TryGetProperty("lon", out JsonElement lo))
                    return false;

                lock (lockPos)
                {
                    lat = la.GetDouble();
                    lon = lo.GetDouble();
                    velocidad = r.TryGetProperty("speed", out JsonElement v) ? v.GetDouble() : null;
                    // El rumbo solo tiene sentido si la persona se está moviendo
                    rumbo = r.TryGetProperty("track", out JsonElement t) && velocidad > 0.3 ? t.GetDouble() : null;
                    fixUtc = DateTime.UtcNow;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        // =====================================================================
        //  Dirección hablada ("¿dónde estoy?")
        // =====================================================================

        public async Task<string> DescribirUbicacionAsync()
        {
            if (!TienePosicion(out double la, out double lo))
                return "Todavía no tengo señal GPS. Intenta en un lugar más abierto, lejos de techos.";

            lock (lockDir)
            {
                if (ultimaDireccion is { } d &&
                    DateTime.UtcNow - d.Cuando < DireccionVigente &&
                    Geo.Distancia(la, lo, d.Lat, d.Lon) < DistanciaParaReusar)
                    return d.Texto;
            }

            // Siempre primero el mapa local (sin internet)
            MapaLocal? mapa = await MapaLocal.ObtenerAsync(20);
            if (mapa != null)
            {
                string local = mapa.DescribirPosicion(la, lo);
                lock (lockDir) { ultimaDireccion = (la, lo, DateTime.UtcNow, local); }
                return local;
            }

            if (!ServiciosMapa.Habilitados)
                return "Tengo tu posición GPS, pero no tengo el mapa descargado.";

            try
            {
                await ServiciosMapa.RespetarLimiteAsync("nominatim");
                string url = $"{ServiciosMapa.UrlNominatim}/reverse?format=jsonv2" +
                             $"&lat={ServiciosMapa.Num(la)}&lon={ServiciosMapa.Num(lo)}" +
                             "&zoom=18&addressdetails=1&accept-language=es";

                string json = await http.GetStringAsync(url);
                string texto = ArmarFrase(json);

                lock (lockDir) { ultimaDireccion = (la, lo, DateTime.UtcNow, texto); }
                return texto;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[GPS] No pude obtener la dirección: {ex.Message}");
                return "Tengo tu posición GPS, pero no pude averiguar la dirección. Revisa la conexión a internet.";
            }
        }

        private static string ArmarFrase(string json)
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement r = doc.RootElement;

            if (!r.TryGetProperty("address", out JsonElement a))
                return "No pude reconocer en qué calle estás.";

            string? Campo(params string[] nombres)
            {
                foreach (string n in nombres)
                    if (a.TryGetProperty(n, out JsonElement v) && !string.IsNullOrWhiteSpace(v.GetString()))
                        return v.GetString();
                return null;
            }

            string? calle = Campo("road", "pedestrian", "footway", "path");
            string? numero = Campo("house_number");
            string? lugar = Campo("amenity", "shop", "building", "university", "school");
            string? sector = Campo("neighbourhood", "suburb", "quarter", "residential");
            string? ciudad = Campo("city", "town", "village", "municipality");

            string frase = calle != null ? $"Estás en {calle}" : "Estás";
            if (numero != null) frase += $", cerca del número {numero}";
            if (lugar != null) frase += $", junto a {lugar}";
            if (sector != null) frase += $", sector {sector}";
            if (ciudad != null) frase += calle != null || sector != null ? $", en {ciudad}" : $" en {ciudad}";

            return frase == "Estás" ? "No pude reconocer en qué calle estás." : frase + ".";
        }

        // =====================================================================
        //  Búsqueda de destinos ("llévame a la plaza Colón")
        // =====================================================================

        /// <summary>
        /// Busca un lugar por nombre, priorizando los cercanos a la posición actual.
        /// Solo se llama cuando el usuario lo pide (nunca de forma periódica) y se guarda en caché.
        /// </summary>
        public async Task<(string Nombre, double Lat, double Lon)?> BuscarLugarAsync(string consulta)
        {
            bool hayPos = TienePosicion(out double la, out double lo);

            // Siempre primero el mapa local (sin internet). Es rápido, así que no se guarda en caché:
            // "farmacia" debe dar la más cercana a donde estás AHORA.
            MapaLocal? mapa = await MapaLocal.ObtenerAsync();
            if (mapa != null)
                return mapa.Buscar(consulta, hayPos ? la : null, hayPos ? lo : null);

            string clave = consulta.Trim().ToLowerInvariant();
            lock (cacheLugares)
            {
                if (cacheLugares.TryGetValue(clave, out var guardado))
                    return guardado;
            }

            if (!ServiciosMapa.Habilitados) return null;
            Console.WriteLine("[GPS] Sin mapa local: busco el lugar por internet.");

            // 1° intento: solo dentro de ~13 km a la redonda. 2° intento: en todo Chile.
            var intentos = new List<string>();
            if (hayPos)
            {
                intentos.Add(string.Format(CultureInfo.InvariantCulture,
                    "&viewbox={0},{1},{2},{3}&bounded=1", lo - 0.12, la + 0.12, lo + 0.12, la - 0.12));
            }
            intentos.Add("");

            (string, double, double)? resultado = null;

            foreach (string extra in intentos)
            {
                await ServiciosMapa.RespetarLimiteAsync("nominatim");
                string url = $"{ServiciosMapa.UrlNominatim}/search?format=jsonv2&limit=1&countrycodes=cl" +
                             $"&accept-language=es&q={Uri.EscapeDataString(consulta)}{extra}";

                string json = await http.GetStringAsync(url);
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement arr = doc.RootElement;
                if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                    continue;

                JsonElement e = arr[0];
                double rLat = double.Parse(e.GetProperty("lat").GetString()!, CultureInfo.InvariantCulture);
                double rLon = double.Parse(e.GetProperty("lon").GetString()!, CultureInfo.InvariantCulture);

                string nombre = e.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                string[] partes = (e.TryGetProperty("display_name", out JsonElement dn) ? dn.GetString() ?? "" : "")
                                  .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

                // "Plaza Colón, en 21 de Mayo" (nombre + la parte siguiente de la dirección)
                string legible = string.IsNullOrWhiteSpace(nombre)
                    ? string.Join(", ", partes.Take(2))
                    : partes.Length > 1 && partes[0] == nombre ? $"{nombre}, en {partes[1]}" : nombre;

                resultado = (legible, rLat, rLon);
                break;
            }

            lock (cacheLugares) { cacheLugares[clave] = resultado; }
            return resultado;
        }

        public void Dispose()
        {
            activo = false;
            try { cliente?.Close(); } catch { }
            http.Dispose();
        }
    }
}

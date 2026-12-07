using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PathFinderApp
{
    /// <summary>
    /// Configuración común para los servicios de mapas de OpenStreetMap
    /// (Nominatim, Valhalla de FOSSGIS y Overpass).
    ///
    /// IMPORTANTE - Políticas de uso (servidores públicos y gratuitos):
    ///  - Nominatim: máximo 1 petición por segundo, User-Agent que identifique la app,
    ///    caché de resultados, nada de búsquedas periódicas ni autocompletado,
    ///    y atribución "© OpenStreetMap". https://operations.osmfoundation.org/policies/nominatim/
    ///  - Valhalla / Overpass de FOSSGIS: máximo 1 petición por segundo, sin garantía de disponibilidad.
    ///    https://fossgis.de/arbeitsgruppen/osm-server/nutzungsbedingungen
    /// Todas las URLs se pueden cambiar (o apagar) desde pathfinder.env sin recompilar.
    /// </summary>
    public static class ServiciosMapa
    {
        public const string Atribucion = "Datos de mapas © colaboradores de OpenStreetMap (ODbL).";

        public static string UrlNominatim =>
            Environment.GetEnvironmentVariable("PATHFINDER_NOMINATIM_URL") ?? "https://nominatim.openstreetmap.org";

        public static string UrlValhalla =>
            Environment.GetEnvironmentVariable("PATHFINDER_VALHALLA_URL") ?? "https://valhalla1.openstreetmap.de";

        public static string UrlOverpass =>
            Environment.GetEnvironmentVariable("PATHFINDER_OVERPASS_URL") ?? "https://overpass-api.de/api/interpreter";

        /// <summary>PATHFINDER_MAPAS=0 apaga todas las consultas a servicios de mapas.</summary>
        public static bool Habilitados => Environment.GetEnvironmentVariable("PATHFINDER_MAPAS") != "0";

        public static HttpClient CrearCliente(int segundosTimeout)
        {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(segundosTimeout) };
            string contacto = Environment.GetEnvironmentVariable("PATHFINDER_CONTACTO") ?? "sin-contacto";
            // Las políticas exigen identificar la aplicación (no sirve el User-Agent por defecto)
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"PathFinder-UTA/1.0 (proyecto universitario; {contacto})");
            return http;
        }

        private static readonly Dictionary<string, (SemaphoreSlim Candado, DateTime Ultima)> limitadores = new();
        private static readonly object lockLimitadores = new object();

        /// <summary>Espera lo necesario para no pasar de 1 petición por segundo a cada servidor.</summary>
        public static async Task RespetarLimiteAsync(string servicio)
        {
            SemaphoreSlim candado;
            lock (lockLimitadores)
            {
                if (!limitadores.TryGetValue(servicio, out var l))
                {
                    l = (new SemaphoreSlim(1, 1), DateTime.MinValue);
                    limitadores[servicio] = l;
                }
                candado = l.Candado;
            }

            await candado.WaitAsync();
            try
            {
                DateTime ultima;
                lock (lockLimitadores) { ultima = limitadores[servicio].Ultima; }

                TimeSpan espera = ultima.AddMilliseconds(1100) - DateTime.UtcNow;
                if (espera > TimeSpan.Zero)
                    await Task.Delay(espera);

                lock (lockLimitadores) { limitadores[servicio] = (candado, DateTime.UtcNow); }
            }
            finally
            {
                candado.Release();
            }
        }

        public static string Num(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
    }
}

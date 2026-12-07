using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PathFinderApp
{
    /// <summary>
    /// PathFinder: asistente visual por voz para personas ciegas.
    /// Funciones: describir lo que hay delante, leer texto, conversación liviana,
    /// "¿dónde estoy?" y navegación peatonal paso a paso con aviso de peligros.
    /// </summary>
    internal class Program
    {
        private static AudioAssistant? audio;
        private static GeminiVisionService? gemini;
        private static CamaraFFmpeg? camara;
        private static GpsService? gps;
        private static ServicioRutas? rutas;
        private static Navegador? navegador;
        private static EspLink? esp;

        // Avisos por voz de los obstáculos que detecta la ESP32 (para no repetirlos)
        // Obstáculo que se está avisando por dirección: cuándo se vio por última vez y a qué distancia (franja) se avisó
        private static readonly Dictionary<string, (DateTime Visto, int Franja)> ultimosObstaculos = new();

        // Protocolo de caída: se cancela cuando el usuario dice "estoy bien"
        private static CancellationTokenSource? caidaCts;

        // Destino encontrado que espera el "sí" del usuario
        private static (string Nombre, double Lat, double Lon, DateTime Cuando)? destinoPendiente;

        // Después de "navega" (sin destino) se espera que el usuario diga a dónde
        private static DateTime esperandoDestinoHasta = DateTime.MinValue;
        // Modo sin GPS: destino elegido mientras se espera que la persona diga en qué esquina está
        private static (string Nombre, double Lat, double Lon)? destinoSinGps;
        private static DateTime esperandoOrigenHasta = DateTime.MinValue;

        private static readonly SemaphoreSlim semaforoIA = new SemaphoreSlim(1, 1);
        private static volatile bool ejecutando = true;

        private static void Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            // Modo prueba del mapa local (no usa micrófono, cámara ni GPS)
            if (PruebaMapa.Ejecutar(args)) return;

            Console.WriteLine("==============================================");
            Console.WriteLine("        PATHFINDER - ASISTENTE VISUAL (PI 4)");
            Console.WriteLine("==============================================");
            Console.WriteLine();

            if (!OperatingSystem.IsLinux())
            {
                Console.WriteLine("[ERROR] PathFinder está hecho para la Raspberry Pi (Linux).");
                return;
            }

            if (!GeminiVisionService.ExisteApiKey())
            {
                Console.WriteLine("[ERROR] No existe GEMINI_API_KEY.");
                Console.WriteLine("Ejecuta con ./ejecutar.sh (lee la clave desde pathfinder.env)");
                return;
            }

            // Ctrl+C y "systemctl stop" cierran ordenadamente (liberan cámara y micrófono)
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; ejecutando = false; };
            using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                ejecutando = false;
            });

            try
            {
                audio = new AudioAssistant();
                gemini = new GeminiVisionService();
                gps = new GpsService();
                rutas = new ServicioRutas();
                MapaLocal.IniciarCarga(); // el mapa de Arica se carga en segundo plano

                int indice = int.TryParse(Environment.GetEnvironmentVariable("PATHFINDER_CAMARA"), out int i) ? i : 0;
                camara = new CamaraFFmpeg(indice);
                esp = new EspLink();
                esp.ObstaculoDetectado += AvisarObstaculo;
                esp.CaidaDetectada += () => _ = ProtocoloCaidaAsync();
                navegador = new Navegador(gps, rutas, audio, gemini, camara, esp);
                Console.WriteLine($"[MAPAS] {ServiciosMapa.Atribucion}");

                audio.ComandoDetectado += ComandoDesdeMicrofono;
                audio.ConversacionTerminada += () => gemini?.ReiniciarConversacion();

                audio.IniciarEscucha();
                audio.Hablar("PathFinder iniciado.");

                MantenerCamara();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ERROR FATAL] {ex}");
                audio?.Hablar("Ocurrió un error al iniciar PathFinder.");
                Thread.Sleep(2500); // deja que alcance a hablar
            }
            finally
            {
                Cerrar();
            }
        }

        /// <summary>
        /// Mantiene ffmpeg capturando; si se cae (webcam desconectada, etc.) lo vuelve a levantar.
        /// </summary>
        private static void MantenerCamara()
        {
            if (camara == null) return;

            int fallosSeguidos = 0;
            bool estabaEnMarcha = false;

            while (ejecutando)
            {
                if (camara.EnMarcha)
                {
                    estabaEnMarcha = true;
                    fallosSeguidos = 0;
                    Thread.Sleep(500);
                    continue;
                }

                if (estabaEnMarcha)
                {
                    Console.WriteLine("[CÁMARA] ffmpeg se detuvo. Reintentando...");
                    camara.RegistrarCaida();
                    estabaEnMarcha = false;
                    fallosSeguidos++;
                }

                if (!camara.Iniciar())
                    fallosSeguidos++;

                if (fallosSeguidos == 3)
                    audio?.Hablar("Tengo problemas con la cámara.");

                Thread.Sleep(2000);
            }
        }

        private static void ComandoDesdeMicrofono(string comando)
        {
            _ = EjecutarComandoIAAsync(comando);
        }

        private static void ResponderYSeguirEscuchando(string mensaje)
        {
            audio?.HablarYLuego(mensaje, () => audio?.AbrirVentanaSeguimiento());
        }

        private static async Task EjecutarComandoIAAsync(string comando)
        {
            if (gemini == null || audio == null || camara == null) return;

            if (!await semaforoIA.WaitAsync(0))
            {
                Console.WriteLine("[IA] Ya hay una respuesta en curso, se ignora la orden.");
                return;
            }

            try
            {
                // ---- Navegación ----
                string? respuestaNav = await ManejarNavegacionAsync(comando);
                if (respuestaNav != null)
                {
                    ResponderYSeguirEscuchando(respuestaNav);
                    return;
                }

                // "sí"/"no" que no respondían a nada: se tratan como conversación normal
                if (comando.StartsWith("si:") || comando.StartsWith("no:"))
                    comando = comando.Substring(3);
                else if (comando.StartsWith("okcaida:"))
                    comando = comando.Substring("okcaida:".Length);
                else if (comando.StartsWith("nav_proxima:"))
                    comando = comando.Substring("nav_proxima:".Length);
                else if (comando.StartsWith("nav_llegue:"))
                    comando = comando.Substring("nav_llegue:".Length);

                // "¿Dónde estoy?" -> GPS + dirección (no usa la cámara ni Gemini)
                if (comando == "ubicacion")
                {
                    if (gps == null)
                    {
                        ResponderYSeguirEscuchando("El GPS no está disponible.");
                        return;
                    }
                    audio.Hablar("Buscando tu ubicación.");
                    ResponderYSeguirEscuchando(await gps.DescribirUbicacionAsync());
                    return;
                }

                byte[] imagen = camara.ObtenerJpeg();
                bool esComandoFijo = comando is "describir" or "describir_detalle" or "leer";

                // Describir y leer necesitan la cámara; la conversación puede seguir sin ella
                if (esComandoFijo && imagen.Length == 0)
                {
                    ResponderYSeguirEscuchando("Todavía no tengo una imagen de la cámara.");
                    return;
                }

                audio.Hablar(esComandoFijo ? "Analizando." : "Un momento.");

                string prompt = esComandoFijo
                    ? gemini.ObtenerPrompt(comando)
                    : gemini.ObtenerPromptParaPregunta(comando, gps?.UltimaDireccionConocida);

                string? respuesta = await gemini.ResponderAsync(prompt, imagen, esLectura: comando == "leer",
                                                                detallado: comando == "describir_detalle");

                if (string.IsNullOrWhiteSpace(respuesta))
                {
                    ResponderYSeguirEscuchando(gemini.SinInternet
                        ? "Sin internet no puedo describir ni leer, pero te sigo guiando."
                        : "No pude responder. Intenta de nuevo.");
                    return;
                }

                ResponderYSeguirEscuchando(respuesta);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[IA] Error: {ex.Message}");
                ResponderYSeguirEscuchando("Ocurrió un error. Inténtalo de nuevo.");
            }
            finally
            {
                semaforoIA.Release();
            }
        }

        /// <summary>
        /// Devuelve lo que hay que responder, o null si el comando no es de navegación.
        /// </summary>
        private static async Task<string?> ManejarNavegacionAsync(string comando)
        {
            if (audio == null || gps == null || navegador == null) return null;

            // El destino encontrado espera confirmación solo 1 minuto
            if (destinoPendiente is { } vencido && DateTime.UtcNow - vencido.Cuando > TimeSpan.FromMinutes(1))
                destinoPendiente = null;

            if (comando.StartsWith("okcaida:"))
            {
                if (caidaCts == null) return null;          // no había alerta: es conversación normal
                caidaCts.Cancel();
                caidaCts = null;
                return "Qué bueno. Seguimos.";
            }

            // "PathFinder navega" -> "¿A dónde?"
            if (comando == "nav_preguntar")
            {
                esperandoDestinoHasta = DateTime.UtcNow.AddSeconds(25);
                return "¿A dónde?";
            }

            // Modo sin GPS — respuesta a "¿En qué esquina estás?"
            bool esTextoLibre = !comando.Contains(':') && !comando.StartsWith("nav_") &&
                                comando is not ("describir" or "describir_detalle" or "leer" or "ubicacion");
            if (DateTime.UtcNow < esperandoOrigenHasta && destinoSinGps is { } dSin &&
                (esTextoLibre || comando.StartsWith("navegar:")))
            {
                esperandoOrigenHasta = DateTime.MinValue;
                string texto = comando.StartsWith("navegar:") ? comando["navegar:".Length..] : comando;
                MapaLocal? mapa = MapaLocal.Actual;
                var origen = mapa?.BuscarOrigen(NumerosEnTexto.Convertir(texto));
                if (origen is not { } o)
                {
                    esperandoOrigenHasta = DateTime.UtcNow.AddSeconds(40);
                    return "No encontré esa esquina. Dime dos calles que se crucen, por ejemplo: Sotomayor con 21 de Mayo.";
                }
                destinoSinGps = null;
                audio.Hablar($"Desde {o.Nombre}. Calculando ruta.");
                return await navegador.IniciarSinGpsAsync(dSin.Nombre, dSin.Lat, dSin.Lon, o.Nombre, o.Lat, o.Lon);
            }

            // Respuesta a "¿A dónde?": lo que diga es el destino
            if (DateTime.UtcNow < esperandoDestinoHasta && !comando.Contains(':') && !comando.StartsWith("nav_") &&
                comando is not ("describir" or "describir_detalle" or "leer" or "ubicacion"))
            {
                esperandoDestinoHasta = DateTime.MinValue;
                comando = "navegar:" + comando;
            }

            if (comando.StartsWith("nav_proxima:"))
            {
                if (!navegador.Activo) return null;   // sin ruta: se responde como conversación
                return navegador.ProximaIndicacion();
            }

            if (comando.StartsWith("navegar:"))
            {
                // "mil trescientos cuarenta" -> "1340": los buscadores de direcciones necesitan cifras
                string consulta = NumerosEnTexto.Convertir(comando.Substring("navegar:".Length).Trim());
                Console.WriteLine($"[NAV] Buscando: \"{consulta}\"");
                audio.Hablar($"Buscando {consulta}.");

                (string Nombre, double Lat, double Lon)? lugar;
                try { lugar = await gps.BuscarLugarAsync(consulta); }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NAV] Búsqueda falló: {ex.Message}");
                    return "No pude buscar el lugar. Intenta de nuevo.";
                }

                if (lugar is not { } l)
                    return $"No encontré {consulta}. Prueba con otro nombre o la calle.";

                string distancia = "";
                if (gps.TienePosicion(out double la, out double lo))
                    distancia = $", a {Navegador.TextoDistancia(Geo.Distancia(la, lo, l.Lat, l.Lon))}";

                destinoPendiente = (l.Nombre, l.Lat, l.Lon, DateTime.UtcNow);
                return $"{l.Nombre}{distancia}. ¿Te llevo?";
            }

            if (comando.StartsWith("si:") && destinoPendiente is { } d)
            {
                destinoPendiente = null;

                // El GPS manda; solo si no hay señal (y hay mapa local) se guía por cuadras
                if (!gps.TienePosicion(out _, out _) && MapaLocal.Actual != null)
                {
                    destinoSinGps = (d.Nombre, d.Lat, d.Lon);
                    esperandoOrigenHasta = DateTime.UtcNow.AddSeconds(40);
                    return "No tengo GPS, así que te guío por cuadras. ¿En qué esquina estás? " +
                           "Por ejemplo: Sotomayor con 21 de Mayo.";
                }

                audio.Hablar("Calculando ruta.");
                return await navegador.IniciarAsync(d.Nombre, d.Lat, d.Lon);
            }

            if (comando.StartsWith("no:") && destinoPendiente != null)
            {
                destinoPendiente = null;
                return "Bueno. ¿A dónde quieres ir?";
            }

            if (comando.StartsWith("nav_llegue:"))
                return navegador.Activo ? navegador.ConfirmarLlegada() : null;

            return comando switch
            {
                "nav_cancelar" => CancelarTodo(),
                "nav_repetir" => navegador.Repetir(),
                "nav_falta" => navegador.CuantoFalta(),
                "nav_otra" => navegador.Activo
                    ? await OtraRutaConAvisoAsync()
                    : "No hay ninguna ruta activa.",
                _ => null
            };
        }

        private static string CancelarTodo()
        {
            bool esperaba = destinoSinGps != null && DateTime.UtcNow < esperandoOrigenHasta;
            destinoSinGps = null;
            esperandoOrigenHasta = DateTime.MinValue;
            string r = navegador!.Detener();
            return esperaba && r.StartsWith("No hay") ? "Listo, cancelado." : r;
        }

        // =====================================================================
        //  ESP32: obstáculos por voz y protocolo de caída
        // =====================================================================

        /// <summary>
        /// La ESP32 ya vibró; aquí se agrega QUÉ es ("persona a 1 metro al frente").
        /// Se repite solo si pasan 6 s o si el obstáculo se acercó a menos de 1 metro.
        /// </summary>
        private static void AvisarObstaculo(EspLink.Obstaculo o)
        {
            if (audio == null || Environment.GetEnvironmentVariable("PATHFINDER_VOZ_OBSTACULOS") == "0") return;
            if (o.DistanciaCm <= 0 || o.DistanciaCm > 250) return;

            // Se avisa UNA vez por obstáculo. Solo se vuelve a avisar si:
            //  - se acerca a una franja más cercana (2 m -> 1,5 m -> 1 m -> muy cerca), o
            //  - desaparece (4 s sin verlo) y después vuelve a aparecer, o aparece en otra dirección.
            // Así un obstáculo quieto (el techo, una pared) no se repite todo el rato.
            int franja = o.DistanciaCm < 60 ? 0 : o.DistanciaCm < 150 ? 1 : o.DistanciaCm < 200 ? 2 : 3;
            string clave = $"{o.Tipo}|{o.Direccion}";
            lock (ultimosObstaculos)
            {
                DateTime ahora = DateTime.UtcNow;
                bool avisar = true;
                if (ultimosObstaculos.TryGetValue(clave, out var previo) &&
                    ahora - previo.Visto < TimeSpan.FromSeconds(4))
                {
                    avisar = franja < previo.Franja;                       // solo si se acercó de franja
                    if (!avisar) franja = Math.Min(franja, previo.Franja);  // alejarse no "re-arma" el aviso
                }
                ultimosObstaculos[clave] = (ahora, franja);
                if (!avisar) return;
            }

            // Si la cámara de la ESP32 no está segura, se dice "obstáculo" en vez de inventar un tipo
            string que = string.IsNullOrWhiteSpace(o.Tipo) || o.Tipo is "objeto" or "desconocido" || o.Confianza < 0.5
                ? "Obstáculo"
                : char.ToUpperInvariant(o.Tipo[0]) + o.Tipo[1..];

            string donde = o.Direccion switch
            {
                "izquierda" => "a tu izquierda",
                "derecha" => "a tu derecha",
                _ => "al frente"
            };

            string distancia = o.DistanciaCm < 60
                ? "muy cerca"
                : o.DistanciaCm < 150 ? "a 1 metro"
                : o.DistanciaCm < 200 ? "a metro y medio"
                : "a 2 metros";

            string frase = $"{que} {donde}, {distancia}.";
            if (o.DistanciaCm < 100) audio.HablarInmediato(frase);   // máxima prioridad: corta lo que suene
            else audio.Hablar(frase);
        }

        /// <summary>
        /// Posible caída: pregunta si está bien (sin necesitar "oye PathFinder") y, si no responde,
        /// pide ayuda en voz alta a las personas cercanas.
        /// </summary>
        private static async Task ProtocoloCaidaAsync()
        {
            if (audio == null || caidaCts != null) return;   // ya hay un protocolo en curso
            var cts = new CancellationTokenSource();
            caidaCts = cts;
            CancellationToken ct = cts.Token;

            try
            {
                // 1) Tres veces: "¿Estás bien?" y se abre la escucha 15 s para que responda
                for (int intento = 0; intento < 3 && !ct.IsCancellationRequested; intento++)
                {
                    esp?.Vibrar("alerta");
                    audio.HablarUrgente("Posible caída. ¿Estás bien? Di: estoy bien.");
                    audio.AbrirVentanaSeguimiento();
                    await Task.Delay(TimeSpan.FromSeconds(20), ct);
                }

                // 2) Sin respuesta: se pide ayuda a quienes estén cerca, cada 30 s, hasta 10 minutos
                DateTime fin = DateTime.UtcNow.AddMinutes(10);
                while (!ct.IsCancellationRequested && DateTime.UtcNow < fin)
                {
                    esp?.Vibrar("alerta");
                    audio.HablarUrgente("Atención: la persona que usa este dispositivo puede haber sufrido una caída " +
                                        "y necesitar ayuda. Por favor, acérquese.");
                    audio.Hablar("Si estás bien, di: estoy bien.");
                    audio.AbrirVentanaSeguimiento();
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
            }
            catch (OperationCanceledException) { /* dijo "estoy bien" */ }
            finally
            {
                if (caidaCts == cts) caidaCts = null;
            }
        }

        private static async Task<string> OtraRutaConAvisoAsync()
        {
            audio?.Hablar("Buscando otro camino.");
            return await navegador!.OtraRutaAsync();
        }

        private static void Cerrar()
        {
            ejecutando = false;
            try
            {
                navegador?.Dispose();
                caidaCts?.Cancel();
                esp?.Dispose();
                rutas?.Dispose();
                camara?.Dispose();
                gps?.Dispose();
                audio?.Dispose();
                gemini?.Dispose();
            }
            catch { }
            Console.WriteLine("[PATHFINDER] Programa cerrado.");
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace PathFinderApp
{
    /// <summary>
    /// Voz (Piper, con espeak de respaldo) + reconocimiento de voz offline (Vosk + arecord).
    ///
    /// PathFinder está DORMIDO y no obedece nada hasta escuchar "oye PathFinder":
    ///   "oye PathFinder"                -> responde "Te escucho." y queda atento 10 s
    ///   "oye PathFinder, describe"      -> ejecuta directo
    ///   Orden: "describe" (corto) / "describe con detalle" (largo) / "lee" / "¿dónde estoy?"
    ///          o cualquier pregunta o conversación.
    ///
    /// Mientras ejecuta una orden el micrófono queda SORDO hasta terminar de responder.
    /// Después de cada respuesta hay una VENTANA de 10 s en que se pueden dar más órdenes
    /// sin repetir "oye PathFinder". Si pasa la ventana sin hablar, vuelve a dormir.
    ///   "gracias" / "listo" / "cancelar" dentro de la ventana -> vuelve a dormir.
    /// Si alguien dice "describe" sin "oye PathFinder" (y fuera de la ventana), se ignora.
    /// </summary>
    public class AudioAssistant : IDisposable
    {
        private const int SampleRate = 16000;
        private static readonly TimeSpan SilencioTrasHablar = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan DuracionMemoriaConversacion = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan MaxProcesando = TimeSpan.FromSeconds(60); // seguro anti-cuelgue
        private static readonly TimeSpan ExtensionMientrasHabla = TimeSpan.FromSeconds(3);

        // Ventana sin "oye PathFinder" (se puede cambiar con PATHFINDER_VENTANA=segundos)
        private static readonly TimeSpan Ventana = TimeSpan.FromSeconds(
            int.TryParse(Environment.GetEnvironmentVariable("PATHFINDER_VENTANA"), out int s) && s > 0 ? s : 10);

        // Ruidos que Vosk a veces "entiende": dentro de la ventana se ignoran sin cerrarla
        private static readonly HashSet<string> Muletillas =
            new() { "eh", "ah", "mm", "mmm", "em", "este", "el", "la", "de", "y", "a", "o", "uh", "hm" };

        private static readonly HashSet<string> PalabrasDescribir =
            new() { "describe", "describir", "describeme", "describa", "describelo" };
        private static readonly HashSet<string> PalabrasLeer =
            new() { "lee", "leer", "leeme", "lea", "leelo" };
        private static readonly HashSet<string> PalabrasCancelar =
            new() { "cancelar", "cancela", "nada", "olvidalo", "gracias", "listo" };

        // Cómo puede escribir Vosk el "oye" (el modelo es en español)
        private static readonly HashSet<string> PalabrasOye =
            new() { "oye", "oie", "olle", "oiga", "oyes", "hoy", "oi" };

        // "pathfinder" no existe en el diccionario español de Vosk: llega deformado
        // ("pat finder", "pas fainder", "pad fin der"...). Se compara por cómo suena.
        private const string ClaveActivacion = "patfinder";

        /// <summary>
        /// Prioridad de lo que se dice (de mayor a menor):
        ///   Inmediata  -> obstáculo de la ESP32 a menos de 1 m: CORTA lo que se esté diciendo
        ///   Peligro    -> peligros que ve Gemini, caída
        ///   Navegacion -> giros, cruces, orientación
        ///   Normal     -> conversación, descripciones, obstáculos lejanos
        /// </summary>
        public enum Prioridad { Inmediata = 0, Peligro = 1, Navegacion = 2, Normal = 3 }

        private sealed class ItemVoz
        {
            public string Texto = "";
            public Action? AlTerminar;
            public Prioridad Prioridad;
            public bool YaInterrumpido;
        }

        // Una cola por prioridad. La 2ª ("reanudar") guarda la frase que cortó una alerta inmediata,
        // para repetirla apenas termine la alerta.
        private readonly BlockingCollection<ItemVoz> colaInmediata = new();
        private readonly BlockingCollection<ItemVoz> colaReanudar = new();
        private readonly BlockingCollection<ItemVoz> colaPeligro = new();
        private readonly BlockingCollection<ItemVoz> colaNavegacion = new();
        private readonly BlockingCollection<ItemVoz> colaNormal = new();

        private volatile ItemVoz? itemActual;
        private volatile bool interrumpir;
        private Process? procesoEspeak;
        private readonly object lockEspeak = new object();

        // Velocidad de la voz: 1.0 = normal, 1.3 = 30 % más rápida (PATHFINDER_VELOCIDAD)
        private static readonly double Velocidad =
            double.TryParse(Environment.GetEnvironmentVariable("PATHFINDER_VELOCIDAD"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0.5 && v < 2.5
                ? v : 1.3;

        private readonly Thread hiloVoz;
        private Thread? hiloMic;
        private Thread? hiloTeclado;
        private Thread? hiloEstado;
        private Process? procesoMic;

        private readonly VozPiper? piper;
        private readonly string? comandoEspeak;
        private readonly string vozEspeak;
        private readonly List<string[]> aliasActivacion = new List<string[]>();

        // ---- Nombre personalizado ("quiero cambiar tu nombre") ----
        private enum EstadoNombre { Ninguno, Esperando, Confirmando }
        private EstadoNombre estadoNombre = EstadoNombre.Ninguno;
        private string? nombrePropuesto;
        private DateTime estadoNombreHasta;
        private volatile string? nombreMostrar;      // "Lucas"
        private volatile string? nombreClave;        // cómo suena, para reconocerlo ("lucas")
        private static string RutaNombre => Path.Combine(AppContext.BaseDirectory, "nombre_asistente.txt");

        private static readonly string[] FrasesCambiarNombre =
        {
            "cambiar tu nombre", "cambiarte el nombre", "cambiar el nombre", "cambiar de nombre", "cambia tu nombre",
            "quiero llamarte", "te quiero llamar", "te voy a llamar", "ponerte un nombre", "ponerte otro nombre",
            "llamarte de otra forma", "llamarte de otra manera"
        };
        private static readonly string[] FrasesOlvidarNombre =
        {
            "olvida tu nombre", "borra tu nombre", "quita tu nombre", "vuelve a llamarte", "llamate pathfinder"
        };
        private static readonly HashSet<string> RellenoNombre = new()
        {
            "a", "por", "como", "que", "te", "llames", "llamas", "llamate", "llamaras", "quiero", "me", "gustaria",
            "tu", "nombre", "sea", "sera", "es", "ahora", "el", "la", "se", "llama", "mejor", "desde", "hoy", "oye", "pues"
        };
        private static readonly HashSet<string> NombresProhibidos = new()
        {
            "describe", "describir", "lee", "leer", "navega", "navegar", "si", "no", "ruta", "cancelar", "cancela",
            "oye", "hoy", "listo", "gracias", "nada", "repite", "ayuda"
        };

        private volatile bool escuchando;
        private int pendientesVoz;
        private long finHablaTicks;

        // Estado de escucha
        private readonly object lockEstado = new object();
        private bool atento;            // escuchando órdenes sin "oye PathFinder"
        private DateTime atentoHasta;
        private bool procesando;        // hay una orden en curso: micrófono sordo
        private DateTime procesandoDesde;
        private bool hayConversacion;
        private DateTime ultimaRespuesta;

        public event Action<string>? ComandoDetectado;
        public event Action? ConversacionTerminada;

        /// <summary>True si está hablando o tiene frases en cola.</summary>
        public bool EstaOcupado => Volatile.Read(ref pendientesVoz) > 0;

        public AudioAssistant()
        {
            comandoEspeak = BuscarEnPath("espeak-ng") ?? BuscarEnPath("espeak");
            vozEspeak = comandoEspeak != null && comandoEspeak.EndsWith("espeak-ng") ? "es-419" : "es-la";

            Console.WriteLine($"[VOZ] Salida de audio: {SalidaAudio.Descripcion}");
            piper = VozPiper.Crear();
            if (piper == null && comandoEspeak == null)
                Console.WriteLine("[VOZ] ¡No hay voz! Instala Piper (instalar_pathfinder.sh) o espeak-ng.");

            // Variantes extra de "oye pathfinder" tal como las escribe Vosk, separadas por coma.
            // Ej: PATHFINDER_ALIAS=oye pasa fin,oye pat fin der
            string? alias = Environment.GetEnvironmentVariable("PATHFINDER_ALIAS");
            if (!string.IsNullOrWhiteSpace(alias))
            {
                foreach (string a in alias.Split(','))
                {
                    string[] palabras = Normalizar(a).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (palabras.Length > 0) aliasActivacion.Add(palabras);
                }
            }

            CargarNombre();
            Console.WriteLine($"[MIC] Me puedes llamar: oye PathFinder{(nombreMostrar != null ? $" u oye {nombreMostrar}" : "")}.");

            hiloVoz = new Thread(CicloVoz) { IsBackground = true, Name = "PathFinder-Voz" };
            hiloVoz.Start();
        }

        // =====================================================================
        //  SALIDA DE VOZ
        // =====================================================================

        private void CicloVoz()
        {
            // El orden del arreglo es la prioridad: TakeFromAny revisa primero las primeras colas
            var colas = new[] { colaInmediata, colaReanudar, colaPeligro, colaNavegacion, colaNormal };
            try
            {
                while (true)
                {
                    ItemVoz item;
                    try
                    {
                        BlockingCollection<ItemVoz>.TakeFromAny(colas, out item);
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is ObjectDisposedException)
                    {
                        break; // se cerraron las colas: el programa está terminando
                    }

                    bool completo = true;
                    try
                    {
                        interrumpir = false;
                        itemActual = item;
                        Console.WriteLine($"[VOZ] ({item.Prioridad}) {item.Texto}");

                        VozPiper.Resultado r = piper != null
                            ? piper.Decir(item.Texto, () => interrumpir)
                            : VozPiper.Resultado.NoDisponible;

                        if (r == VozPiper.Resultado.NoDisponible)
                            DecirConEspeak(item.Texto);

                        completo = !interrumpir;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[VOZ] Error hablando: {ex.Message}");
                    }
                    finally
                    {
                        itemActual = null;
                    }

                    // La frase que cortó una alerta inmediata se repite después (una sola vez)
                    if (!completo && !item.YaInterrumpido && item.Prioridad != Prioridad.Inmediata)
                    {
                        Console.WriteLine("[VOZ] (frase cortada por una alerta inmediata; se repetirá)");
                        item.YaInterrumpido = true;
                        try { colaReanudar.Add(item); continue; }   // sigue pendiente: no se descuenta
                        catch (InvalidOperationException) { }
                    }

                    Interlocked.Exchange(ref finHablaTicks, DateTime.UtcNow.Ticks);
                    Interlocked.Decrement(ref pendientesVoz);

                    try { item.AlTerminar?.Invoke(); }
                    catch (Exception ex) { Console.WriteLine($"[VOZ] Error en callback: {ex.Message}"); }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[VOZ] Error fatal en hilo de voz: {ex.Message}");
            }
        }

        private void DecirConEspeak(string texto)
        {
            if (comandoEspeak == null) return;

            string? dispositivo = SalidaAudio.Dispositivo;
            var psi = new ProcessStartInfo
            {
                FileName = comandoEspeak,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = dispositivo != null
            };
            string palabrasPorMinuto = ((int)(160 * Velocidad)).ToString();
            foreach (string a in new[] { "-v", vozEspeak, "-s", palabrasPorMinuto })
                psi.ArgumentList.Add(a);
            if (dispositivo != null) psi.ArgumentList.Add("--stdout");   // el audio se manda a aplay
            psi.ArgumentList.Add(texto);

            using var proceso = Process.Start(psi);
            if (proceso == null) return;
            lock (lockEspeak) { procesoEspeak = proceso; }

            if (dispositivo != null)
            {
                var psiAplay = new ProcessStartInfo("aplay")
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    CreateNoWindow = true
                };
                foreach (string a in new[] { "-q", "-D", dispositivo, "-" })
                    psiAplay.ArgumentList.Add(a);

                using Process? aplay = Process.Start(psiAplay);
                if (aplay != null)
                {
                    try { proceso.StandardOutput.BaseStream.CopyTo(aplay.StandardInput.BaseStream); }
                    catch (IOException) { }   // se cortó con una alerta inmediata
                    try { aplay.StandardInput.Close(); } catch { }
                    if (!aplay.WaitForExit(30000)) { try { aplay.Kill(); } catch { } }
                }
            }

            if (!proceso.WaitForExit(30000)) { try { proceso.Kill(); } catch { } }
            lock (lockEspeak) { procesoEspeak = null; }
        }

        /// <summary>Voz normal (conversación, descripciones). Se puede indicar otra prioridad.</summary>
        public void Hablar(string? texto, Prioridad prioridad = Prioridad.Normal) => Encolar(texto, null, prioridad);

        public void HablarYLuego(string? texto, Action alTerminar) => Encolar(texto, alTerminar, Prioridad.Normal);

        /// <summary>Peligros que ve Gemini y alerta de caída.</summary>
        public void HablarUrgente(string? texto) => Encolar(texto, null, Prioridad.Peligro);

        /// <summary>Indicaciones de navegación.</summary>
        public void HablarNavegacion(string? texto) => Encolar(texto, null, Prioridad.Navegacion);

        /// <summary>
        /// Detección inmediata (ESP32): CORTA lo que se esté diciendo y se dice de inmediato.
        /// </summary>
        public void HablarInmediato(string? texto)
        {
            Encolar(texto, null, Prioridad.Inmediata);

            ItemVoz? actual = itemActual;
            if (actual != null && actual.Prioridad != Prioridad.Inmediata)
            {
                interrumpir = true;
                piper?.Interrumpir();
                lock (lockEspeak)
                {
                    try { if (procesoEspeak is { HasExited: false }) procesoEspeak.Kill(); } catch { }
                }
            }
        }

        private void Encolar(string? texto, Action? alTerminar, Prioridad prioridad)
        {
            if (string.IsNullOrWhiteSpace(texto))
            {
                alTerminar?.Invoke();
                return;
            }

            var item = new ItemVoz { Texto = texto, AlTerminar = alTerminar, Prioridad = prioridad };
            BlockingCollection<ItemVoz> cola = prioridad switch
            {
                Prioridad.Inmediata => colaInmediata,
                Prioridad.Peligro => colaPeligro,
                Prioridad.Navegacion => colaNavegacion,
                _ => colaNormal
            };

            try
            {
                Interlocked.Increment(ref pendientesVoz);
                cola.Add(item);
            }
            catch (InvalidOperationException)
            {
                Interlocked.Decrement(ref pendientesVoz);
            }
        }

        // =====================================================================
        //  ENTRADA: MICRÓFONO (Vosk) + TECLADO
        // =====================================================================

        public void IniciarEscucha()
        {
            escuchando = true;

            hiloEstado = new Thread(CicloEstado) { IsBackground = true, Name = "PathFinder-Estado" };
            hiloEstado.Start();

            // Teclado para pruebas: aquí NO se exige "oye PathFinder". Bajo systemd no hay teclado.
            if (!Console.IsInputRedirected)
            {
                hiloTeclado = new Thread(CicloTeclado) { IsBackground = true, Name = "PathFinder-Teclado" };
                hiloTeclado.Start();
                Console.WriteLine("[TECLADO] (pruebas) Escribe: describir | describir con detalle | leer | una pregunta + Enter.");
            }

            string rutaModelo = Environment.GetEnvironmentVariable("PATHFINDER_VOSK_MODEL")
                                ?? Path.Combine(AppContext.BaseDirectory, "modelo-vosk");

            if (!Directory.Exists(rutaModelo))
            {
                Console.WriteLine($"[MIC] No encontré el modelo de voz en: {rutaModelo}");
                Console.WriteLine("[MIC] Ejecuta instalar_pathfinder.sh para descargarlo. Por ahora solo teclado.");
                return;
            }

            hiloMic = new Thread(() => CicloMicrofono(rutaModelo)) { IsBackground = true, Name = "PathFinder-Mic" };
            hiloMic.Start();
        }

        private void CicloMicrofono(string rutaModelo)
        {
            IntPtr modelo = IntPtr.Zero;
            IntPtr reconocedor = IntPtr.Zero;

            try
            {
                Vosk.vosk_set_log_level(-1);
                modelo = Vosk.vosk_model_new(rutaModelo);
                if (modelo == IntPtr.Zero)
                {
                    Console.WriteLine($"[MIC] El modelo de Vosk en {rutaModelo} está dañado o incompleto.");
                    return;
                }
                reconocedor = Vosk.vosk_recognizer_new(modelo, SampleRate);
                Console.WriteLine("[MIC] Listo. Di \"oye PathFinder\" para darme una orden.");
            }
            catch (DllNotFoundException)
            {
                Console.WriteLine("[MIC] No encontré libvosk.so. Ejecuta instalar_pathfinder.sh. Por ahora solo teclado.");
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MIC] No se pudo iniciar Vosk: {ex.Message}. Por ahora solo teclado.");
                return;
            }

            byte[] buffer = new byte[4000]; // 0,125 s de audio a 16 kHz mono 16 bits
            bool estabaSilenciado = false;

            try
            {
                while (escuchando)
                {
                    try
                    {
                        using Process arecord = IniciarArecord();
                        procesoMic = arecord;
                        Stream audio = arecord.StandardOutput.BaseStream;

                        int leidos;
                        while (escuchando && (leidos = audio.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            // Micrófono sordo mientras PathFinder procesa una orden o está hablando
                            // (si no, se escucharía a sí mismo o tomaría órdenes encima de otra)
                            if (MicrofonoSilenciado())
                            {
                                if (!estabaSilenciado)
                                {
                                    Vosk.vosk_recognizer_reset(reconocedor);
                                    estabaSilenciado = true;
                                }
                                continue;
                            }

                            if (estabaSilenciado)
                            {
                                Vosk.vosk_recognizer_reset(reconocedor);
                                estabaSilenciado = false;
                            }

                            if (Vosk.vosk_recognizer_accept_waveform(reconocedor, buffer, leidos) == 1)
                            {
                                string texto = LeerTextoVosk(Vosk.vosk_recognizer_result(reconocedor), "text");
                                if (!string.IsNullOrWhiteSpace(texto))
                                    ProcesarVoz(texto);
                            }
                            else if (VentanaAbierta())
                            {
                                // Si el usuario empezó a hablar justo antes de que cierre la ventana,
                                // se le da un poco más de tiempo para que termine la frase.
                                string parcial = LeerTextoVosk(Vosk.vosk_recognizer_partial_result(reconocedor), "partial");
                                if (!string.IsNullOrWhiteSpace(parcial))
                                    ExtenderVentana();
                            }
                        }

                        if (escuchando)
                        {
                            Console.WriteLine("[MIC] arecord se detuvo (¿micrófono desconectado?). Reintento en 2 s...");
                            Thread.Sleep(2000);
                        }
                    }
                    catch (Exception ex) when (escuchando)
                    {
                        Console.WriteLine($"[MIC] Error: {ex.Message}. Reintento en 2 s...");
                        Thread.Sleep(2000);
                    }
                }
            }
            finally
            {
                if (reconocedor != IntPtr.Zero) Vosk.vosk_recognizer_free(reconocedor);
                if (modelo != IntPtr.Zero) Vosk.vosk_model_free(modelo);
            }
        }

        private static Process IniciarArecord()
        {
            string dispositivo = Environment.GetEnvironmentVariable("PATHFINDER_MIC") ?? "default";

            var psi = new ProcessStartInfo
            {
                FileName = "arecord",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string a in new[] { "-q", "-D", dispositivo, "-f", "S16_LE", "-r", SampleRate.ToString(), "-c", "1", "-t", "raw" })
                psi.ArgumentList.Add(a);

            Process p = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar arecord.");
            p.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    Console.WriteLine($"[MIC/arecord] {e.Data}");
            };
            p.BeginErrorReadLine();

            Console.WriteLine($"[MIC] Escuchando en dispositivo ALSA \"{dispositivo}\".");
            return p;
        }

        private bool MicrofonoSilenciado()
        {
            if (Volatile.Read(ref pendientesVoz) > 0)
                return true;

            lock (lockEstado)
            {
                if (procesando) return true;
            }

            long fin = Interlocked.Read(ref finHablaTicks);
            return DateTime.UtcNow.Ticks - fin < SilencioTrasHablar.Ticks;
        }

        private static string LeerTextoVosk(IntPtr jsonPtr, string clave)
        {
            string? json = Marshal.PtrToStringUTF8(jsonPtr);
            if (string.IsNullOrEmpty(json)) return "";

            using JsonDocument doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(clave, out JsonElement t) ? t.GetString() ?? "" : "";
        }

        private void CicloTeclado()
        {
            try
            {
                while (escuchando)
                {
                    string? linea = Console.ReadLine();
                    if (linea == null) return; // stdin cerrado
                    if (string.IsNullOrWhiteSpace(linea)) continue;

                    bool ocupado;
                    lock (lockEstado) { ocupado = procesando; }
                    if (ocupado || EstaOcupado)
                    {
                        Console.WriteLine("[TECLADO] Espera a que termine de responder.");
                        continue;
                    }

                    Console.WriteLine($"[TECLADO] \"{linea.Trim()}\"");
                    EjecutarOrden(linea.Trim());
                }
            }
            catch { /* sin consola */ }
        }

        // =====================================================================
        //  INTERPRETACIÓN DE LO ESCUCHADO
        // =====================================================================

        private void ProcesarVoz(string texto)
        {
            string[] palabras = Normalizar(texto).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (palabras.Length == 0) return;

            Console.WriteLine($"[MIC] Escuché: \"{texto}\"");

            // 1) ¿Dijo "oye PathFinder"? (funciona siempre, también dentro de la ventana)
            int finActivacion = BuscarActivacion(palabras);
            if (finActivacion >= 0)
            {
                string[] resto = palabras.Skip(finActivacion).ToArray();

                if (resto.Length > 0 && string.Join("", resto).Length >= 3)
                {
                    // "oye PathFinder, describe" en una sola frase -> directo
                    EjecutarOrden(TextoOriginalDesde(texto, finActivacion) ?? string.Join(' ', resto));
                }
                else
                {
                    Console.WriteLine("[MIC] >>> Activado. Esperando la orden...");
                    lock (lockEstado)
                    {
                        atento = true;
                        atentoHasta = DateTime.MaxValue; // el reloj parte cuando termina de decir "Te escucho"
                    }
                    HablarYLuego("Te escucho.", AbrirVentana);
                }
                return;
            }

            // 2) ¿Está abierta la ventana? Entonces no hace falta "oye PathFinder"
            if (VentanaAbierta())
            {
                // Ruidos sueltos ("eh", "la"...) no cuentan como orden ni cierran la ventana
                if (palabras.All(Muletillas.Contains))
                {
                    Console.WriteLine("[MIC] (ruido, se ignora; la ventana sigue abierta)");
                    return;
                }

                // ("cancela la ruta" no cierra la ventana: es una orden para el navegador)
                bool hablaDeRuta = palabras.Contains("ruta") || palabras.Contains("navegacion");
                if (!hablaDeRuta && palabras.Length <= 3 && palabras.Any(PalabrasCancelar.Contains))
                {
                    lock (lockEstado) { estadoNombre = EstadoNombre.Ninguno; }
                    Dormir();
                    TerminarConversacion();
                    Hablar(palabras.Contains("gracias") ? "De nada." : "Listo.");
                    return;
                }

                EjecutarOrden(texto);
                return;
            }

            // 3) Fuera de la ventana y sin "oye PathFinder": se ignora (aunque sea "describe")
            Console.WriteLine("[MIC] (ignorado: primero hay que decir \"oye PathFinder\")");
        }

        /// <summary>
        /// Devuelve el índice de la primera palabra DESPUÉS de "oye pathfinder", o -1 si no está.
        /// </summary>
        private int BuscarActivacion(string[] palabras)
        {
            // a) Variantes configuradas a mano en PATHFINDER_ALIAS (coincidencia exacta)
            foreach (string[] alias in aliasActivacion)
            {
                for (int i = 0; i + alias.Length <= palabras.Length; i++)
                {
                    bool igual = true;
                    for (int j = 0; j < alias.Length && igual; j++)
                        igual = palabras[i + j] == alias[j];
                    if (igual) return i + alias.Length;
                }
            }

            // b) "oye" + el nombre personalizado (ej: "oye lucas")
            string? clave = nombreClave;
            if (clave != null)
            {
                int tolerancia = clave.Length >= 6 ? 1 : 0;   // nombres cortos: tiene que sonar igual
                for (int i = 0; i < palabras.Length - 1; i++)
                {
                    if (!PalabrasOye.Contains(palabras[i])) continue;
                    for (int k = 1; k <= 3 && i + 1 + k <= palabras.Length; k++)
                    {
                        string candidato = ClaveFonetica(string.Concat(palabras.Skip(i + 1).Take(k)));
                        if (Levenshtein(candidato, clave) <= tolerancia)
                            return i + 1 + k;
                    }
                }
            }

            // c) "oye" + algo que suene a "pathfinder" (1 a 3 palabras)
            for (int i = 0; i < palabras.Length; i++)
            {
                bool hayOye = PalabrasOye.Contains(palabras[i]);
                int inicio = hayOye ? i + 1 : i;

                for (int k = 1; k <= 3 && inicio + k <= palabras.Length; k++)
                {
                    string candidato = ClaveFonetica(string.Concat(palabras.Skip(inicio).Take(k)));
                    if (candidato.Length < 6 || candidato.Length > 13) continue;

                    int distancia = Levenshtein(candidato, ClaveActivacion);

                    // Con "oye" delante se acepta una pronunciación más deformada;
                    // sin "oye" tiene que sonar casi exacto a "pathfinder".
                    int maxDistancia = hayOye ? 3 : 1;
                    if (distancia <= maxDistancia)
                        return inicio + k;
                }
            }
            return -1;
        }

        private void EjecutarOrden(string texto)
        {
            string[] palabras = Normalizar(texto).Split(' ', StringSplitOptions.RemoveEmptyEntries);

            // Cambio de nombre (se resuelve aquí mismo, sin Gemini)
            if (ManejarNombre(texto, palabras))
                return;

            if (string.Join("", palabras).Length < 3)
            {
                // Se reabre la ventana para que pueda repetir sin decir "oye PathFinder"
                Dormir();
                HablarYLuego("No te entendí. Repite, por favor.", AbrirVentana);
                return;
            }

            // Se acepta con tolerancia porque Vosk a veces escribe "adonde estoy", "donde esto", etc.
            string frase = " " + string.Join(' ', palabras) + " ";
            bool dondeYo =
                palabras.Any(p => p == "donde" || p == "adonde") &&
                palabras.Any(p => p == "estoy" || p == "esto" || p == "toy" || p == "estamos" || p == "encuentro");
            bool pideUbicacion =
                dondeYo ||
                palabras.Any(p => p.StartsWith("ubica")) ||          // ubicación, ubicado, ubícame
                frase.Contains(" que calle ") ||
                frase.Contains(" mi direccion ") ||
                frase.Contains(" que lugar es este ") ||
                palabras.Contains("gps");

            // "describe con detalle" / "describe detalladamente" / "más detalles" (frase corta)
            bool pideDetalle = palabras.Any(p => p.StartsWith("detall"));
            bool describe = palabras.Any(PalabrasDescribir.Contains);

            string comando =
                ComandoNavegacion(texto, palabras, frase) ??
                (describe && pideDetalle ? "describir_detalle" :
                 !describe && pideDetalle && palabras.Length <= 4 ? "describir_detalle" :
                 describe ? "describir" :
                 palabras.Any(PalabrasLeer.Contains) ? "leer" :
                 pideUbicacion ? "ubicacion" :
                 texto); // pregunta o conversación libre

            // Desde aquí el micrófono queda sordo hasta que termine la respuesta
            lock (lockEstado)
            {
                atento = false;
                procesando = true;
                procesandoDesde = DateTime.UtcNow;
            }

            Console.WriteLine($"[ORDEN] {comando}  (micrófono en pausa hasta responder)");
            ComandoDetectado?.Invoke(comando);
        }

        // Frases que piden ir a un lugar: "llévame a la plaza Colón", "¿cómo llego al hospital?"
        private static readonly Regex PatronDestino = new Regex(
            @"\b(llevame|guiame|dirigeme|acompaname|quiero ir|necesito ir|tengo que ir|como llego|como puedo llegar|navega|navegar|ruta)\s+(a|al|hasta|hacia|para)\s+(.{3,})$",
            RegexOptions.Compiled);

        private static readonly HashSet<string> PalabrasSi =
            new() { "si", "dale", "vamos", "ya", "bueno", "claro", "ok", "okey", "okay", "correcto", "perfecto", "exacto", "afirmativo" };

        /// <summary>
        /// Órdenes de navegación. Devuelve null si la frase no es de navegación.
        ///   "navegar:&lt;destino&gt;", "si:&lt;texto&gt;", "no:&lt;texto&gt;",
        ///   "nav_cancelar", "nav_otra", "nav_falta", "nav_repetir"
        /// </summary>
        private static string? ComandoNavegacion(string original, string[] palabras, string frase)
        {
            // Frase principal de navegación: "navega [a] <destino>"  /  solo "navega" -> "¿A dónde?"
            int iNav = Array.FindIndex(palabras, p => p is "navega" or "navegar" or "naveguemos" or "navegame");
            if (iNav >= 0 && iNav <= 1)
            {
                int inicio = iNav + 1;
                while (inicio < palabras.Length && palabras[inicio] is "a" or "al" or "hasta" or "hacia" or "para" or "por")
                    inicio++;
                if (inicio >= palabras.Length)
                    return "nav_preguntar";

                string destino = TextoOriginalDesde(original, inicio) ?? string.Join(' ', palabras.Skip(inicio));
                destino = destino.Trim().TrimEnd('?', '.', '!');
                if (destino.Length >= 3) return "navegar:" + destino;
            }

            // Respuesta al aviso de posible caída
            if (frase.Contains(" estoy bien ") || frase.Contains(" todo bien ") || frase.Contains(" no me paso nada ") ||
                frase.Contains(" fue una falsa alarma ") || frase.Contains(" falsa alarma "))
                return "okcaida:" + original;

            string normal = Normalizar(original);
            Match m = PatronDestino.Match(normal);
            if (m.Success)
            {
                // Normalizar no cambia el largo del texto, así que se recorta el original
                // (conserva tildes y ñ, que ayudan a encontrar el lugar)
                Group g = m.Groups[3];
                string destino = normal.Length == original.Length
                    ? original.Substring(g.Index, g.Length)
                    : g.Value;
                destino = destino.Trim().TrimEnd('?', '.', '!');
                if (destino.Length >= 3) return "navegar:" + destino;
            }

            // Preguntas sobre la ruta ("¿por dónde sigo?", "¿dónde giro?"): las responde el navegador, no Gemini
            if (frase.Contains(" por donde ") || frase.Contains(" hacia donde ") || frase.Contains(" para donde ") ||
                frase.Contains(" donde giro ") || frase.Contains(" donde doblo ") || frase.Contains(" que hago ahora ") ||
                frase.Contains(" sigo derecho ") || frase.Contains(" cual es la siguiente ") || frase.Contains(" proxima indicacion ") ||
                frase.Contains(" a donde voy ") || frase.Contains(" adonde voy "))
                return "nav_proxima:" + original;

            bool hablaDeRuta = palabras.Contains("ruta") || palabras.Contains("navegacion") || palabras.Contains("guia");
            if (hablaDeRuta && palabras.Any(p => p.StartsWith("cancel") || p.StartsWith("termin") || p.StartsWith("deten") ||
                                                 p == "para" || p == "parar" || p == "salir" || p == "apaga" || p == "quita"))
                return "nav_cancelar";

            if (frase.Contains(" otra ruta ") || frase.Contains(" otro camino ") || frase.Contains(" ruta alternativa ") ||
                frase.Contains(" camino alternativo ") || palabras.Any(p => p.StartsWith("recalcul")))
                return "nav_otra";

            if (frase.Contains(" cuanto falta ") || frase.Contains(" cuanto me falta ") || frase.Contains(" cuanto queda ") ||
                frase.Contains(" cuanto me queda ") || frase.Contains(" cuanto tiempo ") || frase.Contains(" cuantos metros "))
                return "nav_falta";

            if (palabras.Any(p => p == "repite" || p == "repetir" || p == "repiteme" || p == "repitelo") ||
                frase.Contains(" que dijiste ") || frase.Contains(" no escuche "))
                return "nav_repetir";

            // Modo sin GPS: la persona avisa que llegó a la esquina ("llegué", "ya llegué", "siguiente")
            if (palabras.Length <= 5 &&
                (palabras.Any(p => p is "llegue" or "llegamos" or "siguiente") || frase.Contains(" ya estoy ")))
                return "nav_llegue:" + original;

            // Respuestas cortas a "¿Quieres que te lleve?"
            if (palabras.Length <= 3)
            {
                if (palabras.Any(PalabrasSi.Contains) && !palabras.Contains("no")) return "si:" + original;
                if (palabras.Contains("no")) return "no:" + original;
            }

            return null;
        }

        private void Dormir()
        {
            lock (lockEstado) { atento = false; }
        }

        /// <summary>
        /// El texto original (con tildes y ñ) desde la palabra número "indicePalabra".
        /// Funciona porque Normalizar no cambia el largo del texto.
        /// </summary>
        private static string? TextoOriginalDesde(string original, int indicePalabra)
        {
            string normal = Normalizar(original);
            if (normal.Length != original.Length) return null;
            MatchCollection palabras = Regex.Matches(normal, @"\S+");
            if (indicePalabra >= palabras.Count) return null;
            return original.Substring(palabras[indicePalabra].Index).Trim();
        }

        // =====================================================================
        //  NOMBRE PERSONALIZADO
        // =====================================================================

        private void CargarNombre()
        {
            try
            {
                if (File.Exists(RutaNombre))
                {
                    string n = File.ReadAllText(RutaNombre).Trim();
                    if (n.Length > 0) FijarNombre(n, guardar: false);
                }
            }
            catch (Exception ex) { Console.WriteLine($"[NOMBRE] No pude leer el nombre guardado: {ex.Message}"); }
        }

        private void FijarNombre(string? nombre, bool guardar)
        {
            nombreMostrar = nombre;
            nombreClave = nombre == null
                ? null
                : ClaveFonetica(string.Concat(Normalizar(nombre).Split(' ', StringSplitOptions.RemoveEmptyEntries)));

            if (!guardar) return;
            try
            {
                if (nombre == null) { if (File.Exists(RutaNombre)) File.Delete(RutaNombre); }
                else File.WriteAllText(RutaNombre, nombre);
            }
            catch (Exception ex) { Console.WriteLine($"[NOMBRE] No pude guardar el nombre: {ex.Message}"); }
        }

        /// <summary>
        /// Maneja todo lo del nombre. Devuelve true si la frase era sobre el nombre.
        /// </summary>
        private bool ManejarNombre(string texto, string[] palabras)
        {
            string normal = Normalizar(texto);
            string frase = " " + string.Join(' ', palabras) + " ";

            EstadoNombre estado;
            lock (lockEstado)
            {
                if (estadoNombre != EstadoNombre.Ninguno && DateTime.UtcNow > estadoNombreHasta)
                    estadoNombre = EstadoNombre.Ninguno;
                estado = estadoNombre;
            }

            // "¿Cómo te llamas?"
            if (estado == EstadoNombre.Ninguno && (frase.Contains(" como te llamas ") || frase.Contains(" cual es tu nombre ")))
            {
                HablarYLuego(nombreMostrar != null ? $"Me llamo {nombreMostrar}, o PathFinder." : "Me llamo PathFinder.", AbrirVentana);
                return true;
            }

            // "Olvida tu nombre" / "vuelve a llamarte PathFinder"
            if (estado == EstadoNombre.Ninguno && FrasesOlvidarNombre.Any(f => frase.Contains(" " + f)))
            {
                FijarNombre(null, guardar: true);
                Console.WriteLine("[NOMBRE] Nombre personalizado borrado.");
                Hablar("Listo. Vuelvo a llamarme solo PathFinder.");
                return true;
            }

            // "Quiero cambiar tu nombre [a Lucas]"
            if (estado == EstadoNombre.Ninguno)
            {
                string? gatillo = FrasesCambiarNombre.FirstOrDefault(f => normal.Contains(f));
                if (gatillo == null) return false;

                string? propuesto = ExtraerNombre(texto, normal, normal.IndexOf(gatillo) + gatillo.Length);
                if (propuesto != null) ConfirmarNombre(propuesto);
                else PreguntarNombre("¿Cómo quieres llamarme?");
                return true;
            }

            // Esperando el nombre: "Lucas"
            if (estado == EstadoNombre.Esperando)
            {
                string? propuesto = ExtraerNombre(texto, normal, 0);
                if (propuesto != null) ConfirmarNombre(propuesto);
                else PreguntarNombre("Ese nombre no sirve. Elige otro.");
                return true;
            }

            // Confirmando: "sí" / "no" / otro nombre
            bool dijoNo = palabras.Length <= 3 && palabras.Contains("no");
            bool dijoSi = palabras.Length <= 3 && palabras.Any(PalabrasSi.Contains) && !dijoNo;

            if (dijoSi && nombrePropuesto != null)
            {
                string nuevo = nombrePropuesto;
                lock (lockEstado) { estadoNombre = EstadoNombre.Ninguno; }
                FijarNombre(nuevo, guardar: true);
                Console.WriteLine($"[NOMBRE] Nuevo nombre: {nuevo}. Activación: \"oye {nuevo}\" u \"oye PathFinder\".");
                Hablar($"Listo. Dime: oye {nuevo}. También respondo a PathFinder.");
            }
            else if (dijoNo)
            {
                PreguntarNombre("Bueno, ¿cómo quieres llamarme?");
            }
            else
            {
                string? otro = ExtraerNombre(texto, normal, 0);
                if (otro != null) ConfirmarNombre(otro);
                else PreguntarNombre("No entendí. ¿Cómo quieres llamarme?");
            }
            return true;
        }

        private void PreguntarNombre(string pregunta)
        {
            lock (lockEstado)
            {
                estadoNombre = EstadoNombre.Esperando;
                estadoNombreHasta = DateTime.UtcNow.AddSeconds(30);
            }
            HablarYLuego(pregunta, AbrirVentana);
        }

        private void ConfirmarNombre(string nombre)
        {
            lock (lockEstado)
            {
                estadoNombre = EstadoNombre.Confirmando;
                estadoNombreHasta = DateTime.UtcNow.AddSeconds(30);
                nombrePropuesto = nombre;
            }
            HablarYLuego($"¿Me llamo {nombre}? Di sí o no.", AbrirVentana);
        }

        /// <summary>
        /// Saca el nombre de frases como "quiero que te llames Lucas" (1 o 2 palabras).
        /// Devuelve null si no hay nombre o si no sirve (palabras de órdenes, "PathFinder"...).
        /// </summary>
        private static string? ExtraerNombre(string original, string normal, int desde)
        {
            var elegidas = new List<Match>();
            foreach (Match m in Regex.Matches(normal, @"\S+"))
            {
                if (m.Index < desde) continue;
                if (elegidas.Count == 0 && RellenoNombre.Contains(m.Value)) continue;  // relleno al inicio
                elegidas.Add(m);
                if (elegidas.Count == 2) break;
            }
            // Si la 2ª palabra es relleno ("lucas por favor"), se queda solo la 1ª
            if (elegidas.Count == 2 && (RellenoNombre.Contains(elegidas[1].Value) || elegidas[1].Value is "favor"))
                elegidas.RemoveAt(1);
            if (elegidas.Count == 0) return null;

            if (elegidas.Any(m => NombresProhibidos.Contains(m.Value))) return null;
            string clave = ClaveFonetica(string.Concat(elegidas.Select(m => m.Value)));
            if (clave.Length < 3 || Levenshtein(clave, ClaveActivacion) <= 2) return null;

            bool mismoLargo = normal.Length == original.Length;
            var partes = elegidas.Select(m => mismoLargo ? original.Substring(m.Index, m.Length) : m.Value)
                                 .Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant());
            return string.Join(' ', partes);
        }

        private bool VentanaAbierta()
        {
            lock (lockEstado)
            {
                return atento && !procesando && DateTime.UtcNow <= atentoHasta;
            }
        }

        private void ExtenderVentana()
        {
            lock (lockEstado)
            {
                DateTime minimo = DateTime.UtcNow + ExtensionMientrasHabla;
                if (atento && atentoHasta < minimo)
                    atentoHasta = minimo;
            }
        }

        /// <summary>
        /// Abre la ventana de escucha sin "oye PathFinder". El reloj parte AHORA,
        /// es decir, cuando PathFinder ya terminó de hablar.
        /// </summary>
        private void AbrirVentana()
        {
            lock (lockEstado)
            {
                procesando = false;
                atento = true;
                atentoHasta = DateTime.UtcNow + Ventana;
            }
            Console.WriteLine($"[MIC] Te escucho {Ventana.TotalSeconds:0} s sin necesidad de \"oye PathFinder\".");
        }

        /// <summary>
        /// Program.cs lo llama cuando terminó de decir la respuesta:
        /// se reactiva el micrófono y se abre la ventana de 10 s para seguir conversando.
        /// </summary>
        public void AbrirVentanaSeguimiento()
        {
            lock (lockEstado)
            {
                hayConversacion = true;
                ultimaRespuesta = DateTime.UtcNow;
            }
            AbrirVentana();
        }

        private void TerminarConversacion()
        {
            bool habia;
            lock (lockEstado)
            {
                habia = hayConversacion;
                hayConversacion = false;
            }
            if (habia) ConversacionTerminada?.Invoke();
        }

        private void CicloEstado()
        {
            while (escuchando)
            {
                Thread.Sleep(250);

                bool vencioVentana = false, vencioConversacion = false, destrabado = false;
                lock (lockEstado)
                {
                    DateTime ahora = DateTime.UtcNow;

                    if (atento && !procesando && ahora > atentoHasta)
                    {
                        atento = false;
                        vencioVentana = true;
                        estadoNombre = EstadoNombre.Ninguno;   // un cambio de nombre a medias se cancela
                    }

                    // Seguro: si por algún error nunca llegó la respuesta, se reactiva el micrófono
                    if (procesando && !EstaOcupado && ahora - procesandoDesde > MaxProcesando)
                    {
                        procesando = false;
                        destrabado = true;
                    }

                    if (hayConversacion && !atento && !procesando && !EstaOcupado &&
                        ahora - ultimaRespuesta > DuracionMemoriaConversacion)
                    {
                        hayConversacion = false;
                        vencioConversacion = true;
                    }
                }

                if (vencioVentana)
                    Console.WriteLine("[MIC] Se cerró la ventana. Vuelvo a esperar \"oye PathFinder\".");

                if (destrabado)
                    Console.WriteLine("[MIC] La orden no terminó a tiempo; micrófono reactivado.");

                if (vencioConversacion)
                    ConversacionTerminada?.Invoke();
            }
        }

        // =====================================================================
        //  UTILIDADES DE TEXTO
        // =====================================================================

        private static string Normalizar(string texto)
        {
            var sb = new StringBuilder(texto.Length);
            foreach (char c in texto.ToLowerInvariant())
            {
                char limpio = c switch
                {
                    'á' or 'à' or 'ä' or 'â' => 'a',
                    'é' or 'è' or 'ë' or 'ê' => 'e',
                    'í' or 'ì' or 'ï' or 'î' => 'i',
                    'ó' or 'ò' or 'ö' or 'ô' => 'o',
                    'ú' or 'ù' or 'ü' or 'û' => 'u',
                    'ñ' => 'n',
                    _ => char.IsLetterOrDigit(c) ? c : ' '
                };
                sb.Append(limpio);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Simplifica una palabra a "cómo suena", para comparar "pas fainder" con "pathfinder".
        /// </summary>
        private static string ClaveFonetica(string s)
        {
            s = s.Replace("th", "t").Replace("ph", "f").Replace("h", "")
                 .Replace("ai", "i").Replace("ei", "i").Replace("ay", "i")
                 .Replace("z", "s").Replace("ce", "se").Replace("ci", "si")
                 .Replace("v", "b").Replace("y", "i").Replace("w", "u");

            // Letras repetidas seguidas cuentan como una
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                if (sb.Length == 0 || sb[^1] != c) sb.Append(c);
            return sb.ToString();
        }

        private static int Levenshtein(string a, string b)
        {
            int[] previo = new int[b.Length + 1];
            int[] actual = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) previo[j] = j;

            for (int i = 1; i <= a.Length; i++)
            {
                actual[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int costo = a[i - 1] == b[j - 1] ? 0 : 1;
                    actual[j] = Math.Min(Math.Min(actual[j - 1] + 1, previo[j] + 1), previo[j - 1] + costo);
                }
                (previo, actual) = (actual, previo);
            }
            return previo[b.Length];
        }

        // =====================================================================

        public void DetenerEscucha()
        {
            escuchando = false;
            try
            {
                if (procesoMic is { HasExited: false })
                    procesoMic.Kill();
            }
            catch { }
        }

        public void Dispose()
        {
            DetenerEscucha();
            try
            {
                hiloMic?.Join(TimeSpan.FromSeconds(2));
                var todas = new[] { colaInmediata, colaReanudar, colaPeligro, colaNavegacion, colaNormal };
                foreach (var c in todas) c.CompleteAdding();
                piper?.Interrumpir();
                hiloVoz.Join(TimeSpan.FromSeconds(3));
                foreach (var c in todas) c.Dispose();
            }
            catch { }
            piper?.Dispose();
        }

        private static string? BuscarEnPath(string programa)
        {
            string? path = Environment.GetEnvironmentVariable("PATH");
            if (path == null) return null;

            foreach (string dir in path.Split(Path.PathSeparator))
            {
                string candidato = Path.Combine(dir, programa);
                if (File.Exists(candidato)) return candidato;
            }
            return null;
        }
    }

    /// <summary>
    /// Enlace mínimo a la librería nativa de Vosk (libvosk.so).
    /// </summary>
    internal static class Vosk
    {
        private const string Lib = "vosk"; // .NET busca libvosk.so

        [DllImport(Lib)]
        public static extern void vosk_set_log_level(int level);

        [DllImport(Lib)]
        public static extern IntPtr vosk_model_new([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [DllImport(Lib)]
        public static extern void vosk_model_free(IntPtr model);

        [DllImport(Lib)]
        public static extern IntPtr vosk_recognizer_new(IntPtr model, float sampleRate);

        [DllImport(Lib)]
        public static extern int vosk_recognizer_accept_waveform(IntPtr recognizer, byte[] data, int length);

        [DllImport(Lib)]
        public static extern IntPtr vosk_recognizer_result(IntPtr recognizer);

        [DllImport(Lib)]
        public static extern IntPtr vosk_recognizer_partial_result(IntPtr recognizer);

        [DllImport(Lib)]
        public static extern void vosk_recognizer_reset(IntPtr recognizer);

        [DllImport(Lib)]
        public static extern void vosk_recognizer_free(IntPtr recognizer);
    }
}

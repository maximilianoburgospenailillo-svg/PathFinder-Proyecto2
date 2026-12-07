using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PathFinderApp
{
    /// <summary>
    /// Por dónde sale el audio.
    ///   - Recomendado: PATHFINDER_PARLANTE vacío -> salida del sistema (PipeWire), con los
    ///     audífonos elegidos como salida en el escritorio. PipeWire comparte el audífono
    ///     entre el micrófono y la voz sin conflictos.
    ///   - PATHFINDER_PARLANTE=plughw:... abre la tarjeta directo y en exclusiva: con algunos
    ///     audífonos USB inalámbricos choca con el micrófono. Si eso falla, se vuelve solo
    ///     a la salida del sistema.
    /// </summary>
    public static class SalidaAudio
    {
        private static volatile string? dispositivo = Calcular();

        public static string? Dispositivo => dispositivo;

        private static string? Calcular()
        {
            string? parlante = Environment.GetEnvironmentVariable("PATHFINDER_PARLANTE")?.Trim();
            return string.IsNullOrWhiteSpace(parlante) || parlante == "default" ? null : parlante;
        }

        /// <summary>El dispositivo configurado falló: desde ahora se usa la salida del sistema.</summary>
        public static void UsarSalidaDelSistema(string motivo)
        {
            if (dispositivo == null) return;
            Console.WriteLine($"[VOZ] La salida \"{dispositivo}\" falló ({motivo}). Uso la salida del sistema.");
            dispositivo = null;
        }

        public static string Descripcion =>
            Dispositivo ?? "salida del sistema (elige los audífonos como salida en el escritorio)";
    }

    /// <summary>
    /// Voz neuronal natural con Piper (offline).
    /// Se levanta el servidor HTTP de Piper una sola vez para que el modelo quede cargado
    /// en memoria; así cada frase tarda una fracción de segundo en vez de 3-4 s.
    /// </summary>
    public sealed class VozPiper : IDisposable
    {
        private static readonly string[] FrasesFrecuentes =
        {
            "Te escucho.", "Analizando.", "Un momento.", "Buscando tu ubicación.", "Calculando ruta.",
            "Buscando otro camino.", "Vas bien.", "Gira un poco a la derecha.", "Gira un poco a la izquierda.",
            "Vas al revés. Date vuelta.", "Gira a la derecha.", "Gira a la izquierda.", "Llegaste.",
            "Navegación terminada.", "De nada.", "Listo.", "No te entendí. Repite, por favor.", "PathFinder iniciado.",
            "Escucha el tránsito antes de cruzar.", "Espera la luz verde y escucha el tránsito."
        };

        private readonly string python;
        private readonly string modelo;
        private readonly int puerto;
        private readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private readonly Dictionary<string, byte[]> cache = new Dictionary<string, byte[]>();
        private readonly object lockCache = new object();
        private readonly TaskCompletionSource<bool> listo =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private Process? servidor;
        private string ruta = "/";

        public enum Resultado { Completo, Interrumpido, NoDisponible }

        // Reproducción en curso (para poder cortarla con una alerta inmediata)
        private Process? reproduciendo;
        private volatile bool cortadoAProposito;   // Interrumpir(): no es una falla del parlante
        private readonly object lockReproduccion = new object();

        // length_scale de Piper: menor = más rápido. PATHFINDER_VELOCIDAD=1.3 -> 30 % más rápido
        private static readonly double EscalaLargo = 1.0 / (
            double.TryParse(Environment.GetEnvironmentVariable("PATHFINDER_VELOCIDAD"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0.5 && v < 2.5
                ? v : 1.3);

        private VozPiper(string python, string modelo, int puerto)
        {
            this.python = python;
            this.modelo = modelo;
            this.puerto = puerto;
        }

        public static VozPiper? Crear()
        {
            string dir = AppContext.BaseDirectory;
            string python = Environment.GetEnvironmentVariable("PATHFINDER_PIPER_PYTHON")
                            ?? Path.Combine(dir, "piper-env", "bin", "python");
            string voz = Environment.GetEnvironmentVariable("PATHFINDER_VOZ") ?? "es_MX-ald-medium";
            string modelo = voz.EndsWith(".onnx") ? voz : Path.Combine(dir, "voces", voz + ".onnx");
            int puerto = int.TryParse(Environment.GetEnvironmentVariable("PATHFINDER_PIPER_PUERTO"), out int p) ? p : 5123;

            if (!File.Exists(python))
            {
                Console.WriteLine($"[VOZ] Piper no está instalado ({python}). Ejecuta instalar_pathfinder.sh. Uso espeak.");
                return null;
            }
            if (!File.Exists(modelo) || !File.Exists(modelo + ".json"))
            {
                Console.WriteLine($"[VOZ] No encontré la voz {modelo} (+ .json). Uso espeak.");
                return null;
            }

            var v = new VozPiper(python, modelo, puerto);
            v.Iniciar();
            return v;
        }

        private void Iniciar()
        {
            var psi = new ProcessStartInfo
            {
                FileName = python,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string a in new[] { "-m", "piper.http_server", "-m", modelo,
                                         "--host", "127.0.0.1", "--port", puerto.ToString() })
                psi.ArgumentList.Add(a);

            servidor = Process.Start(psi);
            if (servidor == null)
            {
                listo.TrySetResult(false);
                return;
            }

            // Solo se muestran errores (Flask anota cada petición y llenaría la consola)
            DataReceivedEventHandler log = (_, e) =>
            {
                if (e.Data != null && (e.Data.Contains("rror") || e.Data.Contains("Traceback") || e.Data.Contains("No module")))
                    Console.WriteLine($"[VOZ/piper] {e.Data}");
            };
            servidor.OutputDataReceived += log;
            servidor.ErrorDataReceived += log;
            servidor.BeginOutputReadLine();
            servidor.BeginErrorReadLine();

            Console.WriteLine($"[VOZ] Cargando voz natural ({Path.GetFileNameWithoutExtension(modelo)})...");
            _ = EsperarServidorAsync();
        }

        private async Task EsperarServidorAsync()
        {
            DateTime limite = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < limite)
            {
                if (servidor == null || servidor.HasExited)
                {
                    Console.WriteLine("[VOZ] El servidor de Piper se cerró. Uso espeak.");
                    listo.TrySetResult(false);
                    return;
                }

                try
                {
                    byte[]? prueba = await SintetizarAsync("Hola.");
                    if (prueba != null)
                    {
                        Console.WriteLine("[VOZ] Voz natural lista.");
                        listo.TrySetResult(true);

                        // Pre-genera las frases cortas para que suenen al instante
                        foreach (string f in FrasesFrecuentes)
                            await ObtenerAudioAsync(f);
                        return;
                    }
                }
                catch { /* aún no levanta */ }

                await Task.Delay(1000);
            }

            Console.WriteLine("[VOZ] Piper no respondió a tiempo. Uso espeak.");
            listo.TrySetResult(false);
        }

        private bool EstaListo(TimeSpan espera)
        {
            try
            {
                return listo.Task.Wait(espera) && listo.Task.Result && servidor is { HasExited: false };
            }
            catch { return false; }
        }

        /// <summary>
        /// Habla el texto (bloquea hasta terminar). Se detiene si "cancelado" pasa a true
        /// (alerta inmediata). NoDisponible = que hable espeak.
        /// </summary>
        public Resultado Decir(string texto, Func<bool> cancelado)
        {
            // La primera vez se espera a que cargue el modelo (unos segundos en la Pi 4)
            if (!EstaListo(TimeSpan.FromSeconds(30)))
                return Resultado.NoDisponible;

            List<string> frases = DividirEnFrases(texto);
            if (frases.Count == 0) return Resultado.Completo;

            // Mientras suena una frase se va generando la siguiente
            Task<byte[]?> siguiente = ObtenerAudioAsync(frases[0]);
            bool algoSono = false;

            for (int i = 0; i < frases.Count; i++)
            {
                if (cancelado()) return Resultado.Interrumpido;

                byte[]? wav = siguiente.GetAwaiter().GetResult();
                if (i + 1 < frases.Count)
                    siguiente = ObtenerAudioAsync(frases[i + 1]);

                if (cancelado()) return Resultado.Interrumpido;

                if (wav == null)
                {
                    if (!algoSono) return Resultado.NoDisponible;
                    continue;
                }

                Reproducir(wav);
                algoSono = true;
            }
            return cancelado() ? Resultado.Interrumpido : Resultado.Completo;
        }

        /// <summary>Corta en seco el audio que está sonando.</summary>
        public void Interrumpir()
        {
            lock (lockReproduccion)
            {
                cortadoAProposito = true;
                try
                {
                    if (reproduciendo is { HasExited: false })
                        reproduciendo.Kill();
                }
                catch { }
            }
        }

        private async Task<byte[]?> ObtenerAudioAsync(string frase)
        {
            bool corta = frase.Length <= 40;
            if (corta)
            {
                lock (lockCache)
                {
                    if (cache.TryGetValue(frase, out byte[]? guardado))
                        return guardado;
                }
            }

            byte[]? wav;
            try { wav = await SintetizarAsync(frase); }
            catch (Exception ex)
            {
                Console.WriteLine($"[VOZ] Piper falló: {ex.Message}");
                return null;
            }

            if (wav != null && corta)
            {
                lock (lockCache)
                {
                    if (cache.Count < 100) cache[frase] = wav;
                }
            }
            return wav;
        }

        private async Task<byte[]?> SintetizarAsync(string texto)
        {
            string json = JsonSerializer.Serialize(new { text = texto, length_scale = EscalaLargo });
            string[] rutas = ruta == "/" ? new[] { "/", "/synthesize" } : new[] { ruta };

            foreach (string r in rutas)
            {
                using var contenido = new StringContent(json, Encoding.UTF8, "application/json");
                using HttpResponseMessage resp = await http.PostAsync($"http://127.0.0.1:{puerto}{r}", contenido);

                if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.MethodNotAllowed)
                    continue;
                if (!resp.IsSuccessStatusCode)
                    return null;

                byte[] wav = await resp.Content.ReadAsByteArrayAsync();
                bool esWav = wav.Length > 44 && wav[0] == 'R' && wav[1] == 'I' && wav[2] == 'F' && wav[3] == 'F';
                if (!esWav) return null;

                ruta = r;
                return wav;
            }
            return null;
        }

        private void Reproducir(byte[] wav, bool reintento = false)
        {
            string? dispositivoUsado = SalidaAudio.Dispositivo;
            var psi = new ProcessStartInfo
            {
                FileName = "aplay",
                UseShellExecute = false,
                RedirectStandardInput = true,
                CreateNoWindow = true
            };
            psi.RedirectStandardError = true;
            psi.ArgumentList.Add("-q");
            if (dispositivoUsado != null)
            {
                psi.ArgumentList.Add("-D");
                psi.ArgumentList.Add(dispositivoUsado);
            }
            psi.ArgumentList.Add("-");

            using Process? p = Process.Start(psi);
            if (p == null) return;
            lock (lockReproduccion) { reproduciendo = p; cortadoAProposito = false; }
            var errores = new System.Text.StringBuilder();
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) errores.AppendLine(e.Data); };
            p.BeginErrorReadLine();

            try
            {
                p.StandardInput.BaseStream.Write(wav, 0, wav.Length);
                p.StandardInput.Close();
            }
            catch (IOException) { }   // se cortó (Interrumpir) o aplay falló

            // Nunca esperar para siempre: duración del audio + 4 s de margen
            int maxMs = (int)(DuracionWav(wav) * 1000) + 4000;
            bool termino = p.WaitForExit(maxMs);
            if (!termino)
            {
                try { p.Kill(); } catch { }
                Console.WriteLine("[VOZ] aplay no terminó a tiempo; se cortó para no bloquear el programa.");
            }
            lock (lockReproduccion) { reproduciendo = null; }

            // Si el dispositivo configurado falló (ocupado, no existe...), se pasa a la salida
            // del sistema y se repite esta frase una vez
            bool fallo = !cortadoAProposito && (!termino || (p.HasExited && p.ExitCode != 0));
            if (fallo && dispositivoUsado != null && !reintento)
            {
                string motivo = errores.ToString().Trim();
                SalidaAudio.UsarSalidaDelSistema(string.IsNullOrEmpty(motivo) ? "no respondió" : motivo);
                Reproducir(wav, reintento: true);
            }
        }

        /// <summary>Segundos de audio de un WAV (según su cabecera).</summary>
        private static double DuracionWav(byte[] wav)
        {
            if (wav.Length < 44) return 1;
            int bytesPorSegundo = BitConverter.ToInt32(wav, 28);
            return bytesPorSegundo > 0 ? (wav.Length - 44) / (double)bytesPorSegundo : 10;
        }

        private static List<string> DividirEnFrases(string texto)
        {
            var resultado = new List<string>();
            string actual = "";

            foreach (string parte in Regex.Split(texto.Trim(), @"(?<=[\.\!\?;:])\s+"))
            {
                if (string.IsNullOrWhiteSpace(parte)) continue;
                actual = actual.Length == 0 ? parte : actual + " " + parte;

                // Frases muy cortas se juntan con la siguiente para que no suene entrecortado
                if (actual.Length >= 20)
                {
                    resultado.Add(actual);
                    actual = "";
                }
            }
            if (actual.Length > 0) resultado.Add(actual);
            return resultado;
        }

        public void Dispose()
        {
            try
            {
                if (servidor is { HasExited: false })
                    servidor.Kill(entireProcessTree: true);
            }
            catch { }
            servidor?.Dispose();
            http.Dispose();
        }
    }
}

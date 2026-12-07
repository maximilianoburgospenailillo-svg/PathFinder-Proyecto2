using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace PathFinderApp
{
    /// <summary>
    /// Captura la cámara con ffmpeg (sin OpenCV ni librerías nativas extra).
    /// ffmpeg deja siempre la foto más reciente (JPEG 640x480, 2 por segundo) en /dev/shm
    /// (memoria RAM). Cuando el usuario pide algo, se toma esa foto y se manda a Gemini.
    ///
    ///  - Webcam USB: ffmpeg lee /dev/videoN directo (v4l2).
    ///  - Cámara de cinta CSI (PATHFINDER_CSI=1): rpicam-vid la lee con libcamera y le pasa
    ///    un video MJPEG a ffmpeg por una tubería:  rpicam-vid ... -o - | ffmpeg -f mjpeg -i - ...
    /// </summary>
    public sealed class CamaraFFmpeg : IDisposable
    {
        private readonly string dispositivo;
        private readonly string rutaJpeg;
        private readonly object lockProceso = new object();
        private Process? proceso;
        private DateTime inicioUtc;
        private bool usarMjpeg = true;
        private readonly bool csi = Environment.GetEnvironmentVariable("PATHFINDER_CSI") == "1";

        /// <summary>
        /// Giro de la imagen en grados, en sentido del reloj (0, 90, 180 o 270), para cuando la cámara
        /// va montada de lado. Ej.: cámara con la cinta saliendo hacia la derecha = 270.
        /// </summary>
        private static readonly int rotacion =
            int.TryParse(Environment.GetEnvironmentVariable("PATHFINDER_ROTACION"), out int r) && r is 90 or 180 or 270 ? r : 0;

        /// <summary>Cámara NoIR (sin filtro infrarrojo): se usa su ajuste de color propio de libcamera.</summary>
        public static bool EsNoIR => Environment.GetEnvironmentVariable("PATHFINDER_NOIR") == "1";

        /// <summary>Filtro de ffmpeg: 2 fotos por segundo + el giro que corresponda.</summary>
        private static string FiltroVideo(bool escalar)
        {
            string giro = rotacion switch
            {
                90 => ",transpose=1",       // 90° en sentido del reloj
                270 => ",transpose=2",      // 90° contra el reloj
                180 => ",hflip,vflip",
                _ => ""
            };
            return "fps=2" + (escalar ? ",scale=640:480" : "") + giro;
        }

        public CamaraFFmpeg(int indice)
        {
            dispositivo = $"/dev/video{indice}";
            rutaJpeg = Path.Combine(Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath(),
                                    $"pathfinder_{Environment.ProcessId}.jpg");
        }

        /// <summary>True si ffmpeg está corriendo.</summary>
        public bool EnMarcha
        {
            get
            {
                lock (lockProceso)
                {
                    try { return proceso is { HasExited: false }; }
                    catch { return false; }
                }
            }
        }

        public bool Iniciar()
        {
            Detener();

            if (csi) return IniciarCsi();

            if (!File.Exists(dispositivo))
            {
                Console.WriteLine($"[CÁMARA] No existe {dispositivo}. ¿Está conectada la webcam? (v4l2-ctl --list-devices)");
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            void Arg(params string[] valores)
            {
                foreach (string v in valores) psi.ArgumentList.Add(v);
            }

            Arg("-hide_banner", "-loglevel", "error", "-nostdin", "-y");

            // Entrada: la webcam
            Arg("-f", "v4l2");
            if (usarMjpeg) Arg("-input_format", "mjpeg");
            Arg("-video_size", "640x480", "-framerate", "15", "-i", dispositivo);

            // Salida: la foto más reciente para la IA.
            // atomic_writing: se escribe a un temporal y se renombra, así nunca se lee a medias.
            Arg("-vf", FiltroVideo(escalar: true), "-q:v", "5",
                "-f", "image2", "-update", "1", "-atomic_writing", "1", rutaJpeg);

            try
            {
                Process p = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar ffmpeg.");
                p.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                        Console.WriteLine($"[CÁMARA/ffmpeg] {e.Data}");
                };
                p.BeginErrorReadLine();

                lock (lockProceso) { proceso = p; }
                inicioUtc = DateTime.UtcNow;

                Console.WriteLine($"[CÁMARA] Cámara iniciada: {dispositivo} 640x480 ({(usarMjpeg ? "MJPEG" : "formato por defecto")}).");
                return true;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Console.WriteLine("[CÁMARA] No está instalado ffmpeg: sudo apt install ffmpeg");
                return false;
            }
        }

        // =====================================================================
        //  Cámara de cinta (CSI): rpicam-vid → tubería → ffmpeg
        // =====================================================================

        private bool IniciarCsi()
        {
            string? rpicam = BuscarEnPath("rpicam-vid") ?? BuscarEnPath("libcamera-vid");
            if (rpicam == null)
            {
                Console.WriteLine("[CÁMARA] No encontré rpicam-vid. Instálalo con: sudo apt install -y rpicam-apps");
                return false;
            }

            // Ajuste de color para la versión NoIR (Camera Module 2 NoIR = sensor imx219 sin filtro IR)
            string ajuste = "";
            if (EsNoIR)
            {
                foreach (string dir in new[] { "/usr/share/libcamera/ipa/rpi/vc4", "/usr/share/libcamera/ipa/rpi/pisp" })
                {
                    string f = Path.Combine(dir, "imx219_noir.json");
                    if (File.Exists(f)) { ajuste = f; break; }
                }
            }

            // $1 = programa de la cámara, $2 = foto de salida, $3 = filtro, $4 = ajuste NoIR (o vacío).
            // Se pasan aparte para no tener problemas de comillas.
            const string tuberia =
                "set -o pipefail; T=(); [ -n \"$4\" ] && T=(--tuning-file \"$4\"); " +
                "\"$1\" -t 0 -n -v 0 --width 640 --height 480 --framerate 10 \"${T[@]}\" --codec mjpeg -o - " +
                "| ffmpeg -hide_banner -loglevel error -nostdin -y -probesize 64k -analyzeduration 0 -f mjpeg -framerate 10 -i - " +
                "-vf \"$3\" -q:v 5 -f image2 -update 1 -atomic_writing 1 \"$2\"";

            var psi = new ProcessStartInfo
            {
                FileName = "/bin/bash",
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string a in new[] { "-c", tuberia, "pathfinder-camara", rpicam, rutaJpeg, FiltroVideo(escalar: false), ajuste })
                psi.ArgumentList.Add(a);
            psi.Environment["LIBCAMERA_LOG_LEVELS"] = "*:ERROR"; // sin la lluvia de mensajes INFO
            psi.Environment.Remove("LD_PRELOAD");               // por si quedó libcamerify de antes

            try
            {
                Process p = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar la cámara.");
                p.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                        Console.WriteLine($"[CÁMARA/csi] {e.Data}");
                };
                p.BeginErrorReadLine();

                lock (lockProceso) { proceso = p; }
                inicioUtc = DateTime.UtcNow;

                Console.WriteLine($"[CÁMARA] Cámara CSI iniciada con {Path.GetFileName(rpicam)} (640x480" +
                                  $"{(rotacion != 0 ? $", girada {rotacion}°" : "")}{(ajuste != "" ? ", ajuste NoIR" : "")}).");
                return true;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Console.WriteLine($"[CÁMARA] No pude iniciar la cámara CSI: {ex.Message}");
                return false;
            }
        }

        private static string? BuscarEnPath(string programa)
        {
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(':'))
            {
                string ruta = Path.Combine(dir, programa);
                if (File.Exists(ruta)) return ruta;
            }
            return null;
        }

        /// <summary>
        /// Se llama cuando ffmpeg se cerró solo. Si nunca alcanzó a sacar una foto,
        /// probablemente la cámara no soporta MJPEG: el próximo intento usa el otro formato.
        /// </summary>
        public void RegistrarCaida()
        {
            if (csi) return; // en CSI el formato lo maneja rpicam-vid
            bool sacoFoto = File.Exists(rutaJpeg) && File.GetLastWriteTimeUtc(rutaJpeg) >= inicioUtc;
            if (!sacoFoto) usarMjpeg = !usarMjpeg;
        }

        /// <summary>
        /// Devuelve la última foto en JPEG, o vacío si no hay una reciente (menos de 5 s).
        /// </summary>
        public byte[] ObtenerJpeg()
        {
            for (int intento = 0; intento < 5; intento++)
            {
                try
                {
                    if (File.Exists(rutaJpeg))
                    {
                        // Una foto vieja describiría una escena que ya no existe
                        if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(rutaJpeg)).TotalSeconds > 5)
                        {
                            Console.WriteLine("[CÁMARA] La última foto tiene más de 5 s, no se usa.");
                            return Array.Empty<byte>();
                        }

                        byte[] b = File.ReadAllBytes(rutaJpeg);
                        bool jpegCompleto = b.Length > 4 &&
                                            b[0] == 0xFF && b[1] == 0xD8 &&
                                            b[^2] == 0xFF && b[^1] == 0xD9;
                        if (jpegCompleto) return b;
                    }
                }
                catch (IOException) { /* se estaba renombrando justo ahora */ }

                Thread.Sleep(60);
            }
            return Array.Empty<byte>();
        }

        public void Detener()
        {
            lock (lockProceso)
            {
                try
                {
                    if (proceso is { HasExited: false })
                        proceso.Kill(entireProcessTree: true); // en CSI también cierra rpicam-vid y ffmpeg
                }
                catch { }
                try { proceso?.Dispose(); } catch { }
                proceso = null;
            }
        }

        public void Dispose()
        {
            Detener();
            try { if (File.Exists(rutaJpeg)) File.Delete(rutaJpeg); } catch { }
        }
    }
}

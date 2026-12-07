using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace PathFinderApp
{
    /// <summary>
    /// Enlace por cable USB con la(s) ESP32 (MPU-6050, sensores de distancia, motores de vibración
    /// y cámara con IA ligera). Protocolo: una línea JSON por mensaje, 115200 baudios.
    ///
    /// ESP32 -> Raspberry
    ///   {"t":"hola","fw":"1.0"}                                          al encender
    ///   {"t":"obs","dist":85,"dir":"frente","tipo":"persona","conf":0.82}  obstáculo detectado
    ///   {"t":"imu","mov":"caminando","gz":-12.5,"pasos":120,"rumbo":87.5} estado cada 1 s (latido)
    ///   {"t":"caida"}                                                    posible caída
    /// Raspberry -> ESP32
    ///   {"cmd":"vib","patron":"izquierda"}   patrones: izquierda, derecha, recto, vuelta, cruce, llegada, alerta
    ///
    /// Las líneas que no empiezan con '{' (mensajes de depuración de la ESP32) se ignoran.
    /// Si hay varias placas (por ejemplo, la cámara con IA en otra ESP32), se leen todas.
    /// </summary>
    public sealed class EspLink : IDisposable
    {
        public sealed record Obstaculo(int DistanciaCm, string Direccion, string Tipo, double Confianza, DateTime Cuando);

        public event Action<Obstaculo>? ObstaculoDetectado;
        public event Action? CaidaDetectada;

        private readonly ConcurrentDictionary<string, FileStream> escritores = new();
        private readonly ConcurrentDictionary<string, bool> abiertos = new();
        private readonly Thread buscador;
        private volatile bool activo = true;

        private long ultimoMensajeTicks;
        private volatile bool caminando;
        private readonly List<Obstaculo> recientes = new();

        /// <summary>True si alguna ESP32 envió algo en los últimos 5 s.</summary>
        public bool Conectada => DateTime.UtcNow.Ticks - Interlocked.Read(ref ultimoMensajeTicks) < TimeSpan.FromSeconds(5).Ticks;

        /// <summary>Según el MPU-6050: true si la persona está caminando.</summary>
        public bool Caminando => caminando;

        private long pasos = -1;
        private double rumbo;
        private readonly object lockImu = new();

        /// <summary>
        /// Pasos contados por el MPU-6050 desde que se encendió la ESP32 (-1 = firmware sin conteo).
        /// Se usa para navegar sin GPS: pasos × largo del paso ≈ distancia recorrida.
        /// </summary>
        public long Pasos { get { lock (lockImu) return pasos; } }

        /// <summary>Grados girados en total desde que se encendió (+ = hacia la derecha).</summary>
        public double Rumbo { get { lock (lockImu) return rumbo; } }

        /// <summary>True si la ESP32 está conectada y su firmware cuenta pasos (versión 2.1 o más nueva).</summary>
        public bool CuentaPasos => Conectada && Pasos >= 0;

        public EspLink()
        {
            buscador = new Thread(BuscarPuertos) { IsBackground = true, Name = "PathFinder-ESP32" };
            buscador.Start();
        }

        // =====================================================================
        //  Enviar
        // =====================================================================

        public void Vibrar(string patron)
        {
            if (escritores.IsEmpty) return;
            byte[] datos = Encoding.ASCII.GetBytes($"{{\"cmd\":\"vib\",\"patron\":\"{patron}\"}}\n");

            foreach (var (puerto, fs) in escritores)
            {
                try
                {
                    lock (fs)
                    {
                        fs.Write(datos, 0, datos.Length);
                        fs.Flush();
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ESP32] No pude escribir en {puerto}: {ex.Message}");
                }
            }
        }

        /// <summary>¿La ESP32 detectó hace poco algún obstáculo de estos tipos?</summary>
        public bool VioRecientemente(TimeSpan ventana, params string[] tipos)
        {
            lock (recientes)
            {
                return recientes.Any(o => DateTime.UtcNow - o.Cuando < ventana &&
                                          (tipos.Length == 0 || tipos.Contains(o.Tipo)));
            }
        }

        // =====================================================================
        //  Buscar y leer puertos
        // =====================================================================

        private void BuscarPuertos()
        {
            bool avisadoSinPlaca = false;

            while (activo)
            {
                List<string> candidatos = Candidatos();

                if (candidatos.Count == 0 && !avisadoSinPlaca)
                {
                    Console.WriteLine("[ESP32] No hay ninguna ESP32 conectada por USB (sigo buscando cada 5 s).");
                    avisadoSinPlaca = true;
                }

                foreach (string puerto in candidatos)
                {
                    if (abiertos.ContainsKey(puerto)) continue;
                    abiertos[puerto] = true;
                    avisadoSinPlaca = false;
                    new Thread(() => LeerPuerto(puerto)) { IsBackground = true, Name = $"ESP32-{Path.GetFileName(puerto)}" }.Start();
                }

                Thread.Sleep(5000);
            }
        }

        private static List<string> Candidatos()
        {
            // PATHFINDER_ESP32=/dev/ttyUSB0,/dev/ttyACM0  (si no se indica, se buscan todos los USB serie)
            string? config = Environment.GetEnvironmentVariable("PATHFINDER_ESP32");
            if (config == "0") return new List<string>();
            if (!string.IsNullOrWhiteSpace(config))
                return config.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                             .Where(File.Exists).ToList();

            try
            {
                return Directory.GetFiles("/dev", "ttyUSB*").Concat(Directory.GetFiles("/dev", "ttyACM*"))
                                .OrderBy(p => p).ToList();
            }
            catch { return new List<string>(); }
        }

        private void LeerPuerto(string puerto)
        {
            FileStream? lectura = null;
            try
            {
                // Configura el puerto: 115200 baudios, modo crudo, sin eco
                var psi = new ProcessStartInfo("stty")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true
                };
                foreach (string a in new[] { "-F", puerto, "115200", "raw", "-echo", "-echoe", "-echok", "-hupcl", "cs8", "-cstopb", "-parenb" })
                    psi.ArgumentList.Add(a);
                using (Process? p = Process.Start(psi))
                {
                    p?.WaitForExit(3000);
                    if (p != null && p.ExitCode != 0)
                        throw new IOException($"stty falló: {p.StandardError.ReadToEnd().Trim()} (¿tu usuario está en el grupo dialout?)");
                }

                lectura = new FileStream(puerto, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
                var escritura = new FileStream(puerto, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 1);
                escritores[puerto] = escritura;

                Console.WriteLine($"[ESP32] Puerto {puerto} abierto. Esperando mensajes...");
                using var lector = new StreamReader(lectura, Encoding.UTF8);

                string? linea;
                while (activo && (linea = lector.ReadLine()) != null)
                {
                    linea = linea.Trim();
                    if (linea.StartsWith('{'))
                        Procesar(puerto, linea);
                }
            }
            catch (Exception ex)
            {
                // Al cerrar PathFinder el corte es esperado; nunca se deja escapar la excepción (botaría el programa)
                if (activo) Console.WriteLine($"[ESP32] Se perdió la conexión con {puerto}: {ex.Message}");
            }
            finally
            {
                if (escritores.TryRemove(puerto, out FileStream? fs))
                {
                    try { fs.Dispose(); } catch { }
                }
                try { lectura?.Dispose(); } catch { }
                abiertos.TryRemove(puerto, out _);
            }
        }

        private void Procesar(string puerto, string linea)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(linea);
                JsonElement r = doc.RootElement;
                string tipoMensaje = r.TryGetProperty("t", out JsonElement t) ? t.GetString() ?? "" : "";

                Interlocked.Exchange(ref ultimoMensajeTicks, DateTime.UtcNow.Ticks);

                switch (tipoMensaje)
                {
                    case "hola":
                        string fw = r.TryGetProperty("fw", out JsonElement f) ? f.GetString() ?? "?" : "?";
                        Console.WriteLine($"[ESP32] Conectada en {puerto} (firmware {fw}).");
                        break;

                    case "imu":
                        bool camina = r.TryGetProperty("mov", out JsonElement m) && m.GetString() == "caminando";
                        if (camina != caminando)
                            Console.WriteLine($"[ESP32] Movimiento: {(camina ? "caminando" : "detenido")}");
                        caminando = camina;
                        if (r.TryGetProperty("pasos", out JsonElement pa) && r.TryGetProperty("rumbo", out JsonElement ru))
                        {
                            lock (lockImu)
                            {
                                pasos = pa.GetInt64();
                                rumbo = ru.GetDouble();
                            }
                        }
                        break;

                    case "obs":
                        var o = new Obstaculo(
                            r.TryGetProperty("dist", out JsonElement d) ? d.GetInt32() : 0,
                            r.TryGetProperty("dir", out JsonElement di) ? di.GetString() ?? "frente" : "frente",
                            (r.TryGetProperty("tipo", out JsonElement ti) ? ti.GetString() ?? "" : "").Trim().ToLowerInvariant(),
                            r.TryGetProperty("conf", out JsonElement c) ? c.GetDouble() : 0,
                            DateTime.UtcNow);

                        lock (recientes)
                        {
                            recientes.RemoveAll(x => DateTime.UtcNow - x.Cuando > TimeSpan.FromSeconds(30));
                            recientes.Add(o);
                        }
                        ObstaculoDetectado?.Invoke(o);
                        break;

                    case "caida":
                        Console.WriteLine("[ESP32] ¡Posible caída detectada!");
                        CaidaDetectada?.Invoke();
                        break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ESP32] Mensaje no válido ({ex.Message}): {linea}");
            }
        }

        public void Dispose()
        {
            activo = false;
            foreach (var fs in escritores.Values)
            {
                try { fs.Dispose(); } catch { }
            }
        }
    }
}

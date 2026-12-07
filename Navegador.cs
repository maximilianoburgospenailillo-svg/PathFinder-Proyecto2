using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PathFinderApp
{
    /// <summary>
    /// Navegación peatonal paso a paso, pensada para personas ciegas:
    ///  - Da UNA indicación a la vez, según la posición GPS (aviso previo ~30 m y aviso justo en el giro).
    ///  - Al empezar, confirma si la persona camina en la dirección correcta (no usa "norte/sur").
    ///  - Avisa con anticipación cruces, pasos de cebra, escaleras, tramos sin vereda, pasajes y obras.
    ///  - Si se sale de la ruta o va en sentido contrario, avisa y recalcula.
    ///  - Mientras navega, revisa la cámara cada pocos segundos buscando peligros (hoyos, calle cerrada...).
    /// </summary>
    public sealed partial class Navegador : IDisposable
    {
        private const double DistAvisoPrevio = 35;     // m: "En 30 metros, gira a la derecha..."
        private const double DistAvisoGiro = 10;       // m: "Gira a la derecha..."
        private const double DistAvisoSensible = 25;   // m: "Atención: en 20 metros hay un paso de cebra"
        private const double DistLlegada = 15;         // m
        private const double DistFueraDeRuta = 25;     // m

        private readonly GpsService gps;
        private readonly ServicioRutas rutas;
        private readonly AudioAssistant audio;
        private readonly GeminiVisionService gemini;
        private readonly CamaraFFmpeg camara;
        private readonly EspLink? esp;   // vibración en los giros + MPU-6050 (opcional)

        private readonly object lk = new object();
        private CancellationTokenSource? cts;
        private Ruta? ruta;
        private string destinoNombre = "";
        private double destLat, destLon;

        private int progreso;            // índice de la forma más cercano a la persona
        private double recorrido;        // metros avanzados sobre la ruta
        private int siguiente;           // próxima maniobra a anunciar
        private int estadoManiobra;      // 0 nada dicho, 1 aviso previo dicho, 2 aviso del giro dicho
        private string ultimaIndicacion = "";
        private double avanceUltimoGiro;  // metros recorridos cuando se pasó el último giro
        private static bool recordoBaston; // "Usa tu bastón" solo en la primera ruta

        private bool orientacionOk;
        private DateTime ultimaOrientacion = DateTime.MinValue;
        private int lecturasContrarias;
        private DateTime ultimoAvisoContrario = DateTime.MinValue;
        private int lecturasFuera;
        private DateTime ultimoRecalculo = DateTime.MinValue;
        private volatile bool recalculando;
        private bool sinGps;
        private DateTime ultimoAvisoSinGps = DateTime.MinValue;

        private readonly List<(double Lat, double Lon)> zonasEvitar = new();
        private (double Lat, double Lon, DateTime Cuando)? ultimoBloqueo;
        private readonly List<(HashSet<string> Palabras, DateTime Cuando)> alertasRecientes = new();

        public Navegador(GpsService gps, ServicioRutas rutas, AudioAssistant audio,
                         GeminiVisionService gemini, CamaraFFmpeg camara, EspLink? esp = null)
        {
            this.gps = gps;
            this.rutas = rutas;
            this.audio = audio;
            this.gemini = gemini;
            this.camara = camara;
            this.esp = esp;
        }

        public bool Activo
        {
            get { lock (lk) { return ruta != null; } }
        }

        // =====================================================================
        //  Comandos
        // =====================================================================

        public async Task<string> IniciarAsync(string nombre, double lat, double lon)
        {
            Detener();

            if (!gps.TienePosicion(out double la, out double lo))
                return "No tengo señal GPS. Sal a un lugar abierto.";

            zonasEvitar.Clear();
            Ruta nueva;
            try
            {
                nueva = await rutas.CalcularAsync(la, lo, lat, lon, zonasEvitar);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RUTA] Error: {ex.Message}");
                // Errores del mapa local que sirven al usuario ("estás muy lejos de una calle del mapa")
                return ex.Message.StartsWith("estás") || ex.Message.StartsWith("el destino")
                    ? $"No pude calcular la ruta: {ex.Message}."
                    : "No pude calcular la ruta. Prueba otro destino.";
            }

            try { await rutas.AgregarPuntosSensiblesAsync(nueva); }
            catch (Exception ex) { Console.WriteLine($"[RUTA] Sin puntos sensibles: {ex.Message}"); }

            string inicio = InstruccionInicial(nueva);
            var nuevoCts = new CancellationTokenSource();
            lock (lk)
            {
                ruta = nueva;
                destinoNombre = nombre;
                destLat = lat;
                destLon = lon;
                ReiniciarProgreso();
                ultimaIndicacion = inicio;
                cts = nuevoCts;
            }

            CancellationToken token = nuevoCts.Token;
            _ = Task.Run(() => CicloAsync(token));
            _ = Task.Run(() => VigilanciaAsync(token));

            string resumen = $"Ruta de {TextoDistancia(nueva.LargoM)}, unos {Minutos(nueva.TiempoS)}. ";
            if (!recordoBaston)
            {
                resumen += "Usa tu bastón. ";
                recordoBaston = true;
            }
            return resumen + inicio;
        }

        public string Detener()
        {
            lock (lk)
            {
                bool habia = ruta != null;
                modoCuadras = false;
                cts?.Cancel();
                cts = null;
                ruta = null;
                return habia ? "Navegación terminada." : "No hay ninguna ruta activa.";
            }
        }

        public string Repetir()
        {
            lock (lk)
            {
                if (ruta == null) return "No hay ninguna ruta activa.";
                return string.IsNullOrWhiteSpace(ultimaIndicacion) ? "Sigue derecho por la ruta." : ultimaIndicacion;
            }
        }

        public string CuantoFalta()
        {
            lock (lk)
            {
                if (ruta == null) return "No hay ninguna ruta activa.";
                if (modoCuadras) return CuantoFaltaCuadras(ruta);

                double restante = Math.Max(0, ruta.LargoM - recorrido);
                string texto = $"Faltan {TextoDistancia(restante)}, unos {Minutos(restante / 1.0)}.";

                Maniobra? giro = ProximoGiro(ruta, siguiente);
                if (giro != null && !EsDestino(giro))
                {
                    double d = Math.Max(5, ruta.Acumulado[giro.IndiceInicio] - recorrido);
                    texto += $" Luego, {GiroCorto(giro.Tipo)} en {Redondear(d)} metros.";
                }
                return texto;
            }
        }

        /// <summary>"Otra ruta": evita el tramo de adelante (o donde se vio el bloqueo) y recalcula.</summary>
        public async Task<string> OtraRutaAsync()
        {
            (double Lat, double Lon) evitar;
            lock (lk)
            {
                if (ruta == null) return "No hay ninguna ruta activa.";
                if (modoCuadras)
                    return "Sin GPS no puedo buscar otro camino desde aquí. Di cancelar ruta y vuelve a pedirla " +
                           "diciéndome en qué esquina estás.";

                if (ultimoBloqueo is { } b && DateTime.UtcNow - b.Cuando < TimeSpan.FromMinutes(2))
                {
                    evitar = (b.Lat, b.Lon);
                }
                else
                {
                    // ~15 m más adelante por la ruta
                    double objetivo = recorrido + 15;
                    int i = progreso;
                    while (i < ruta.Forma.Count - 1 && ruta.Acumulado[i] < objetivo) i++;
                    evitar = ruta.Forma[i];
                }
                zonasEvitar.Add(evitar);
            }

            bool ok = await RecalcularAsync();
            if (!ok) return "No hay otro camino. Vuelve con cuidado o pide ayuda.";
            lock (lk) { return "Otro camino listo. " + ultimaIndicacion; }
        }

        // =====================================================================
        //  Ciclo de guiado (1 vez por segundo)
        // =====================================================================

        private async Task CicloAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(1000, ct); }
                catch (OperationCanceledException) { break; }

                if (recalculando) continue;

                try { Paso(); }
                catch (Exception ex) { Console.WriteLine($"[NAV] Error: {ex.Message}"); }
            }
        }

        private void Paso()
        {
            Ruta? r;
            lock (lk) { r = ruta; }
            if (r == null) return;

            // --- Sin GPS: se guía por cuadras (pasos del MPU + "llegué") ---
            if (modoCuadras)
            {
                PasoCuadras(r);
                return;
            }

            // --- GPS ---
            if (!gps.ObtenerLectura(out double la, out double lo, out double? vel, out double? rumbo))
            {
                if (!sinGps) sinGpsDesde = DateTime.UtcNow;
                // Sin GPS por más de 20 s: si la ruta es del mapa local, se sigue por cuadras
                if (sinGps && DateTime.UtcNow - sinGpsDesde > TimeSpan.FromSeconds(20) && r.Local && PasarACuadras(r))
                    return;
                if (!sinGps || DateTime.UtcNow - ultimoAvisoSinGps > TimeSpan.FromMinutes(1))
                {
                    audio.HablarNavegacion("Sin señal GPS. Avanza con cuidado.");
                    ultimoAvisoSinGps = DateTime.UtcNow;
                }
                sinGps = true;
                return;
            }
            if (sinGps)
            {
                sinGps = false;
                audio.HablarNavegacion("GPS recuperado.");
            }

            // --- ¿Dónde estoy dentro de la ruta? ---
            (int idx, double lateral, double avance) = Proyectar(r, la, lo);
            lock (lk)
            {
                if (ruta != r) return; // cambió la ruta mientras tanto
                progreso = idx;
                recorrido = avance;
            }

            // --- Llegada ---
            if (Geo.Distancia(la, lo, destLat, destLon) <= DistLlegada || r.LargoM - avance <= 8)
            {
                Maniobra? final = r.Maniobras.LastOrDefault(EsDestino);
                string lado = final?.Tipo == 5 ? ", a tu derecha" : final?.Tipo == 6 ? ", a tu izquierda" : "";
                esp?.Vibrar("llegada");
                audio.HablarNavegacion($"Llegaste{lado}.");
                Detener();
                return;
            }

            // --- Fuera de ruta ---
            if (lateral > DistFueraDeRuta)
            {
                lecturasFuera++;
                if (lecturasFuera >= 4 && DateTime.UtcNow - ultimoRecalculo > TimeSpan.FromSeconds(20))
                {
                    lecturasFuera = 0;
                    audio.HablarNavegacion("Te saliste de la ruta. Recalculando.");
                    _ = Task.Run(async () =>
                    {
                        bool ok = await RecalcularAsync();
                        string texto;
                        lock (lk) { texto = ok ? ultimaIndicacion : "No pude recalcular. Reintento pronto."; }
                        audio.HablarNavegacion(texto);
                    });
                }
                return;
            }
            lecturasFuera = 0;

            // --- Dirección de avance ---
            // Si la ESP32 está conectada, su MPU-6050 dice con certeza si la persona camina;
            // si no, se usa la velocidad del GPS (poco precisa a paso de peatón).
            bool caminando = esp != null && esp.Conectada ? esp.Caminando : vel > 0.4;
            if (rumbo.HasValue && caminando)
                RevisarDireccion(r, idx, avance, rumbo.Value);

            // --- Lugares delicados (cruces, escaleras, sin vereda...) ---
            foreach (PuntoSensible p in r.Sensibles)
            {
                if (p.IndiceRuta < idx - 2) continue; // ya pasó
                double d = p.Puntos.Min(q => Geo.Distancia(la, lo, q.Lat, q.Lon));

                if (!p.AvisoLejos && d <= DistAvisoSensible)
                {
                    p.AvisoLejos = true;
                    audio.HablarNavegacion(d > 8
                        ? $"{p.Descripcion} en {Redondear(d)} metros."
                        : $"{p.Descripcion} aquí.");
                }
                if (p.Tipo == "cruce" && !p.AvisoCerca && p.AvisoAlLlegar != null && d <= 6)
                {
                    p.AvisoCerca = true;
                    esp?.Vibrar("cruce");
                    audio.HablarNavegacion(p.AvisoAlLlegar);
                }
            }

            // --- Próxima indicación ---
            AnunciarManiobras(r, avance);
        }

        private void AnunciarManiobras(Ruta r, double avance)
        {
            int sig;
            int estado;
            lock (lk) { sig = siguiente; estado = estadoManiobra; }
            if (sig >= r.Maniobras.Count) return;

            Maniobra m = r.Maniobras[sig];
            double d = r.Acumulado[m.IndiceInicio] - avance;

            if (EsDestino(m))
            {
                if (estado == 0 && d <= 40 && d > DistLlegada)
                {
                    Decir($"En {Redondear(d)} metros llegas.");
                    lock (lk) { estadoManiobra = 1; }
                }
                return;
            }

            // "Seguir derecho" o cambio de nombre de calle: no se anuncia, solo se avanza
            if (FraseGiro(m.Tipo) == null)
            {
                if (d < -8)
                {
                    lock (lk) { siguiente = sig + 1; estadoManiobra = 0; }
                }
                return;
            }

            // Aviso previo: "En 30 metros, derecha por Sotomayor."
            // (no se da si el giro anterior fue hace menos de 20 m: se juntarían los avisos)
            if (estado == 0 && d <= DistAvisoPrevio && d > DistAvisoGiro + 5 && avance - avanceUltimoGiro > 20)
            {
                Decir(AvisoPrevio(m, d));
                estado = 1;
            }

            // En el giro: "Gira a la derecha." + vibración del lado del giro
            if (estado < 2 && d <= DistAvisoGiro)
            {
                string? patron = PatronVibracion(m.Tipo);
                if (patron != null) esp?.Vibrar(patron);
                Decir(FraseGiro(m.Tipo)!);
                estado = 2;
            }

            // Pasó el giro: "Sigue 200 metros." (automático, sin que el usuario pregunte)
            if (d < -8)
            {
                if (estado < 2) Decir(FraseGiro(m.Tipo)!);
                avanceUltimoGiro = avance;

                double hastaProximo = DistanciaHastaProximoGiro(r, sig + 1, avance);
                if (hastaProximo >= 40)
                    Decir($"Sigue {TextoDistancia(hastaProximo)}.");

                sig++;
                estado = 0;
            }

            lock (lk)
            {
                siguiente = sig;
                estadoManiobra = estado;
            }
        }

        /// <summary>"¿Por dónde sigo?": la próxima indicación, calculada desde donde está ahora.</summary>
        public string ProximaIndicacion()
        {
            lock (lk)
            {
                if (ruta == null) return "No hay ninguna ruta activa.";
                if (modoCuadras) return string.IsNullOrWhiteSpace(ultimaIndicacion) ? "Sigue por la cuadra y di llegué en la próxima esquina." : ultimaIndicacion;

                Maniobra? giro = ProximoGiro(ruta, siguiente);
                double d = giro != null ? ruta.Acumulado[giro.IndiceInicio] - recorrido : ruta.LargoM - recorrido;
                d = Math.Max(1, d);

                if (giro == null || EsDestino(giro))
                    return $"Sigue derecho; llegas en {TextoDistancia(d)}.";
                if (d <= DistAvisoGiro)
                    return FraseGiro(giro.Tipo)!;
                if (d <= 60)
                    return AvisoPrevio(giro, d);
                return $"Sigue derecho {TextoDistancia(d)}; luego, {GiroCorto(giro.Tipo)}{PorCalle(giro)}.";
            }
        }

        private static string AvisoPrevio(Maniobra m, double d) =>
            $"En {Redondear(d)} metros, {GiroCorto(m.Tipo)}{PorCalle(m)}.";

        private static string PorCalle(Maniobra m) =>
            string.IsNullOrWhiteSpace(m.Calle) ? "" : $" por {m.Calle}";

        /// <summary>Próxima maniobra que es un giro o el destino (salta los "sigue derecho").</summary>
        private static Maniobra? ProximoGiro(Ruta r, int desde)
        {
            for (int i = Math.Max(0, desde); i < r.Maniobras.Count; i++)
                if (FraseGiro(r.Maniobras[i].Tipo) != null || EsDestino(r.Maniobras[i]))
                    return r.Maniobras[i];
            return null;
        }

        private static double DistanciaHastaProximoGiro(Ruta r, int desde, double avance)
        {
            Maniobra? m = ProximoGiro(r, desde);
            return (m != null ? r.Acumulado[m.IndiceInicio] : r.LargoM) - avance;
        }

        /// <summary>Frase en el punto del giro, según el tipo de maniobra de Valhalla.</summary>
        private static string? FraseGiro(int tipo) => tipo switch
        {
            9 => "Gira levemente a la derecha.",
            10 or 11 or 20 or 23 => "Gira a la derecha.",
            16 => "Gira levemente a la izquierda.",
            14 or 15 or 21 or 24 => "Gira a la izquierda.",
            12 or 13 => "Da la vuelta.",
            26 => "Entra a la rotonda.",
            27 => "Sal de la rotonda.",
            _ => null   // seguir derecho, cambio de nombre de calle, inicio, destino
        };

        /// <summary>Versión corta para el aviso previo: "derecha", "leve a la izquierda"...</summary>
        private static string GiroCorto(int tipo) => tipo switch
        {
            9 => "leve a la derecha",
            10 or 11 or 20 or 23 => "derecha",
            16 => "leve a la izquierda",
            14 or 15 or 21 or 24 => "izquierda",
            12 or 13 => "vuelta en U",
            26 => "rotonda",
            27 => "salida de la rotonda",
            _ => "sigue derecho"
        };

        private void RevisarDireccion(Ruta r, int idx, double avance, double rumbo)
        {
            // Hacia dónde va la ruta en los próximos ~15 m
            int j = idx;
            while (j < r.Forma.Count - 1 && r.Acumulado[j] < avance + 15) j++;
            if (j == idx) return;
            double rumboRuta = Geo.Rumbo(r.Forma[idx].Lat, r.Forma[idx].Lon, r.Forma[j].Lat, r.Forma[j].Lon);
            double dif = Geo.DiferenciaAngulo(rumbo, rumboRuta);

            if (!orientacionOk)
            {
                // Al partir: guía hasta que la persona quede bien orientada
                if (DateTime.UtcNow - ultimaOrientacion < TimeSpan.FromSeconds(6)) return;
                ultimaOrientacion = DateTime.UtcNow;

                if (Math.Abs(dif) <= 40)
                {
                    orientacionOk = true;
                    esp?.Vibrar("recto");
                    audio.HablarNavegacion("Vas bien.");
                }
                else if (Math.Abs(dif) >= 135)
                {
                    esp?.Vibrar("vuelta");
                    audio.HablarNavegacion("Vas al revés. Date vuelta.");
                }
                else
                {
                    esp?.Vibrar(dif > 0 ? "derecha" : "izquierda");
                    audio.HablarNavegacion(dif > 0 ? "Gira un poco a la derecha." : "Gira un poco a la izquierda.");
                }
                return;
            }

            // Durante el camino: avisa si lleva varios segundos yendo al revés
            if (Math.Abs(dif) >= 135)
            {
                lecturasContrarias++;
                if (lecturasContrarias >= 5 && DateTime.UtcNow - ultimoAvisoContrario > TimeSpan.FromSeconds(25))
                {
                    lecturasContrarias = 0;
                    ultimoAvisoContrario = DateTime.UtcNow;
                    esp?.Vibrar("vuelta");
                    audio.HablarNavegacion("Vas al revés. Date vuelta.");
                }
            }
            else
            {
                lecturasContrarias = 0;
            }
        }

        private async Task<bool> RecalcularAsync()
        {
            if (recalculando) return false;
            recalculando = true;
            ultimoRecalculo = DateTime.UtcNow;
            try
            {
                if (!gps.TienePosicion(out double la, out double lo)) return false;

                double dLat, dLon;
                List<(double Lat, double Lon)> evitar;
                lock (lk)
                {
                    if (ruta == null) return false;
                    dLat = destLat;
                    dLon = destLon;
                    evitar = zonasEvitar.ToList();
                }

                Ruta nueva = await rutas.CalcularAsync(la, lo, dLat, dLon, evitar);
                try { await rutas.AgregarPuntosSensiblesAsync(nueva); }
                catch (Exception ex) { Console.WriteLine($"[RUTA] Sin puntos sensibles: {ex.Message}"); }

                lock (lk)
                {
                    if (ruta == null) return false; // la cancelaron mientras tanto
                    ruta = nueva;
                    ReiniciarProgreso();
                    ultimaIndicacion = InstruccionInicial(nueva);
                }
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RUTA] No se pudo recalcular: {ex.Message}");
                return false;
            }
            finally
            {
                recalculando = false;
            }
        }

        private void ReiniciarProgreso()
        {
            progreso = 0;
            recorrido = 0;
            siguiente = 1;           // la maniobra 0 es el inicio (se dice aparte)
            estadoManiobra = 0;
            avanceUltimoGiro = 0;
            orientacionOk = false;
            ultimaOrientacion = DateTime.MinValue;
            lecturasContrarias = 0;
            lecturasFuera = 0;
        }

        // =====================================================================
        //  Vigilancia de peligros con la cámara
        // =====================================================================

        private async Task VigilanciaAsync(CancellationToken ct)
        {
            int segundos = int.TryParse(Environment.GetEnvironmentVariable("PATHFINDER_VIGILANCIA_SEG"), out int s) ? s : 5;
            if (segundos <= 0)
            {
                Console.WriteLine("[VIGILANCIA] Desactivada (PATHFINDER_VIGILANCIA_SEG=0).");
                return;
            }
            Console.WriteLine($"[VIGILANCIA] Revisando la cámara cada {segundos} s mientras navegas.");

            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(segundos * 1000, ct); }
                catch (OperationCanceledException) { break; }

                byte[] foto = camara.ObtenerJpeg();
                if (foto.Length == 0) continue;

                DateTime inicio = DateTime.UtcNow;
                bool espActiva = esp != null && esp.Conectada;
                GeminiVisionService.ResultadoPeligro? res = await gemini.DetectarPeligroAsync(foto, espActiva, ct);
                if (res == null || ct.IsCancellationRequested) continue;

                // Si la respuesta tardó mucho, la escena ya cambió (la persona avanzó varios metros)
                if (DateTime.UtcNow - inicio > TimeSpan.FromSeconds(6)) continue;
                if (!res.Peligro && !res.Bloqueo) continue;

                string alerta = string.IsNullOrWhiteSpace(res.Alerta) ? "hay un obstáculo adelante" : res.Alerta.TrimEnd('.');
                if (EsAlertaRepetida(alerta)) continue;

                // Si la ESP32 acaba de avisar un obstáculo al frente, no se repite por voz lo mismo
                if (espActiva && !res.Bloqueo && esp!.VioRecientemente(TimeSpan.FromSeconds(4)) &&
                    MencionaObstaculoFrontal(alerta))
                {
                    Console.WriteLine($"[VIGILANCIA] (omitido, ya lo avisó la ESP32) {alerta}");
                    continue;
                }

                Console.WriteLine($"[VIGILANCIA] {alerta} (bloqueo: {res.Bloqueo})");
                esp?.Vibrar("alerta");
                audio.HablarUrgente($"Cuidado: {MinusculaInicial(alerta)}.");

                if (res.Bloqueo && gps.TienePosicion(out double la, out double lo))
                {
                    ultimoBloqueo = (la, lo, DateTime.UtcNow);
                    audio.HablarUrgente("Si está cerrado, di: otra ruta.");
                }
            }
        }

        private bool EsAlertaRepetida(string alerta)
        {
            var palabras = new HashSet<string>(
                alerta.ToLowerInvariant().Split(' ', ',', '.', ';').Where(p => p.Length > 2));

            alertasRecientes.RemoveAll(a => DateTime.UtcNow - a.Cuando > TimeSpan.FromSeconds(20));

            foreach (var (previas, _) in alertasRecientes)
            {
                int comunes = palabras.Count(previas.Contains);
                int total = palabras.Count + previas.Count - comunes;
                if (total > 0 && comunes / (double)total >= 0.4) return true; // es casi la misma alerta
            }

            alertasRecientes.Add((palabras, DateTime.UtcNow));
            return false;
        }

        // =====================================================================
        //  Utilidades
        // =====================================================================

        private void Decir(string texto)
        {
            lock (lk) { ultimaIndicacion = texto; }
            audio.HablarNavegacion(texto);
        }

        private static string InstruccionInicial(Ruta r)
        {
            string? calle = r.Maniobras.Count > 0 ? r.Maniobras[0].Calle : null;
            return calle != null
                ? $"Camina por {calle}; te confirmo si vas bien."
                : "Empieza a caminar; te confirmo si vas bien.";
        }

        /// <summary>Punto de la ruta más cercano: índice del segmento, distancia lateral y metros avanzados.</summary>
        private (int Indice, double Lateral, double Avance) Proyectar(Ruta r, double la, double lo)
        {
            int desde, hasta;
            lock (lk)
            {
                // Se busca cerca del último progreso, para no "saltar" a otra parte de la ruta
                desde = Math.Max(0, progreso - 10);
                hasta = Math.Min(r.Forma.Count - 1, progreso + 80);
            }

            int mejor = desde;
            double mejorDist = double.MaxValue, mejorAvance = 0;

            for (int i = desde; i < hasta; i++)
            {
                double d = Geo.DistanciaASegmento(la, lo,
                    r.Forma[i].Lat, r.Forma[i].Lon, r.Forma[i + 1].Lat, r.Forma[i + 1].Lon, out double t);
                if (d < mejorDist)
                {
                    mejorDist = d;
                    mejor = i;
                    mejorAvance = r.Acumulado[i] + t * (r.Acumulado[i + 1] - r.Acumulado[i]);
                }
            }

            if (hasta <= desde) // ruta de un solo punto
                return (0, Geo.Distancia(la, lo, r.Forma[0].Lat, r.Forma[0].Lon), 0);

            return (mejor, mejorDist, mejorAvance);
        }

        private static bool EsDestino(Maniobra m) => m.Tipo is 4 or 5 or 6;

        /// <summary>Tipo de maniobra de Valhalla -> patrón de vibración de la ESP32.</summary>
        private static string? PatronVibracion(int tipo) => tipo switch
        {
            9 or 10 or 11 or 20 or 23 => "derecha",     // leve, normal, cerrada, salida, mantenerse a la derecha
            14 or 15 or 16 or 21 or 24 => "izquierda",
            12 or 13 => "vuelta",                         // dar la vuelta en U
            4 or 5 or 6 => "llegada",
            _ => null
        };

        private static bool MencionaObstaculoFrontal(string alerta)
        {
            string a = alerta.ToLowerInvariant();
            string[] cubiertos = { "persona", "personas", "hombre", "mujer", "niño", "perro", "gato", "animal",
                                   "bicicleta", "ciclista", "poste", "pared", "muro" };
            bool esDelSuelo = a.Contains("hoyo") || a.Contains("zanja") || a.Contains("escal") || a.Contains("desnivel");
            return !esDelSuelo && cubiertos.Any(c => a.Contains(c));
        }

        private static int Redondear(double metros) =>
            metros < 10 ? (int)Math.Max(1, Math.Round(metros)) : (int)(Math.Round(metros / 5) * 5);

        public static string TextoDistancia(double metros)
        {
            if (metros < 1000) return $"{Redondear(metros)} metros";
            string km = (metros / 1000).ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',');
            return km.EndsWith(",0") ? $"{km[..^2]} kilómetros" : $"{km} kilómetros";
        }

        private static string Minutos(double segundos)
        {
            int min = (int)Math.Max(1, Math.Round(segundos / 60));
            return min == 1 ? "1 minuto" : $"{min} minutos";
        }

        private static string MinusculaInicial(string s) =>
            string.IsNullOrEmpty(s) ? s : char.ToLowerInvariant(s[0]) + s[1..];

        public void Dispose() => Detener();
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PathFinderApp
{
    /// <summary>
    /// MODO SIN GPS: guía por cuadras ("navegación por estima").
    ///
    /// Cuando no hay GPS, la persona dice en qué esquina está y la ruta se guía por tramos:
    ///   "Camina 3 cuadras por 18 de Septiembre, hasta Baquedano, y dobla a la derecha."
    /// Cómo se sabe cuánto avanzó, sin GPS:
    ///   - El MPU-6050 de la ESP32 cuenta pasos: pasos × largo del paso ≈ metros caminados.
    ///     Al acercarse a la esquina: "Ya deberías estar llegando... di: llegué".
    ///   - La persona confirma cada esquina diciendo "llegué": ahí se corrige el error acumulado.
    ///   - El giroscopio confirma si dobló hacia el lado correcto.
    /// Si vuelve el GPS (3 lecturas buenas cerca de la ruta), se pasa solo al guiado automático.
    /// </summary>
    public sealed partial class Navegador
    {
        /// <summary>Largo de un paso en metros (se puede ajustar por persona con PATHFINDER_PASO_M).</summary>
        private static readonly double LargoPaso =
            double.TryParse(Environment.GetEnvironmentVariable("PATHFINDER_PASO_M"), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out double p) && p is > 0.3 and < 1.2 ? p : 0.65;

        private bool modoCuadras;
        private DateTime sinGpsDesde = DateTime.MinValue;
        private int tramo;                 // maniobra donde empieza el tramo actual
        private double baseAvance;         // metros de ruta en la última esquina confirmada
        private long basePasos;            // pasos contados en ese momento
        private bool avisoLlegando, avisoPasado;
        private int giroEsperado;          // +1 derecha, -1 izquierda, 0 nada que revisar
        private double rumboAlGirar;
        private long pasosAlGirar;
        private DateTime giroDesde;
        private bool giroRevisado = true;
        private int lecturasGpsBuenas;

        /// <summary>True si la navegación va en modo sin GPS (por cuadras).</summary>
        public bool ModoCuadras { get { lock (lk) return modoCuadras; } }

        // =====================================================================
        //  Inicio sin GPS
        // =====================================================================

        public async Task<string> IniciarSinGpsAsync(string nombre, double lat, double lon,
                                                     string origen, double latOrigen, double lonOrigen)
        {
            Detener();
            zonasEvitar.Clear();

            Ruta nueva;
            try
            {
                nueva = await rutas.CalcularAsync(latOrigen, lonOrigen, lat, lon, zonasEvitar);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RUTA] Error: {ex.Message}");
                return "No pude calcular la ruta desde esa esquina. Prueba con otra esquina cercana.";
            }

            try { await rutas.AgregarPuntosSensiblesAsync(nueva); }
            catch (Exception ex) { Console.WriteLine($"[RUTA] Sin puntos sensibles: {ex.Message}"); }

            string primerTramo = TextoTramo(nueva, 0, nueva.Acumulado[nueva.Maniobras[0].IndiceInicio], inicio: true);
            var nuevoCts = new CancellationTokenSource();
            lock (lk)
            {
                ruta = nueva;
                destinoNombre = nombre;
                destLat = lat;
                destLon = lon;
                ReiniciarProgreso();
                EmpezarTramo(0, 0);
                giroEsperado = 0;
                giroRevisado = true;
                lecturasGpsBuenas = 0;
                modoCuadras = true;
                ultimaIndicacion = primerTramo;
                cts = nuevoCts;
            }

            CancellationToken token = nuevoCts.Token;
            _ = Task.Run(() => CicloAsync(token));
            _ = Task.Run(() => VigilanciaAsync(token));

            Console.WriteLine($"[NAV] Sin GPS desde {origen}: {nueva.LargoM:0} m, {nueva.Esquinas.Count} esquinas, " +
                              $"paso de {LargoPaso:0.00} m, contador de pasos: {(esp?.CuentaPasos == true ? "sí" : "no")}.");

            string texto = $"Sin GPS, te guío por cuadras. Ruta de {TextoDistancia(nueva.LargoM)}, unos {Minutos(nueva.TiempoS)}. ";
            if (!recordoBaston)
            {
                texto += "Usa tu bastón. ";
                recordoBaston = true;
            }
            texto += primerTramo;
            texto += esp?.CuentaPasos == true
                ? " Cuando llegues a cada esquina, di: llegué."
                : " No tengo el contador de pasos: avísame en cada esquina diciendo llegué.";
            return texto;
        }

        /// <summary>Se perdió el GPS a mitad de ruta: se sigue por cuadras desde el último punto conocido.</summary>
        private bool PasarACuadras(Ruta r)
        {
            string texto;
            lock (lk)
            {
                if (ruta != r || modoCuadras || r.Maniobras.Count < 2) return false;

                // Tramo actual = la última indicación que ya quedó atrás
                int k = 0;
                for (int i = 0; i < r.Maniobras.Count; i++)
                    if (r.Acumulado[r.Maniobras[i].IndiceInicio] <= recorrido + 1) k = i;
                if (EsDestino(r.Maniobras[k])) return false;

                EmpezarTramo(k, recorrido);
                giroEsperado = 0;
                giroRevisado = true;
                lecturasGpsBuenas = 0;
                modoCuadras = true;
                ultimaIndicacion = TextoTramo(r, k, recorrido, inicio: false);
                texto = "Perdí el GPS. Sigo guiándote por cuadras. " + ultimaIndicacion +
                        " Cuando llegues a la esquina, di: llegué.";
            }
            Console.WriteLine("[NAV] GPS perdido más de 20 s: paso a modo por cuadras.");
            audio.HablarNavegacion(texto);
            return true;
        }

        /// <summary>Se llama con el lock tomado: deja el tramo k empezando en "desdeM" metros.</summary>
        private void EmpezarTramo(int k, double desdeM)
        {
            tramo = k;
            baseAvance = desdeM;
            basePasos = esp?.Pasos ?? 0;
            recorrido = desdeM;
            avisoLlegando = false;
            avisoPasado = false;
        }

        // =====================================================================
        //  "Llegué": la persona confirma que está en la esquina
        // =====================================================================

        public string ConfirmarLlegada()
        {
            lock (lk)
            {
                if (ruta == null) return "No hay ninguna ruta activa.";
                if (!modoCuadras)
                    return "Te estoy siguiendo con el GPS. " + ultimaIndicacion;

                Ruta r = ruta;
                int k = tramo + 1;

                // Llegó al destino
                if (k >= r.Maniobras.Count || EsDestino(r.Maniobras[k]))
                {
                    Maniobra? final = r.Maniobras.LastOrDefault(EsDestino);
                    string lado = final?.Tipo == 5 ? "; queda a tu derecha" : final?.Tipo == 6 ? "; queda a tu izquierda" : "";
                    esp?.Vibrar("llegada");
                    Detener();
                    return $"Llegaste a {destinoNombre}{lado}.";
                }

                // Esquina del giro: se corrige la posición estimada y se indica el giro
                Maniobra m = r.Maniobras[k];
                EmpezarTramo(k, r.Acumulado[m.IndiceInicio]);
                siguiente = k + 1;

                string? patron = PatronVibracion(m.Tipo);
                if (patron != null) esp?.Vibrar(patron);

                giroEsperado = m.Tipo is 9 or 10 or 11 or 20 or 23 ? 1 : m.Tipo is 14 or 15 or 16 or 21 or 24 ? -1 : 0;
                rumboAlGirar = esp?.Rumbo ?? 0;
                pasosAlGirar = esp?.Pasos ?? 0;
                giroDesde = DateTime.UtcNow;
                giroRevisado = giroEsperado == 0 || esp?.CuentaPasos != true;

                string giro = FraseGiro(m.Tipo) ?? "Sigue derecho.";
                string luego = TextoTramo(r, k, baseAvance, inicio: false);
                ultimaIndicacion = $"{giro} Luego, {MinusculaInicial(luego)}";
                return ultimaIndicacion;
            }
        }

        // =====================================================================
        //  Cada segundo en modo sin GPS
        // =====================================================================

        private void PasoCuadras(Ruta r)
        {
            // 1) ¿Volvió el GPS? 3 lecturas seguidas cerca de la ruta -> guiado automático
            if (gps.ObtenerLectura(out double la, out double lo, out _, out _))
            {
                var (idx, lateral, avance) = Proyectar(r, la, lo);
                lecturasGpsBuenas = lateral <= 60 ? lecturasGpsBuenas + 1 : 0;
                if (lecturasGpsBuenas >= 3)
                {
                    lock (lk)
                    {
                        if (ruta != r) return;
                        modoCuadras = false;
                        progreso = idx;
                        recorrido = avance;
                        siguiente = 1;
                        while (siguiente < r.Maniobras.Count &&
                               r.Acumulado[r.Maniobras[siguiente].IndiceInicio] <= avance + 5) siguiente++;
                        estadoManiobra = 0;
                    }
                    sinGps = false;
                    Console.WriteLine("[NAV] GPS de vuelta: guiado automático.");
                    audio.HablarNavegacion("Recuperé el GPS. Desde aquí te guío automáticamente.");
                    return;
                }
            }
            else lecturasGpsBuenas = 0;

            if (esp?.CuentaPasos != true) return;   // sin contador de pasos: solo "llegué"

            // 2) Después de un giro: ¿dobló hacia el lado correcto? (giroscopio)
            if (!giroRevisado)
            {
                double delta = esp.Rumbo - rumboAlGirar;
                string ladoEsperado = giroEsperado > 0 ? "derecha" : "izquierda";
                if (Math.Abs(delta) >= 50)
                {
                    giroRevisado = true;
                    audio.HablarNavegacion(Math.Sign(delta) == giroEsperado
                        ? "Bien."
                        : $"Ojo: giraste a la {(delta > 0 ? "derecha" : "izquierda")}. Era a la {ladoEsperado}.");
                }
                else if (DateTime.UtcNow - giroDesde > TimeSpan.FromSeconds(12) && esp.Pasos - pasosAlGirar > 10)
                {
                    giroRevisado = true;
                    audio.HablarNavegacion($"No noté el giro. Recuerda: dobla a la {ladoEsperado}.");
                }
            }

            // 3) Avance estimado con los pasos
            string? aviso = null;
            bool abrirEscucha = false;
            lock (lk)
            {
                if (ruta != r || !modoCuadras || tramo + 1 >= r.Maniobras.Count) return;
                Maniobra fin = r.Maniobras[tramo + 1];
                double finM = r.Acumulado[fin.IndiceInicio];
                double estimado = baseAvance + Math.Max(0, esp.Pasos - basePasos) * LargoPaso;
                recorrido = Math.Min(estimado, r.LargoM);

                double faltan = finM - estimado;
                if (!avisoLlegando && faltan <= 15)
                {
                    avisoLlegando = true;
                    string donde = EsDestino(fin) ? "al destino"
                        : (fin.Calle ?? NombreEsquina(r, finM)) is { } c ? $"a la esquina de {c}"
                        : "a la esquina donde doblas";
                    aviso = $"Ya deberías estar llegando {donde}. Cuando llegues, di: llegué.";
                    abrirEscucha = true;
                }
                else if (!avisoPasado && -faltan > Math.Max(40, 0.3 * (finM - baseAvance)))
                {
                    avisoPasado = true;
                    aviso = "Puede que te hayas pasado de la esquina. Si es así, devuélvete y di llegué al llegar.";
                    abrirEscucha = true;
                }
            }

            if (aviso != null)
            {
                audio.HablarNavegacion(aviso);
                if (abrirEscucha) audio.AbrirVentanaSeguimiento();
            }
        }

        private string CuantoFaltaCuadras(Ruta r)
        {
            // (se llama con el lock tomado)
            if (tramo + 1 >= r.Maniobras.Count) return "Ya deberías estar llegando. Di llegué cuando estés.";
            Maniobra fin = r.Maniobras[tramo + 1];
            double finM = r.Acumulado[fin.IndiceInicio];
            int cuadras = r.CuadrasEntre(recorrido, finM, terminaEnGiro: !EsDestino(fin));
            double total = Math.Max(0, r.LargoM - recorrido);

            string hasta = EsDestino(fin) ? "el destino"
                : (fin.Calle ?? NombreEsquina(r, finM)) is { } c ? c
                : "la esquina donde doblas";
            string tramoTxt = cuadras >= 1 ? $"unas {cuadras} {(cuadras == 1 ? "cuadra" : "cuadras")}" : "menos de una cuadra";
            return $"Te quedan {tramoTxt} hasta {hasta}. En total, unos {TextoDistancia(total)}.";
        }

        // =====================================================================
        //  Frases por cuadras
        // =====================================================================

        /// <summary>
        /// "Camina 3 cuadras por 18 de Septiembre, hasta Baquedano, y dobla a la derecha."
        /// Al empezar (inicio) agrega hacia qué calle caminar, porque sin GPS no se sabe hacia dónde mira la persona.
        /// </summary>
        private static string TextoTramo(Ruta r, int k, double desdeM, bool inicio)
        {
            Maniobra m = r.Maniobras[k];
            Maniobra? sig = k + 1 < r.Maniobras.Count ? r.Maniobras[k + 1] : null;
            double finM = sig != null ? r.Acumulado[sig.IndiceInicio] : r.LargoM;

            int cuadras = r.CuadrasEntre(desdeM, finM, terminaEnGiro: sig != null && !EsDestino(sig));
            string cuanto = cuadras >= 1
                ? $"{cuadras} {(cuadras == 1 ? "cuadra" : "cuadras")}"
                : TextoDistancia(Math.Max(5, finM - desdeM));
            string por = m.Calle != null ? $" por {m.Calle}" : "";

            string hacia = "";
            if (inicio)
            {
                for (int i = 0; i < r.Esquinas.Count; i++)
                {
                    if (r.Esquinas[i] <= desdeM + 5) continue;
                    string? c = r.EsquinasCalle[i];
                    if (c != null && c != m.Calle) hacia = $", en dirección a {c}";
                    break;
                }
            }

            if (sig == null || EsDestino(sig))
            {
                string lado = sig?.Tipo == 5 ? "; el destino queda a tu derecha"
                            : sig?.Tipo == 6 ? "; el destino queda a tu izquierda"
                            : " y llegas";
                return $"Camina {cuanto}{por}{hacia}{lado}.";
            }

            string? cruce = sig.Calle ?? NombreEsquina(r, finM);   // la calle por la que se dobla
            string hasta = cruce != null && cruce != m.Calle ? $", hasta {cruce}," : "";
            string accion = GiroCorto(sig.Tipo) switch
            {
                "derecha" => "dobla a la derecha",
                "izquierda" => "dobla a la izquierda",
                "leve a la derecha" => "sigue levemente a la derecha",
                "leve a la izquierda" => "sigue levemente a la izquierda",
                "vuelta en U" => "da la vuelta",
                var otro => otro
            };
            return $"Camina {cuanto}{por}{hacia}{hasta} y {accion}.";
        }

        /// <summary>Nombre de la calle que cruza en la esquina más cercana a "m" metros de la ruta (±15 m).</summary>
        private static string? NombreEsquina(Ruta r, double m)
        {
            for (int i = 0; i < r.Esquinas.Count; i++)
                if (Math.Abs(r.Esquinas[i] - m) <= 15 && r.EsquinasCalle[i] != null)
                    return r.EsquinasCalle[i];
            return null;
        }

        /// <summary>Todas las frases del recorrido sin GPS (para probar con ./ejecutar.sh --ruta).</summary>
        public static List<string> TramosSinGps(Ruta r)
        {
            var frases = new List<string>();
            if (r.Maniobras.Count == 0) return frases;
            frases.Add(TextoTramo(r, 0, r.Acumulado[r.Maniobras[0].IndiceInicio], inicio: true));
            for (int k = 1; k < r.Maniobras.Count; k++)
            {
                Maniobra m = r.Maniobras[k];
                if (EsDestino(m)) break;
                string giro = FraseGiro(m.Tipo) ?? "Sigue derecho.";
                frases.Add($"[llegué] {giro} Luego, {MinusculaInicial(TextoTramo(r, k, r.Acumulado[m.IndiceInicio], false))}");
            }
            return frases;
        }
    }
}

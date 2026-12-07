using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace PathFinderApp
{
    /// <summary>
    /// Cálculo de rutas a pie con A* sobre el grafo del mapa local (sin internet).
    ///
    /// Idea en simple:
    ///  - Cada tramo de calle tiene un "costo" = largo × factor (+ castigo fijo).
    ///    Veredas y senderos cuestan menos; pasajes, accesos de autos, escaleras,
    ///    huellas de tierra y avenidas sin vereda cuestan más.
    ///  - A* explora primero los caminos que parecen ir hacia el destino
    ///    (costo recorrido + distancia en línea recta que falta), así no revisa toda la ciudad.
    ///  - Con la ruta lista se generan los giros (mismos códigos que usaba Valhalla,
    ///    para que el Navegador funcione igual) y los puntos sensibles.
    /// </summary>
    public sealed partial class MapaLocal
    {
        private const double MaxDistanciaARed = 250;   // m: más lejos que esto no "engancho" a una calle
        private const double FactorMinimo = 0.8;       // el menor factor posible (heurística admisible)

        public Ruta CalcularRuta(double lat0, double lon0, double lat1, double lon1,
                                 IReadOnlyList<(double Lat, double Lon)> evitar)
        {
            var reloj = Stopwatch.StartNew();

            // "Otra ruta": los tramos a menos de 15 m de un bloqueo quedan prohibidos
            var bloqueados = new HashSet<int>();
            foreach (var z in evitar)
                foreach (int s in TramosCerca(z.Lat, z.Lon, 15))
                    bloqueados.Add(s);

            var ini = TramoMasCercano(lat0, lon0, MaxDistanciaARed, s => !bloqueados.Contains(s));
            if (ini.Seg < 0) ini = TramoMasCercano(lat0, lon0, MaxDistanciaARed);
            if (ini.Seg < 0) throw new InvalidOperationException("estás muy lejos de una calle del mapa");

            var fin = TramoMasCercano(lat1, lon1, MaxDistanciaARed, s => !bloqueados.Contains(s));
            if (fin.Seg < 0) fin = TramoMasCercano(lat1, lon1, MaxDistanciaARed);
            if (fin.Seg < 0) throw new InvalidOperationException("el destino está lejos de una calle del mapa");

            bloqueados.Remove(ini.Seg);
            bloqueados.Remove(fin.Seg);

            var pIni = Interpolar(ini.Seg, ini.T);
            var pFin = Interpolar(fin.Seg, fin.T);

            // ---------------- A* ----------------
            int n = NLat.Length, meta = n;                 // "meta" es un nodo virtual: el punto de destino
            var g = new double[n + 1];
            var previo = new int[n + 1];
            var tramoPrevio = new int[n + 1];
            var cerrado = new bool[n + 1];
            Array.Fill(g, double.PositiveInfinity);
            Array.Fill(previo, -1);
            var cola = new PriorityQueue<int, double>();

            double cosLat = Math.Cos(pFin.Lat * Math.PI / 180) * 111320;
            double H(int v) // distancia en línea recta que falta (rápida, plana)
            {
                double dx = (NLon[v] - pFin.Lon) * cosLat, dy = (NLat[v] - pFin.Lat) * 110540;
                return Math.Sqrt(dx * dx + dy * dy) * FactorMinimo;
            }
            double Costo(int s) => SegLargo[s] * Vias[SegVia[s]].Factor + Vias[SegVia[s]].ExtraPorTramo;

            void Relajar(int v, double costo, int desde, int tramo)
            {
                if (costo >= g[v]) return;
                g[v] = costo;
                previo[v] = desde;
                tramoPrevio[v] = tramo;
                cola.Enqueue(v, costo + (v == meta ? 0 : H(v)));
            }

            // Partida: desde el punto proyectado hacia los dos extremos de su tramo
            float fIni = Vias[SegVia[ini.Seg]].Factor;
            Relajar(SegA[ini.Seg], SegLargo[ini.Seg] * ini.T * fIni, -2, ini.Seg);
            Relajar(SegB[ini.Seg], SegLargo[ini.Seg] * (1 - ini.T) * fIni, -2, ini.Seg);

            // Llegada: desde los extremos del tramo del destino hasta el punto proyectado
            float fFin = Vias[SegVia[fin.Seg]].Factor;
            int fa = SegA[fin.Seg], fb = SegB[fin.Seg];
            double extraA = SegLargo[fin.Seg] * fin.T * fFin;
            double extraB = SegLargo[fin.Seg] * (1 - fin.T) * fFin;

            // Partida y llegada en el mismo tramo: se puede ir directo
            double directo = ini.Seg == fin.Seg ? Math.Abs(ini.T - fin.T) * SegLargo[ini.Seg] * fIni : double.PositiveInfinity;

            int explorados = 0;
            while (cola.TryDequeue(out int u, out double prioridad))
            {
                if (cerrado[u]) continue;
                cerrado[u] = true;
                explorados++;
                if (u == meta || prioridad >= directo) break;

                if (u == fa) Relajar(meta, g[u] + extraA, u, fin.Seg);
                if (u == fb) Relajar(meta, g[u] + extraB, u, fin.Seg);

                for (int k = Primer[u]; k < Primer[u + 1]; k++)
                {
                    int s = ArcSeg[k];
                    int v = ArcDest[k];
                    if (cerrado[v] || bloqueados.Contains(s)) continue;
                    Relajar(v, g[u] + Costo(s) + PenalNodo[v], u, s);
                }
            }

            // ---------------- Reconstruir el camino ----------------
            var forma = new List<(double Lat, double Lon)>();
            var nodoDe = new List<int>();     // nodo del grafo de cada punto (-1 = punto de partida/llegada)
            var viaHasta = new List<int>();   // vía del tramo que llega a ese punto

            void Agregar((double Lat, double Lon) p, int nodo, int via)
            {
                if (forma.Count > 0 && Geo.Distancia(forma[^1].Lat, forma[^1].Lon, p.Lat, p.Lon) < 0.5)
                {
                    if (nodo >= 0) nodoDe[^1] = nodo;
                    return;
                }
                forma.Add(p);
                nodoDe.Add(nodo);
                viaHasta.Add(via);
            }

            Agregar(pIni, -1, -1);
            if (directo <= g[meta])
            {
                Agregar(pFin, -1, SegVia[ini.Seg]);
            }
            else
            {
                if (double.IsPositiveInfinity(g[meta]))
                    throw new InvalidOperationException("no encontré un camino caminable hasta el destino");

                var pasos = new List<(int Nodo, int Tramo)>();
                for (int x = previo[meta]; x >= 0; x = previo[x])
                    pasos.Add((x, tramoPrevio[x]));
                pasos.Reverse();

                foreach (var (nodo, tramo) in pasos)
                    Agregar((NLat[nodo], NLon[nodo]), nodo, SegVia[tramo]);
                Agregar(pFin, -1, SegVia[fin.Seg]);
            }
            if (forma.Count == 1) // origen y destino en el mismo punto
            {
                forma.Add(pFin);
                nodoDe.Add(-1);
                viaHasta.Add(SegVia[fin.Seg]);
            }

            // viaTramo[i] = vía del tramo entre forma[i] y forma[i+1]
            List<int> viaTramo = viaHasta.Skip(1).ToList();

            var ruta = new Ruta { Forma = forma, Local = true };
            ruta.Acumulado.Add(0);
            for (int i = 1; i < forma.Count; i++)
                ruta.Acumulado.Add(ruta.Acumulado[i - 1] +
                    Geo.Distancia(forma[i - 1].Lat, forma[i - 1].Lon, forma[i].Lat, forma[i].Lon));
            ruta.LargoM = ruta.Acumulado[^1];

            int escaleras = viaTramo.Where((v, i) => Vias[v].Escalera && (i == 0 || viaTramo[i - 1] != v)).Count();
            ruta.TiempoS = ruta.LargoM / 1.0 + escaleras * 20;   // 3,6 km/h, igual que antes

            GenerarManiobras(ruta, viaTramo, nodoDe, lat1, lon1);
            MarcarEsquinas(ruta, viaTramo, nodoDe);
            AgregarSensiblesLocales(ruta, viaTramo, nodoDe);

            Console.WriteLine($"[RUTA] Local: {ruta.LargoM:0} m, {ruta.Maniobras.Count} indicaciones, " +
                              $"{explorados} nodos revisados en {reloj.ElapsedMilliseconds} ms.");
            return ruta;
        }

        /// <summary>
        /// Esquina = un nodo de la ruta donde llega otra calle (no una vereda) distinta de la que usamos.
        /// Con eso se puede guiar "camina 3 cuadras" cuando no hay GPS.
        /// </summary>
        private void MarcarEsquinas(Ruta ruta, List<int> viaTramo, List<int> nodoDe)
        {
            for (int i = 1; i < ruta.Forma.Count - 1; i++)
            {
                int nodo = nodoDe[i];
                if (nodo < 0 || Grado(nodo) < 3) continue;
                int viaAntes = viaTramo[i - 1], viaDespues = viaTramo[i];
                bool llegaCalle = false;
                string? nombreCruce = null;
                string? nombreRuta = Vias[viaDespues].Nombre ?? Vias[viaAntes].Nombre;
                for (int k = Primer[nodo]; k < Primer[nodo + 1]; k++)
                {
                    int via = SegVia[ArcSeg[k]];
                    if (via == viaAntes || via == viaDespues || Vias[via].Peatonal ||
                        Vias[via].Highway is "service" or "track") continue;
                    llegaCalle = true;
                    if (nombreCruce == null && Vias[via].Nombre != null && Vias[via].Nombre != nombreRuta)
                        nombreCruce = Vias[via].Nombre;
                }
                if (!llegaCalle) continue;
                double ac = ruta.Acumulado[i];
                if (ruta.Esquinas.Count > 0 && ac - ruta.Esquinas[^1] < 15)  // misma esquina (calle doble)
                {
                    ruta.EsquinasCalle[^1] ??= nombreCruce;
                    continue;
                }
                ruta.Esquinas.Add(ac);
                ruta.EsquinasCalle.Add(nombreCruce);
            }

            // Cuadras de cada tramo (la esquina del giro cuenta como la última cuadra)
            for (int k = 0; k + 1 < ruta.Maniobras.Count; k++)
            {
                Maniobra sig = ruta.Maniobras[k + 1];
                ruta.Maniobras[k].Cuadras = ruta.CuadrasEntre(ruta.Acumulado[ruta.Maniobras[k].IndiceInicio],
                                                              ruta.Acumulado[sig.IndiceInicio],
                                                              terminaEnGiro: sig.Tipo is not (4 or 5 or 6));
            }
        }

        private (double Lat, double Lon) Interpolar(int s, double t)
        {
            int a = SegA[s], b = SegB[s];
            return (NLat[a] + (NLat[b] - NLat[a]) * t, NLon[a] + (NLon[b] - NLon[a]) * t);
        }

        // =====================================================================
        //  Indicaciones (giros)
        // =====================================================================

        private void GenerarManiobras(Ruta r, List<int> viaTramo, List<int> nodoDe, double destLat, double destLon)
        {
            var f = r.Forma;
            var candidatos = new List<(int I, double Giro)>();

            for (int i = 1; i < f.Count - 1; i++)
            {
                int nodo = nodoDe[i];
                if (nodo < 0) continue;
                double ac = r.Acumulado[i];
                if (ac < 4 || r.LargoM - ac < 4) continue;

                double giro = GiroEn(r, i);
                double abs = Math.Abs(giro);
                bool cruceDeCalles = Grado(nodo) >= 3;
                bool cambiaVia = viaTramo[i - 1] != viaTramo[i];

                // Dentro de una rotonda se sigue la curva: solo se anuncia la salida
                if (EsRotonda(viaTramo[i])) continue;

                // En una esquina: desde 30°. Sin esquina (curva): solo si es fuerte.
                if ((cruceDeCalles && abs >= 30) || (abs >= 70 && (cambiaVia || Vias[viaTramo[i]].Peatonal)))
                    candidatos.Add((i, giro));
            }

            // Limpieza: una esquina dibujada con 2 nodos cuenta 1 vez; un "zigzag" corto se ignora
            var giros = new List<(int I, double Giro)>();
            for (int k = 0; k < candidatos.Count; k++)
            {
                var (i, gk) = candidatos[k];
                if (k + 1 < candidatos.Count)
                {
                    var (j, gj) = candidatos[k + 1];
                    double sep = r.Acumulado[j] - r.Acumulado[i];
                    if (sep < 12 && Math.Sign(gk) != Math.Sign(gj) && Math.Abs(gk + gj) < 30)
                    {
                        k++;              // derecha + izquierda seguidas = sigue derecho
                        continue;
                    }
                    if (sep < 8 && Math.Sign(gk) == Math.Sign(gj))
                    {
                        giros.Add(Math.Abs(gj) > Math.Abs(gk) ? (j, gj) : (i, gk));
                        k++;
                        continue;
                    }
                }
                giros.Add((i, gk));
            }

            // Inicio
            var inicio = new Maniobra
            {
                Tipo = 1,
                IndiceInicio = 0,
                Calle = NombreVia(viaTramo[0]),
                RumboDespues = Geo.Rumbo(f[0].Lat, f[0].Lon, PuntoA(r, 10).Lat, PuntoA(r, 10).Lon)
            };
            inicio.Instruccion = inicio.Calle != null ? $"Camina por {inicio.Calle}." : "Empieza a caminar.";
            r.Maniobras.Add(inicio);

            foreach (var (i, giro) in giros)
            {
                var adelante = PuntoA(r, r.Acumulado[i] + 10);
                var m = new Maniobra
                {
                    Tipo = TipoGiro(giro),
                    IndiceInicio = i,
                    Calle = NombreVia(viaTramo[i]),
                    RumboDespues = Geo.Rumbo(f[i].Lat, f[i].Lon, adelante.Lat, adelante.Lon)
                };
                string accion = m.Tipo switch
                {
                    9 => "Gira levemente a la derecha",
                    16 => "Gira levemente a la izquierda",
                    10 or 11 => "Gira a la derecha",
                    14 or 15 => "Gira a la izquierda",
                    _ => "Da la vuelta"
                };
                m.Instruccion = m.Calle != null ? $"{accion} por {m.Calle}." : $"{accion}.";
                r.Maniobras.Add(m);
            }

            // Llegada: ¿el destino queda a la derecha o a la izquierda de la calle?
            var ult = f[^1];
            var antes = PuntoA(r, r.LargoM - 10);
            double rumboFinal = Geo.Rumbo(antes.Lat, antes.Lon, ult.Lat, ult.Lon);
            double haciaDestino = Geo.Rumbo(ult.Lat, ult.Lon, destLat, destLon);
            double lateral = Geo.Distancia(ult.Lat, ult.Lon, destLat, destLon);
            double lado = Geo.DiferenciaAngulo(rumboFinal, haciaDestino);
            int tipoFin = lateral < 5 || r.LargoM < 5 ? 4 : lado > 0 ? 5 : 6;

            r.Maniobras.Add(new Maniobra
            {
                Tipo = tipoFin,
                IndiceInicio = f.Count - 1,
                Instruccion = tipoFin == 5 ? "Llegaste; queda a tu derecha." :
                              tipoFin == 6 ? "Llegaste; queda a tu izquierda." : "Llegaste."
            });

            for (int k = 0; k < r.Maniobras.Count; k++)
            {
                Maniobra m = r.Maniobras[k];
                m.LargoM = k + 1 < r.Maniobras.Count
                    ? r.Acumulado[r.Maniobras[k + 1].IndiceInicio] - r.Acumulado[m.IndiceInicio]
                    : 0;
            }
        }

        /// <summary>Cuánto gira la ruta en el punto i: compara 10 m antes con 10 m después (+ derecha, − izquierda).</summary>
        private static double GiroEn(Ruta r, int i)
        {
            var p = r.Forma[i];
            var atras = PuntoA(r, r.Acumulado[i] - 10);
            var adelante = PuntoA(r, r.Acumulado[i] + 10);
            double entra = Geo.Rumbo(atras.Lat, atras.Lon, p.Lat, p.Lon);
            double sale = Geo.Rumbo(p.Lat, p.Lon, adelante.Lat, adelante.Lon);
            return Geo.DiferenciaAngulo(entra, sale);
        }

        /// <summary>Mismos códigos de maniobra de Valhalla (así el Navegador no cambia).</summary>
        private static int TipoGiro(double giro)
        {
            double a = Math.Abs(giro);
            bool derecha = giro > 0;
            if (a < 45) return derecha ? 9 : 16;     // leve
            if (a < 135) return derecha ? 10 : 15;   // normal
            if (a < 165) return derecha ? 11 : 14;   // cerrado
            return derecha ? 12 : 13;                // vuelta en U
        }

        /// <summary>Punto a "d" metros desde el inicio de la ruta (interpolado).</summary>
        private static (double Lat, double Lon) PuntoA(Ruta r, double d)
        {
            d = Math.Clamp(d, 0, r.LargoM);
            int idx = r.Acumulado.BinarySearch(d);
            if (idx >= 0) return r.Forma[idx];
            idx = ~idx;                                // primer punto con acumulado > d
            if (idx <= 0) return r.Forma[0];
            if (idx >= r.Forma.Count) return r.Forma[^1];
            double a0 = r.Acumulado[idx - 1], a1 = r.Acumulado[idx];
            double t = a1 - a0 < 1e-6 ? 0 : (d - a0) / (a1 - a0);
            var p0 = r.Forma[idx - 1];
            var p1 = r.Forma[idx];
            return (p0.Lat + (p1.Lat - p0.Lat) * t, p0.Lon + (p1.Lon - p0.Lon) * t);
        }

        private string? NombreVia(int via) => EsRotonda(via) ? null : Vias[via].Nombre;

        private bool EsRotonda(int via) => Valor(Vias[via].Tags, "junction") is "roundabout" or "circular";

        // =====================================================================
        //  Puntos sensibles (cruces, escaleras, obras...) sacados del mapa local
        // =====================================================================

        private void AgregarSensiblesLocales(Ruta ruta, List<int> viaTramo, List<int> nodoDe)
        {
            var f = ruta.Forma;
            var encontrados = new List<PuntoSensible>();
            var semaforos = new List<(double Lat, double Lon)>();

            // 1) Tramos delicados de la propia ruta: escaleras, cruces dibujados como tramo,
            //    calles sin vereda y pasajes estrechos
            for (int i = 0; i < viaTramo.Count;)
            {
                int j = i;
                while (j + 1 < viaTramo.Count && viaTramo[j + 1] == viaTramo[i]) j++;

                PuntoSensible? ps = ServicioRutas.Clasificar(Vias[viaTramo[i]].Tags);
                if (ps != null)
                {
                    ps.Puntos = ps.Tipo == "cruce"
                        ? new List<(double, double)> { f[i] }
                        : f.GetRange(i, j - i + 2);
                    encontrados.Add(ps);
                }
                i = j + 1;
            }

            // 2) Nodos de la ruta con cruce, semáforo o barrera
            var nodosRuta = new HashSet<int>(nodoDe.Where(x => x >= 0));
            for (int k = 0; k < f.Count; k++)
            {
                int nodo = nodoDe[k];
                if (nodo < 0 || EspecialDeNodo[nodo] is not { } e) continue;

                if (EsSoloSemaforo(e.Tags))
                {
                    semaforos.Add((e.Lat, e.Lon));
                    continue;
                }
                if (EsCruce(e.Tags))
                {
                    // Un paso de cebra sobre la calle por la que caminamos "a lo largo" no se cruza:
                    // solo cuenta si llegamos o salimos por una vereda/cruce peatonal.
                    bool porVereda = (k > 0 && Vias[viaTramo[k - 1]].Peatonal) ||
                                     (k < viaTramo.Count && Vias[viaTramo[k]].Peatonal);
                    if (!porVereda) continue;
                }

                PuntoSensible? ps = ServicioRutas.Clasificar(e.Tags);
                if (ps == null) continue;
                ps.Puntos = new List<(double, double)> { (e.Lat, e.Lon) };
                encontrados.Add(ps);
            }

            // 3) Cosas cerca de la ruta (cruces de las calles que atravesamos, bolardos, obras)
            double minLat = f.Min(p => p.Lat) - 0.0002, maxLat = f.Max(p => p.Lat) + 0.0002;
            double minLon = f.Min(p => p.Lon) - 0.0002, maxLon = f.Max(p => p.Lon) + 0.0002;
            bool Dentro(double la, double lo) => la >= minLat && la <= maxLat && lo >= minLon && lo <= maxLon;

            foreach (EspecialMapa e in Especiales)
            {
                if (e.Nodo >= 0 && nodosRuta.Contains(e.Nodo)) continue;
                if (!Dentro(e.Lat, e.Lon)) continue;
                double d = DistanciaARuta(f, e.Lat, e.Lon);

                if (EsSoloSemaforo(e.Tags))
                {
                    if (d <= 15) semaforos.Add((e.Lat, e.Lon));
                    continue;
                }
                if (EsCruce(e.Tags) ? d > 12 : d > 5) continue;

                PuntoSensible? ps = ServicioRutas.Clasificar(e.Tags);
                if (ps == null) continue;
                ps.Puntos = new List<(double, double)> { (e.Lat, e.Lon) };
                encontrados.Add(ps);
            }

            foreach (ObraMapa o in Obras)
            {
                var cerca = o.Puntos.Where(p => Dentro(p.Lat, p.Lon) && DistanciaARuta(f, p.Lat, p.Lon) <= 10).ToList();
                if (cerca.Count == 0) continue;
                encontrados.Add(new PuntoSensible { Tipo = "obra", Descripcion = "Obra", Puntos = cerca });
            }

            ruta.Sensibles.Clear();
            foreach (PuntoSensible ps in encontrados)
                ServicioRutas.AgregarSinDuplicar(ruta, ps);
            ServicioRutas.CompletarSensibles(ruta, semaforos);
        }

        private static bool EsCruce(Dictionary<string, string> t) =>
            Valor(t, "highway") == "crossing" || Valor(t, "crossing") != "";

        private static bool EsSoloSemaforo(Dictionary<string, string> t) =>
            Valor(t, "highway") == "traffic_signals" && !t.ContainsKey("crossing");

        private static double DistanciaARuta(List<(double Lat, double Lon)> f, double la, double lo)
        {
            double min = double.MaxValue;
            for (int i = 0; i + 1 < f.Count; i++)
            {
                double d = Geo.DistanciaASegmento(la, lo, f[i].Lat, f[i].Lon, f[i + 1].Lat, f[i + 1].Lon, out _);
                if (d < min) min = d;
            }
            return f.Count == 1 ? Geo.Distancia(la, lo, f[0].Lat, f[0].Lon) : min;
        }
    }
}

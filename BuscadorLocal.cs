using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PathFinderApp
{
    /// <summary>
    /// Búsqueda de destinos y "¿dónde estoy?" con el mapa local (reemplaza a Nominatim).
    ///
    ///  - Compara palabra por palabra, tolerando errores del reconocimiento de voz
    ///    ("tarapaka" ≈ "tarapaca"), plurales y abreviaturas ("av." = "avenida").
    ///  - Entiende categorías: "farmacia" encuentra la farmacia más cercana aunque no se diga el nombre.
    ///  - "&lt;calle&gt; &lt;número&gt;": usa el número exacto si está en el mapa, si no lo aproxima
    ///    con los números vecinos, y si no hay ninguno lleva a la calle.
    ///  - Entre resultados parecidos gana el más cercano a la persona.
    /// </summary>
    public sealed partial class MapaLocal
    {
        private const double LatCentro = -18.4783, LonCentro = -70.3126;   // centro de Arica
        private const double PuntajeMinimo = 0.62;

        /// <summary>Apodos que la gente usa y que no siempre están en el mapa. Se pueden agregar en mapa/alias.txt.</summary>
        private static readonly (string De, string A)[] AliasBase =
        {
            ("uta", "universidad de tarapaca"),
            ("la u", "universidad de tarapaca"),
            ("el hospital", "hospital juan noe"),
            ("hospital regional", "hospital juan noe"),
            ("el terminal", "terminal buses"),
            ("terminal de buses", "terminal buses"),
            ("el agro", "terminal agropecuario")
        };

        private List<(string De, string A)>? alias;

        public (string Nombre, double Lat, double Lon)? Buscar(string consulta, double? latUsuario, double? lonUsuario)
        {
            string norm = AplicarAlias(TextoMapa.Normalizar(consulta));
            string[] q = TextoMapa.Tokens(norm);
            if (q.Length == 0) return null;

            double refLat = latUsuario ?? LatCentro, refLon = lonUsuario ?? LonCentro;

            // A) Lugares y calles que calcen con todas las palabras. También se prueba uniendo
            //    palabras vecinas, porque el reconocimiento de voz a veces corta una en dos ("tara pacá").
            (string Nombre, double Lat, double Lon, double Puntaje)? mejor = null;
            foreach (string[] variante in Variantes(q))
            {
                var c = MejorCandidato(variante, refLat, refLon);
                if (c != null && (mejor == null || c.Value.Puntaje > mejor.Value.Puntaje)) mejor = c;
            }

            // B) "<calle> <número>" (ej: "18 de septiembre 1500")
            if (q.Length >= 2 && q[^1].Length <= 5 && int.TryParse(q[^1], out int numero) && numero > 0)
            {
                var (calle, puntaje) = MejorCalle(q[..^1]);
                if (calle != null && puntaje >= 0.75 && (mejor == null || mejor.Value.Puntaje < 0.95))
                {
                    var dir = Direccion(calle, numero, refLat, refLon);
                    Console.WriteLine($"[MAPA] \"{consulta}\" → dirección: {dir.Nombre}");
                    return dir;
                }
            }

            if (mejor is { } m && m.Puntaje >= PuntajeMinimo)
            {
                Console.WriteLine($"[MAPA] \"{consulta}\" → {m.Nombre} (puntaje {m.Puntaje:0.00})");
                return (m.Nombre, m.Lat, m.Lon);
            }

            Console.WriteLine($"[MAPA] \"{consulta}\" → sin resultados" +
                              (mejor is { } x ? $" (lo más parecido: {x.Nombre}, {x.Puntaje:0.00})" : ""));
            return null;
        }

        private static IEnumerable<string[]> Variantes(string[] q)
        {
            yield return q;
            for (int i = 0; i + 1 < q.Length; i++)
            {
                if (q[i].All(char.IsDigit) || q[i + 1].All(char.IsDigit)) continue;
                var unida = q.Take(i).Append(q[i] + q[i + 1]).Concat(q.Skip(i + 2)).ToArray();
                yield return unida;
            }
        }

        private (string Nombre, double Lat, double Lon, double Puntaje)? MejorCandidato(string[] q, double refLat, double refLon)
        {
            (string, double, double, double)? mejor = null;
            double mejorValor = double.MinValue;

            foreach (LugarMapa l in Lugares)
            {
                double p = 0;
                foreach (string[] v in l.Variantes)
                    p = Math.Max(p, Puntaje(q, v, l.TokensCategoria));
                if (p < PuntajeMinimo) continue;

                double km = Geo.Distancia(refLat, refLon, l.Lat, l.Lon) / 1000;
                double valor = p + l.Peso * 0.02 - Math.Min(km, 30) * 0.01;
                if (valor > mejorValor)
                {
                    mejorValor = valor;
                    mejor = (Etiqueta(l), l.Lat, l.Lon, p);
                }
            }

            foreach (CalleMapa c in Calles.Values)
            {
                double p = Puntaje(q, c.Tokens, Array.Empty<string>());
                if (p < PuntajeMinimo) continue;

                int nodo = NodoMasCercano(c.Nodos, refLat, refLon);
                double km = Geo.Distancia(refLat, refLon, NLat[nodo], NLon[nodo]) / 1000;
                double valor = p - Math.Min(km, 30) * 0.01;
                if (valor > mejorValor)
                {
                    mejorValor = valor;
                    mejor = (c.Nombre, NLat[nodo], NLon[nodo], p);
                }
            }
            return mejor;
        }

        private (CalleMapa? Calle, double Puntaje) MejorCalle(string[] q)
        {
            CalleMapa? mejor = null;
            double mejorP = 0;
            foreach (CalleMapa c in Calles.Values)
            {
                double p = Puntaje(q, c.Tokens, Array.Empty<string>());
                if (p > mejorP) { mejorP = p; mejor = c; }
            }
            return (mejor, mejorP);
        }

        /// <summary>Número exacto → aproximado entre vecinos → número cercano → la calle.</summary>
        private (string Nombre, double Lat, double Lon) Direccion(CalleMapa calle, int numero, double refLat, double refLon)
        {
            string clave = string.Join(" ", calle.Tokens);
            var dirs = Direcciones.Where(d => d.CalleNorm == clave).ToList();

            DireccionMapa? exacta = dirs.Where(d => d.Numero == numero)
                .OrderBy(d => Geo.Distancia(refLat, refLon, d.Lat, d.Lon)).FirstOrDefault();
            if (exacta != null)
                return ($"{calle.Nombre} {exacta.NumeroTexto}", exacta.Lat, exacta.Lon);

            DireccionMapa? menor = dirs.Where(d => d.Numero < numero).OrderByDescending(d => d.Numero).FirstOrDefault();
            DireccionMapa? mayor = dirs.Where(d => d.Numero > numero).OrderBy(d => d.Numero).FirstOrDefault();
            if (menor != null && mayor != null && mayor.Numero - menor.Numero <= 400 &&
                Geo.Distancia(menor.Lat, menor.Lon, mayor.Lat, mayor.Lon) < 800)
            {
                double t = (numero - menor.Numero) / (double)(mayor.Numero - menor.Numero);
                double la = menor.Lat + (mayor.Lat - menor.Lat) * t;
                double lo = menor.Lon + (mayor.Lon - menor.Lon) * t;
                return ($"{calle.Nombre} {numero}, aproximado", la, lo);
            }

            DireccionMapa? cerca = dirs.OrderBy(d => Math.Abs(d.Numero - numero)).FirstOrDefault();
            if (cerca != null && Math.Abs(cerca.Numero - numero) <= 150)
                return ($"{calle.Nombre}, cerca del {cerca.NumeroTexto}", cerca.Lat, cerca.Lon);

            int nodo = NodoMasCercano(calle.Nodos, refLat, refLon);
            return ($"{calle.Nombre}, sin el número exacto", NLat[nodo], NLon[nodo]);
        }

        /// <summary>"Hospital Juan Noé, en 18 de Septiembre" (nombre + calle, para confirmar con la persona).</summary>
        private string Etiqueta(LugarMapa l)
        {
            string? calle = l.Calle;
            if (calle == null)
            {
                var t = TramoMasCercano(l.Lat, l.Lon, 60, s => Vias[SegVia[s]].Nombre != null);
                if (t.Seg >= 0) calle = Vias[SegVia[t.Seg]].Nombre;
            }
            if (calle == null || l.EsZona || TextoMapa.Normalizar(l.Nombre).Contains(TextoMapa.Normalizar(calle)))
                return l.Nombre;
            return $"{l.Nombre}, en {calle}";
        }

        /// <summary>
        /// Qué tan bien calza la búsqueda con un nombre (0 a 1). Cada palabra buscada toma su mejor
        /// pareja en el nombre (o en la categoría); se castiga un poco que el nombre tenga palabras de más.
        /// </summary>
        private static double Puntaje(string[] q, string[] nombre, string[] categoria)
        {
            if (nombre.Length == 0 && categoria.Length == 0) return 0;

            var usadas = new bool[nombre.Length];
            double total = 0;
            foreach (string t in q)
            {
                double mejor = 0;
                int idx = -1;
                for (int j = 0; j < nombre.Length; j++)
                {
                    double s = Similar(t, nombre[j]);
                    if (s > mejor) { mejor = s; idx = j; }
                }
                foreach (string c in categoria)
                {
                    double s = Similar(t, c) * 0.9;
                    if (s > mejor) { mejor = s; idx = -1; }
                }
                if (idx >= 0) usadas[idx] = true;
                total += mejor;
            }

            double p = total / q.Length;
            int sobrantes = usadas.Count(u => !u);
            return p - Math.Min(0.2, 0.04 * sobrantes);
        }

        private static double Similar(string q, string e)
        {
            if (q == e) return 1;
            if (q.All(char.IsDigit) || e.All(char.IsDigit)) return 0;      // los números deben ser exactos
            if (e == q + "s" || q == e + "s" || e == q + "es" || q == e + "es") return 0.95;
            if (q.Length >= 3 && e.StartsWith(q, StringComparison.Ordinal)) return 0.85;
            if (e.Length >= 4 && q.StartsWith(e, StringComparison.Ordinal)) return 0.75;

            int largo = Math.Max(q.Length, e.Length);
            if (largo < 4 || Math.Abs(q.Length - e.Length) > 2) return 0;
            int d = TextoMapa.Levenshtein(q, e);
            if (d == 1) return 0.8;
            if (d == 2 && largo >= 7) return 0.65;
            return 0;
        }

        private string AplicarAlias(string norm)
        {
            alias ??= CargarAlias();
            string conEspacios = $" {norm} ";
            foreach (var (de, a) in alias)
            {
                if (conEspacios.Contains($" {de} "))
                    conEspacios = conEspacios.Replace($" {de} ", $" {a} ");
            }
            return conEspacios.Trim();
        }

        private List<(string De, string A)> CargarAlias()
        {
            var lista = AliasBase.Select(x => (TextoMapa.Normalizar(x.De), TextoMapa.Normalizar(x.A))).ToList();
            string archivo = Path.Combine(Path.GetDirectoryName(Archivo) ?? ".", "alias.txt");
            try
            {
                if (File.Exists(archivo))
                {
                    foreach (string linea in File.ReadAllLines(archivo))
                    {
                        if (linea.TrimStart().StartsWith('#')) continue;
                        int i = linea.IndexOf('=');
                        if (i <= 0) continue;
                        string de = TextoMapa.Normalizar(linea[..i]), a = TextoMapa.Normalizar(linea[(i + 1)..]);
                        if (de != "" && a != "") lista.Insert(0, (de, a)); // los del archivo mandan
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine($"[MAPA] No pude leer {archivo}: {ex.Message}"); }
            // Primero los apodos más largos ("la u" no debe pisar a "la uta")
            return lista.OrderByDescending(x => x.Item1.Length).ToList();
        }

        private int NodoMasCercano(List<int> nodos, double la, double lo)
        {
            int mejor = nodos[0];
            double dMin = double.MaxValue;
            foreach (int n in nodos)
            {
                double d = Geo.Distancia(la, lo, NLat[n], NLon[n]);
                if (d < dMin) { dMin = d; mejor = n; }
            }
            return mejor;
        }

        // =====================================================================
        //  Punto de partida dicho por la persona (modo sin GPS)
        // =====================================================================

        /// <summary>
        /// "estoy en la esquina de 18 de septiembre con baquedano" → la esquina.
        /// "sotomayor 500" / "plaza colón" → la dirección o el lugar.
        /// </summary>
        public (string Nombre, double Lat, double Lon)? BuscarOrigen(string texto)
        {
            string t = " " + TextoMapa.Normalizar(texto) + " ";
            foreach (string relleno in new[] { " estoy en ", " estoy ", " ahora ", " la esquina de ", " esquina de ",
                                               " en la esquina ", " en " })
                t = t.Replace(relleno, " ");
            t = " " + t.Trim() + " ";

            bool dijoEsquina = false;
            foreach (string sep in new[] { " con ", " esquina ", " y " })
            {
                int i = t.IndexOf(sep, StringComparison.Ordinal);
                if (i <= 0) continue;
                string a = t[..i].Trim(), b = t[(i + sep.Length)..].Trim();
                if (a == "" || b == "") continue;
                dijoEsquina = true;
                var esquina = BuscarEsquina(a, b);
                if (esquina != null) return esquina;
            }
            // Si dijo dos calles y no se cruzan, NO se adivina otro lugar: se le pide repetir
            return dijoEsquina ? null : Buscar(t.Trim(), null, null);
        }

        /// <summary>Punto donde se cruzan dos calles (prueba las 3 calles más parecidas a cada nombre).</summary>
        public (string Nombre, double Lat, double Lon)? BuscarEsquina(string calleA, string calleB)
        {
            List<CalleMapa> Candidatas(string nombre)
            {
                string[] q = TextoMapa.Tokens(nombre);
                if (q.Length == 0) return new List<CalleMapa>();
                var puntajes = Calles.Values
                    .Select(c => (c, p: Variantes(q).Max(v => Puntaje(v, c.Tokens, Array.Empty<string>()))))
                    .Where(x => x.p >= 0.62)   // tolera errores de voz: las 2 calles además deben cruzarse
                    .OrderByDescending(x => x.p)
                    .ToList();
                if (puntajes.Count == 0) return new List<CalleMapa>();
                // Solo calles casi tan parecidas como la mejor: si dijo "Altenbach" y existe "Altenbach",
                // no se cambia por "Alte Landstrasse" (una esquina equivocada es peor que no encontrarla)
                double mejor = puntajes[0].p;
                return puntajes.Where(x => x.p >= mejor - 0.1).Take(3).Select(x => x.c).ToList();
            }

            foreach (CalleMapa a in Candidatas(calleA))
            {
                foreach (CalleMapa b in Candidatas(calleB))
                {
                    if (a == b) continue;
                    // 1) Comparten un nodo: se cruzan de verdad
                    var nodosB = new HashSet<int>(b.Nodos);
                    int comun = a.Nodos.FirstOrDefault(n => nodosB.Contains(n), -1);
                    if (comun >= 0)
                    {
                        Console.WriteLine($"[MAPA] Esquina: {a.Nombre} con {b.Nombre}");
                        return ($"{a.Nombre} con {b.Nombre}", NLat[comun], NLon[comun]);
                    }
                    // 2) Casi se tocan (calles dibujadas sin unir): a menos de 25 m
                    double mejor = 25;
                    (double, double)? punto = null;
                    foreach (int na in a.Nodos)
                        foreach (int nb in b.Nodos)
                        {
                            if (Math.Abs(NLat[na] - NLat[nb]) > 0.0003 || Math.Abs(NLon[na] - NLon[nb]) > 0.0003) continue;
                            double d = Geo.Distancia(NLat[na], NLon[na], NLat[nb], NLon[nb]);
                            if (d < mejor) { mejor = d; punto = ((NLat[na] + NLat[nb]) / 2, (NLon[na] + NLon[nb]) / 2); }
                        }
                    if (punto is { } p)
                    {
                        Console.WriteLine($"[MAPA] Esquina (aprox. {mejor:0} m): {a.Nombre} con {b.Nombre}");
                        return ($"{a.Nombre} con {b.Nombre}", p.Item1, p.Item2);
                    }
                }
            }
            Console.WriteLine($"[MAPA] No encontré la esquina de \"{calleA}\" con \"{calleB}\"");
            return null;
        }

        // =====================================================================
        //  ¿Dónde estoy?
        // =====================================================================

        /// <summary>"Estás en Sotomayor, cerca del número 450, junto a Plaza Colón, sector Centro, en Arica."</summary>
        public string DescribirPosicion(double la, double lo)
        {
            var tramo = TramoMasCercano(la, lo, 40, s => Vias[SegVia[s]].Nombre != null);
            string? calle = tramo.Seg >= 0 ? Vias[SegVia[tramo.Seg]].Nombre : null;

            string? numero = null;
            if (calle != null)
            {
                string clave = string.Join(" ", TextoMapa.Tokens(calle));
                numero = Direcciones
                    .Where(d => d.CalleNorm == clave)
                    .Select(d => (d.NumeroTexto, Dist: Geo.Distancia(la, lo, d.Lat, d.Lon)))
                    .Where(x => x.Dist <= 40)
                    .OrderBy(x => x.Dist)
                    .Select(x => x.NumeroTexto)
                    .FirstOrDefault();
            }

            string? junto = Lugares
                .Where(l => !l.EsZona && Math.Abs(l.Lat - la) < 0.0005 && Math.Abs(l.Lon - lo) < 0.0005)
                .Select(l => (l.Nombre, Dist: Geo.Distancia(la, lo, l.Lat, l.Lon)))
                .Where(x => x.Dist <= 20)
                .OrderBy(x => x.Dist)
                .Select(x => x.Nombre)
                .FirstOrDefault();

            SectorMapa? sector = MasCercano(la, lo, s => s.Tipo is "suburb" or "neighbourhood" or "quarter" ? 1000 :
                                                         s.Tipo == "residential" ? 400 : -1);
            SectorMapa? ciudad = MasCercano(la, lo, s => s.Tipo is "city" ? 12000 :
                                                         s.Tipo is "town" or "village" ? 4000 :
                                                         s.Tipo == "hamlet" ? 2000 : -1);

            string frase = calle != null ? $"Estás en {calle}" : "Estás";
            if (numero != null) frase += $", cerca del número {numero}";
            if (junto != null && junto != calle) frase += $", junto a {junto}";
            if (sector != null) frase += $", sector {sector.Nombre}";
            if (ciudad != null) frase += calle != null || sector != null ? $", en {ciudad.Nombre}" : $" en {ciudad.Nombre}";

            return frase == "Estás" ? "No pude reconocer en qué calle estás." : frase + ".";
        }

        /// <summary>Sector más cercano cuyo radio (según su tipo) alcanza el punto. radio &lt; 0 = no aplica.</summary>
        private SectorMapa? MasCercano(double la, double lo, Func<SectorMapa, double> radio)
        {
            SectorMapa? mejor = null;
            double dMin = double.MaxValue;
            foreach (SectorMapa s in Sectores)
            {
                double r = radio(s);
                if (r < 0) continue;
                double d = Geo.Distancia(la, lo, s.Lat, s.Lon);
                if (d <= r && d < dMin) { dMin = d; mejor = s; }
            }
            return mejor;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PathFinderApp
{
    /// <summary>
    /// El reconocedor de voz escribe los números con letras ("trescientos cuarenta").
    /// Los buscadores de direcciones los necesitan en cifras ("340"). Esta clase convierte:
    ///   "avenida santa maría mil trescientos cuarenta" -> "avenida santa maría 1340"
    ///   "dieciocho de septiembre"                      -> "18 de septiembre"
    ///   "calle veintiuno de mayo número dos mil"       -> "calle 21 de mayo número 2000"
    /// </summary>
    public static class NumerosEnTexto
    {
        private static readonly Dictionary<string, int> Valores = new()
        {
            ["cero"] = 0, ["uno"] = 1, ["dos"] = 2, ["tres"] = 3, ["cuatro"] = 4, ["cinco"] = 5,
            ["seis"] = 6, ["siete"] = 7, ["ocho"] = 8, ["nueve"] = 9, ["diez"] = 10, ["once"] = 11,
            ["doce"] = 12, ["trece"] = 13, ["catorce"] = 14, ["quince"] = 15, ["dieciseis"] = 16,
            ["diecisiete"] = 17, ["dieciocho"] = 18, ["diecinueve"] = 19, ["veinte"] = 20,
            ["veintiuno"] = 21, ["veintiun"] = 21, ["veintidos"] = 22, ["veintitres"] = 23,
            ["veinticuatro"] = 24, ["veinticinco"] = 25, ["veintiseis"] = 26, ["veintisiete"] = 27,
            ["veintiocho"] = 28, ["veintinueve"] = 29, ["treinta"] = 30, ["cuarenta"] = 40,
            ["cincuenta"] = 50, ["sesenta"] = 60, ["setenta"] = 70, ["ochenta"] = 80, ["noventa"] = 90,
            ["cien"] = 100, ["ciento"] = 100, ["doscientos"] = 200, ["doscientas"] = 200,
            ["trescientos"] = 300, ["trescientas"] = 300, ["cuatrocientos"] = 400, ["cuatrocientas"] = 400,
            ["quinientos"] = 500, ["quinientas"] = 500, ["seiscientos"] = 600, ["seiscientas"] = 600,
            ["setecientos"] = 700, ["setecientas"] = 700, ["ochocientos"] = 800, ["ochocientas"] = 800,
            ["novecientos"] = 900, ["novecientas"] = 900
        };

        public static string Convertir(string texto)
        {
            string[] tokens = texto.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var salida = new List<string>();
            int i = 0;

            while (i < tokens.Length)
            {
                int fin = LeerNumero(tokens, i, out long valor);
                if (fin > i)
                {
                    salida.Add(valor.ToString());
                    i = fin;
                }
                else
                {
                    salida.Add(tokens[i]);
                    i++;
                }
            }
            return string.Join(' ', salida);
        }

        /// <summary>
        /// Intenta leer un número desde tokens[inicio]. Devuelve el índice siguiente al número
        /// (o "inicio" si ahí no empieza un número).
        /// </summary>
        private static int LeerNumero(string[] tokens, int inicio, out long valor)
        {
            valor = 0;
            long total = 0, actual = 0;
            int i = inicio;
            bool hayNumero = false;
            int ultimoConsumido = inicio;

            while (i < tokens.Length)
            {
                string w = Limpiar(tokens[i]);

                // "un"/"una" solo cuentan como número si van antes de "mil" ("un mil" es raro, pero "una" no)
                if ((w == "un" || w == "una") && !hayNumero)
                {
                    if (i + 1 < tokens.Length && Limpiar(tokens[i + 1]) == "mil") { actual = 1; hayNumero = true; i++; ultimoConsumido = i; continue; }
                    break;
                }

                if (Valores.TryGetValue(w, out int v))
                {
                    actual += v;
                    hayNumero = true;
                    i++;
                    ultimoConsumido = i;
                    continue;
                }

                if (w == "mil" )
                {
                    total += (actual == 0 ? 1 : actual) * 1000;
                    actual = 0;
                    hayNumero = true;
                    i++;
                    ultimoConsumido = i;
                    continue;
                }

                // "treinta y cuatro": la "y" solo se toma si une decenas con unidades
                if (w == "y" && hayNumero && actual % 10 == 0 && actual % 100 >= 30 &&
                    i + 1 < tokens.Length && Valores.TryGetValue(Limpiar(tokens[i + 1]), out int u) && u >= 1 && u <= 9)
                {
                    i++;
                    continue;
                }

                break;
            }

            if (!hayNumero) return inicio;
            valor = total + actual;
            return ultimoConsumido;
        }

        private static string Limpiar(string w)
        {
            var sb = new StringBuilder(w.Length);
            foreach (char c in w.ToLowerInvariant())
            {
                char l = c switch
                {
                    'á' => 'a', 'é' => 'e', 'í' => 'i', 'ó' => 'o', 'ú' => 'u', 'ü' => 'u',
                    _ => c
                };
                if (char.IsLetter(l)) sb.Append(l);
            }
            return sb.ToString();
        }
    }
}

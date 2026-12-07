using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PathFinderApp
{
    public class GeminiVisionService : IDisposable
    {
        /// <summary>True si la última consulta falló por falta de internet (o timeout).</summary>
        public bool SinInternet { get; private set; }

        private const string MODELO_POR_DEFECTO = "gemini-3.5-flash-lite";

        private readonly string endpoint;
        private readonly HttpClient httpClient;
        private readonly string apiKey;

        private readonly List<(string Role, string Texto)> historial = new List<(string, string)>();
        private readonly object lockHistorial = new object();
        private const int MaxTurnosHistorial = 6;

        private const string InstruccionSistema =
            """
            Eres PathFinder, un asistente por voz para personas ciegas, que lleva una cámara puesta.
            Haces tres cosas: describir lo que hay delante, leer textos y conversar de forma cercana.
            Tus respuestas se escuchan mientras la persona camina: sé MUY breve.
            Máximo 2 frases cortas. Di solo lo útil; nada de relleno ni detalles decorativos
            (colores, materiales, formas) salvo que te los pidan.
            Ubica las cosas solo como "al frente", "a tu izquierda" o "a tu derecha".
            NUNCA des órdenes de movimiento como "da 3 pasos" o "esquiva": la cámara no mide bien
            las distancias y de los obstáculos se encargan otros sensores.
            Si no entiendes la pregunta, responde solo: "No entendí, ¿puedes repetir?".
            Solo menciona lo que realmente se ve; nunca inventes.
            Si te preguntan algo que no tiene que ver con la imagen, responde como un compañero amable,
            sin mencionar la cámara.
            Responde en español, sin emojis, asteriscos, listas ni títulos.
            """;

        /// <summary>Con la cámara NoIR los colores salen alterados (rosados/morados): mejor no nombrarlos.</summary>
        private static string NotaCamara => CamaraFFmpeg.EsNoIR
            ? "\nLa cámara es infrarroja (NoIR): los colores salen alterados, así que NO menciones colores."
            : "";

        public GeminiVisionService()
        {
            apiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY")?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("No existe GEMINI_API_KEY.");

            // Se puede cambiar el modelo sin recompilar: PATHFINDER_MODELO=otro-modelo
            string modelo = Environment.GetEnvironmentVariable("PATHFINDER_MODELO") ?? MODELO_POR_DEFECTO;
            endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{modelo}:generateContent";

            // 10 s era muy poco con internet móvil / hotspot del celular
            httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

            Console.WriteLine($"[GEMINI] Servicio iniciado (modelo: {modelo}).");
        }

        /// <summary>
        /// Envía la orden a Gemini junto con la foto actual (JPEG 640x480).
        /// La imagen puede venir vacía: en ese caso se conversa solo con texto.
        /// </summary>
        /// <param name="esLectura">true en "leer": el texto puede ser largo y no se recorta.</param>
        /// <param name="detallado">true en "describe con detalle": hasta 5 frases (~70 palabras).</param>
        public async Task<string?> ResponderAsync(
            string prompt,
            byte[] imagenJpeg,
            bool esLectura = false,
            bool detallado = false,
            CancellationToken cancellationToken = default)
        {
            string? base64 = imagenJpeg.Length > 0 ? Convert.ToBase64String(imagenJpeg) : null;

            var payload = new
            {
                systemInstruction = new
                {
                    parts = new[] { new { text = InstruccionSistema + NotaCamara } }
                },
                contents = ConstruirContents(prompt, base64),
                generationConfig = new
                {
                    // Leer puede necesitar más; lo demás se mantiene corto
                    maxOutputTokens = esLectura ? 300 : detallado ? 260 : 90,
                    temperature = 0.4
                }
            };

            string json = JsonSerializer.Serialize(payload);
            const int maxIntentos = 3;

            for (int intento = 1; intento <= maxIntentos; intento++)
            {
                try
                {
                    using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                    request.Headers.Add("x-goog-api-key", apiKey);
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");

                    using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
                    string responseJson = await response.Content.ReadAsStringAsync(cancellationToken);

                    if (!response.IsSuccessStatusCode)
                    {
                        // Antes esto devolvía null en silencio y era imposible saber qué pasaba
                        Console.WriteLine($"[GEMINI] HTTP {(int)response.StatusCode}: {Recortar(responseJson, 400)}");

                        bool esReintentable =
                            response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                            response.StatusCode == HttpStatusCode.TooManyRequests ||
                            response.StatusCode == HttpStatusCode.InternalServerError ||
                            response.StatusCode == HttpStatusCode.GatewayTimeout;

                        if (esReintentable && intento < maxIntentos)
                        {
                            await Task.Delay(700 * intento, cancellationToken);
                            continue;
                        }
                        return null;
                    }

                    string? respuesta = ExtraerTexto(responseJson);
                    if (respuesta != null && !esLectura)
                        respuesta = detallado ? AcortarParaVoz(respuesta, 5, 75) : AcortarParaVoz(respuesta);

                    if (string.IsNullOrWhiteSpace(respuesta))
                    {
                        Console.WriteLine($"[GEMINI] Respuesta sin texto: {Recortar(responseJson, 400)}");
                        return null;
                    }

                    SinInternet = false;
                    GuardarTurnoEnHistorial(prompt, respuesta);
                    return respuesta;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return null; // cancelado por nosotros
                }
                catch (Exception ex) when (ex is TaskCanceledException || ex is HttpRequestException)
                {
                    // Timeout o caída de red: se reintenta
                    Console.WriteLine($"[GEMINI] Intento {intento} falló: {ex.Message}");
                    if (intento < maxIntentos)
                    {
                        await Task.Delay(700 * intento, cancellationToken);
                        continue;
                    }
                    SinInternet = true; // la navegación sigue funcionando con el mapa local
                    return null;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[GEMINI] Error: {ex.Message}");
                    return null;
                }
            }

            return null;
        }

        private object ConstruirContents(string prompt, string? imagenBase64)
        {
            var contents = new List<object>();

            lock (lockHistorial)
            {
                foreach ((string role, string texto) in historial)
                {
                    contents.Add(new
                    {
                        role,
                        parts = new object[] { new { text = texto } }
                    });
                }
            }

            object[] partes = imagenBase64 == null
                ? new object[] { new { text = prompt } }
                : new object[]
                {
                    new { text = prompt },
                    new { inlineData = new { mimeType = "image/jpeg", data = imagenBase64 } }
                };

            contents.Add(new { role = "user", parts = partes });

            return contents;
        }

        private void GuardarTurnoEnHistorial(string prompt, string respuesta)
        {
            lock (lockHistorial)
            {
                historial.Add(("user", prompt));
                historial.Add(("model", respuesta));

                int exceso = historial.Count - MaxTurnosHistorial;
                if (exceso > 0)
                    historial.RemoveRange(0, exceso);
            }
        }

        public void ReiniciarConversacion()
        {
            lock (lockHistorial)
            {
                if (historial.Count > 0)
                {
                    historial.Clear();
                    Console.WriteLine("[GEMINI] Conversación reiniciada.");
                }
            }
        }

        private static string? ExtraerTexto(string responseJson)
        {
            using JsonDocument document = JsonDocument.Parse(responseJson);
            JsonElement root = document.RootElement;

            if (!root.TryGetProperty("candidates", out JsonElement candidates) ||
                candidates.ValueKind != JsonValueKind.Array ||
                candidates.GetArrayLength() == 0)
                return null;

            JsonElement candidate = candidates[0];

            if (!candidate.TryGetProperty("content", out JsonElement content) ||
                !content.TryGetProperty("parts", out JsonElement parts) ||
                parts.ValueKind != JsonValueKind.Array)
                return null;

            StringBuilder resultado = new StringBuilder();

            foreach (JsonElement part in parts.EnumerateArray())
            {
                // Si el modelo devuelve partes de "pensamiento", no se leen en voz alta
                if (part.TryGetProperty("thought", out JsonElement thought) &&
                    thought.ValueKind == JsonValueKind.True)
                    continue;

                if (part.TryGetProperty("text", out JsonElement text))
                    resultado.Append(text.GetString());
            }

            string respuesta = resultado.ToString()
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Replace("*", "")
                .Replace("#", "")
                .Trim();

            return string.IsNullOrWhiteSpace(respuesta) ? null : respuesta;
        }

        private static string Recortar(string texto, int max) =>
            texto.Length <= max ? texto : texto.Substring(0, max) + "...";

        /// <summary>
        /// Red de seguridad por si Gemini igual se alarga: deja como máximo 2 frases y 25 palabras.
        /// </summary>
        public static string AcortarParaVoz(string texto, int maxFrases = 2, int maxPalabras = 25)
        {
            var frases = System.Text.RegularExpressions.Regex
                .Split(texto.Trim(), @"(?<=[\.\!\?])\s+")
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Take(maxFrases)
                .ToList();
            string resultado = string.Join(" ", frases);

            string[] palabras = resultado.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (palabras.Length > maxPalabras)
                resultado = string.Join(' ', palabras.Take(maxPalabras)).TrimEnd(',', ';', ':') + ".";

            return resultado;
        }

        public string ObtenerPrompt(string comando)
        {
            return comando switch
            {
                "describir" => "Di en una frase dónde está la persona y lo más importante que tiene delante (personas, puertas, escaleras, vehículos), con su posición: al frente, a la izquierda o a la derecha. Máximo 15 palabras. Sin colores ni detalles decorativos.",
                "describir_detalle" =>
                    "La persona pidió una descripción DETALLADA (esta vez puedes usar hasta 5 frases cortas, máximo 70 palabras). " +
                    "Primero di qué tipo de lugar es. Luego lo importante de izquierda a derecha: personas, puertas, escaleras, " +
                    "desniveles, vehículos, objetos en el camino y letreros (lee su texto si se alcanza). " +
                    "Ubica cada cosa como al frente, a tu izquierda o a tu derecha, y si está cerca o lejos. " +
                    (CamaraFFmpeg.EsNoIR ? "No menciones colores. " : "Menciona colores solo si ayudan a reconocer algo (por ejemplo, la puerta roja). ") +
                    "No des órdenes de movimiento ni inventes lo que no se ve.",
                "leer" => "Lee el texto visible en la imagen. Devuelve solamente el texto legible, en orden natural de lectura. Si no hay, responde 'No veo texto legible'.",
                _ => "Describe brevemente la imagen."
            };
        }

        /// <summary>
        /// Conversación liviana: puede ser sobre la imagen o una charla cualquiera.
        /// Se agrega la fecha y hora para que pueda responder "¿qué hora es?" y similares.
        /// </summary>
        public string ObtenerPromptParaPregunta(string pregunta, string? ubicacion = null)
        {
            // Si el GPS ya sabe dónde está, se le da a Gemini como contexto (ej: "¿qué hay cerca?")
            string contextoUbicacion = ubicacion == null
                ? ""
                : $"Ubicación aproximada del usuario según el GPS: {ubicacion}\n";

            return $"""
                Ahora es {FechaHoraEnPalabras()}.
                {contextoUbicacion}El usuario te dice: "{pregunta}".
                Si se refiere a lo que tiene delante, respóndele basándote en la imagen.
                Si no, conversa con él de forma natural y amable.
                Responde en máximo 20 palabras, directo a lo que preguntó.
                """;
        }

        private static string FechaHoraEnPalabras()
        {
            // InvariantGlobalization está activo, así que los nombres se arman a mano
            string[] dias = { "domingo", "lunes", "martes", "miércoles", "jueves", "viernes", "sábado" };
            string[] meses = { "enero", "febrero", "marzo", "abril", "mayo", "junio", "julio",
                               "agosto", "septiembre", "octubre", "noviembre", "diciembre" };
            DateTime ahora = DateTime.Now;
            return $"{dias[(int)ahora.DayOfWeek]} {ahora.Day} de {meses[ahora.Month - 1]} de {ahora.Year}, " +
                   $"{ahora.Hour}:{ahora.Minute:00} horas";
        }

        // =====================================================================
        //  Vigilancia de peligros durante la navegación
        // =====================================================================

        public sealed record ResultadoPeligro(bool Peligro, bool Bloqueo, string Alerta);

        private const string PromptPeligro =
            """
            Eres los ojos de una persona ciega que está caminando por la calle guiada por GPS.
            La imagen es lo que tiene justo delante (cámara a la altura del pecho).
            Detecta SOLO peligros reales e inmediatos en su camino, en los próximos 5 metros:
            hoyos, zanjas, tapas de alcantarilla abiertas, desniveles, escalones o soleras altas,
            obras, vallas o cintas de peligro, vereda o calle cerrada, postes, letreros o ramas
            a la altura de la cabeza, autos o motos sobre la vereda o acercándose, bicicletas,
            objetos grandes en el suelo, agua, barro o superficie resbalosa, perros sueltos.
            Ignora lo que no esté en su camino, personas caminando normalmente y autos estacionados en la calzada.
            Si la imagen está oscura o borrosa, o no hay nada peligroso, responde peligro=false y alerta vacía.
            Si hay peligro: alerta de máximo 8 palabras en español, con qué es, dónde
            (al frente, a tu izquierda, a tu derecha) y a qué distancia aproximada.
            bloqueo=true solo si el paso por donde va está cerrado o es imposible seguir por ahí.
            """;

        /// <summary>
        /// Revisa una foto buscando peligros. No usa ni modifica el historial de la conversación
        /// y hace un solo intento (si falla, la próxima foto llega en pocos segundos).
        /// </summary>
        public async Task<ResultadoPeligro?> DetectarPeligroAsync(byte[] imagenJpeg, bool espCubreFrente = false,
                                                                CancellationToken ct = default)
        {
            if (imagenJpeg.Length == 0) return null;

            // Si la ESP32 está conectada, sus sensores de distancia y su cámara ya avisan (vibrando)
            // personas, animales y obstáculos al frente: Gemini se concentra en lo demás.
            string prompt = espCubreFrente
                ? PromptPeligro + "\nNO avises personas, animales ni obstáculos al frente a la altura del cuerpo: " +
                  "de eso ya se encarga otro sensor. Concéntrate en el suelo (hoyos, zanjas, desniveles, escalones, " +
                  "agua), obras, vereda o calle cerrada, y cosas a la altura de la cabeza."
                : PromptPeligro;

            var payload = new
            {
                contents = new object[]
                {
                    new
                    {
                        role = "user",
                        parts = new object[]
                        {
                            new { text = prompt },
                            new { inlineData = new { mimeType = "image/jpeg", data = Convert.ToBase64String(imagenJpeg) } }
                        }
                    }
                },
                generationConfig = new
                {
                    temperature = 0.1,
                    maxOutputTokens = 120,
                    responseMimeType = "application/json",
                    responseSchema = new
                    {
                        type = "OBJECT",
                        properties = new
                        {
                            peligro = new { type = "BOOLEAN" },
                            bloqueo = new { type = "BOOLEAN" },
                            alerta = new { type = "STRING" }
                        },
                        @required = new[] { "peligro", "bloqueo", "alerta" }
                    }
                }
            };

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Headers.Add("x-goog-api-key", apiKey);
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using HttpResponseMessage response = await httpClient.SendAsync(request, ct);
                string responseJson = await response.Content.ReadAsStringAsync(ct);

                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[VIGILANCIA] Gemini HTTP {(int)response.StatusCode}: {Recortar(responseJson, 200)}");
                    return null;
                }

                string? texto = ExtraerTexto(responseJson);
                if (string.IsNullOrWhiteSpace(texto)) return null;

                using JsonDocument doc = JsonDocument.Parse(texto);
                JsonElement r = doc.RootElement;
                bool peligro = r.TryGetProperty("peligro", out JsonElement p) && p.ValueKind == JsonValueKind.True;
                bool bloqueo = r.TryGetProperty("bloqueo", out JsonElement b) && b.ValueKind == JsonValueKind.True;
                string alerta = r.TryGetProperty("alerta", out JsonElement a) ? a.GetString() ?? "" : "";

                return new ResultadoPeligro(peligro, bloqueo, alerta.Trim());
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                Console.WriteLine($"[VIGILANCIA] Error: {ex.Message}");
                return null;
            }
        }

        public static bool ExisteApiKey()
        {
            string? key = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            return !string.IsNullOrWhiteSpace(key);
        }

        public void Dispose()
        {
            httpClient.Dispose();
        }
    }
}

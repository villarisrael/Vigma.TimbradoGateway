using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Vigma.TimbradoGateway.Helpers
{
    /// <summary>
    /// Detecta si un contenido guardado (columna json_enviado) es JSON, XML o texto,
    /// lo formatea con sangría y genera HTML resaltado para mostrarlo.
    /// </summary>
    public static class ContenidoFormatter
    {
        public const string FormatoJson = "json";
        public const string FormatoXml = "xml";
        public const string FormatoTexto = "texto";
        public const string FormatoVacio = "vacio";

        public sealed record Resultado(string Formato, bool EsValido, string Formateado, string Html);

        public static Resultado Procesar(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return new Resultado(FormatoVacio, false, "", "");

            // Quita BOM y espacios iniciales para detectar el tipo
            var limpio = raw.Trim().TrimStart('\uFEFF').Trim();

            if (limpio.StartsWith("<"))
            {
                if (TryFormatearXml(limpio, out var xml))
                    return new Resultado(FormatoXml, true, xml, ResaltarXml(xml));
                return new Resultado(FormatoXml, false, limpio, ResaltarXml(limpio));
            }

            if (limpio.StartsWith("{") || limpio.StartsWith("["))
            {
                if (TryFormatearJson(limpio, out var json))
                    return new Resultado(FormatoJson, true, json, ResaltarJson(json));
                return new Resultado(FormatoJson, false, limpio, ResaltarJson(limpio));
            }

            return new Resultado(FormatoTexto, false, raw, WebUtility.HtmlEncode(raw));
        }

        /// <summary>Solo formatea (sin HTML). Útil para respuestas AJAX que usan textContent.</summary>
        public static string Formatear(string? raw) => Procesar(raw).Formateado;

        // ───────────────────────── JSON ─────────────────────────
        public static bool TryFormatearJson(string json, out string formateado)
        {
            try
            {
                // DateParseHandling.None evita que Newtonsoft reescriba fechas (ej. "Fecha" del CFDI)
                using var reader = new JsonTextReader(new StringReader(json))
                {
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Decimal
                };
                var token = JToken.ReadFrom(reader);
                formateado = token.ToString(Formatting.Indented);
                return true;
            }
            catch
            {
                formateado = json;
                return false;
            }
        }

        private static readonly Regex JsonToken = new(
            @"(?<str>""(?:\\.|[^""\\])*"")(?<colon>\s*:)?|(?<lit>\b(?:true|false|null)\b)|(?<num>-?\b\d+(?:\.\d+)?(?:[eE][+-]?\d+)?\b)|(?<punct>[{}\[\],:])",
            RegexOptions.Compiled);

        public static string ResaltarJson(string json)
        {
            var sb = new StringBuilder(json.Length * 2);
            int last = 0;
            foreach (Match m in JsonToken.Matches(json))
            {
                sb.Append(WebUtility.HtmlEncode(json.Substring(last, m.Index - last)));
                if (m.Groups["str"].Success)
                {
                    var cls = m.Groups["colon"].Success ? "json-key" : "json-string";
                    sb.Append("<span class=\"").Append(cls).Append("\">")
                      .Append(WebUtility.HtmlEncode(m.Groups["str"].Value)).Append("</span>");
                    if (m.Groups["colon"].Success)
                        sb.Append("<span class=\"json-punctuation\">").Append(m.Groups["colon"].Value).Append("</span>");
                }
                else if (m.Groups["lit"].Success)
                    sb.Append("<span class=\"json-boolean\">").Append(m.Value).Append("</span>");
                else if (m.Groups["num"].Success)
                    sb.Append("<span class=\"json-number\">").Append(m.Value).Append("</span>");
                else
                    sb.Append("<span class=\"json-punctuation\">").Append(m.Value).Append("</span>");
                last = m.Index + m.Length;
            }
            sb.Append(WebUtility.HtmlEncode(json.Substring(last)));
            return sb.ToString();
        }

        // ───────────────────────── XML ─────────────────────────
        public static bool TryFormatearXml(string xml, out string formateado)
        {
            try
            {
                var doc = XDocument.Parse(xml, LoadOptions.None);
                var cuerpo = doc.ToString(SaveOptions.None); // con sangría
                formateado = doc.Declaration != null
                    ? doc.Declaration + Environment.NewLine + cuerpo
                    : cuerpo;
                return true;
            }
            catch
            {
                formateado = xml;
                return false;
            }
        }

        private static readonly Regex XmlNodo = new(
            @"<!--[\s\S]*?-->|<!\[CDATA\[[\s\S]*?\]\]>|<[^>]+>",
            RegexOptions.Compiled);

        private static readonly Regex XmlTag = new(
            @"^<(?<open>/|\?|!)?(?<name>[^\s/>?]+)(?<attrs>[\s\S]*?)(?<close>/|\?)?>$",
            RegexOptions.Compiled);

        private static readonly Regex XmlAttr = new(
            @"(?<name>[^\s=]+)(?<eq>\s*=\s*)(?<val>""[^""]*""|'[^']*')",
            RegexOptions.Compiled);

        public static string ResaltarXml(string xml)
        {
            var sb = new StringBuilder(xml.Length * 2);
            int last = 0;
            foreach (Match nodo in XmlNodo.Matches(xml))
            {
                sb.Append(WebUtility.HtmlEncode(xml.Substring(last, nodo.Index - last)));
                last = nodo.Index + nodo.Length;

                var texto = nodo.Value;
                if (texto.StartsWith("<!--") || texto.StartsWith("<![CDATA["))
                {
                    sb.Append("<span class=\"json-punctuation\">").Append(WebUtility.HtmlEncode(texto)).Append("</span>");
                    continue;
                }

                var t = XmlTag.Match(texto);
                if (!t.Success)
                {
                    sb.Append(WebUtility.HtmlEncode(texto));
                    continue;
                }

                sb.Append("<span class=\"json-punctuation\">&lt;")
                  .Append(WebUtility.HtmlEncode(t.Groups["open"].Value)).Append("</span>");
                sb.Append("<span class=\"json-key\">").Append(WebUtility.HtmlEncode(t.Groups["name"].Value)).Append("</span>");

                var attrs = t.Groups["attrs"].Value;
                int la = 0;
                foreach (Match a in XmlAttr.Matches(attrs))
                {
                    sb.Append(WebUtility.HtmlEncode(attrs.Substring(la, a.Index - la)));
                    sb.Append("<span class=\"json-number\">").Append(WebUtility.HtmlEncode(a.Groups["name"].Value)).Append("</span>")
                      .Append("<span class=\"json-punctuation\">").Append(WebUtility.HtmlEncode(a.Groups["eq"].Value)).Append("</span>")
                      .Append("<span class=\"json-string\">").Append(WebUtility.HtmlEncode(a.Groups["val"].Value)).Append("</span>");
                    la = a.Index + a.Length;
                }
                sb.Append(WebUtility.HtmlEncode(attrs.Substring(la)));

                sb.Append("<span class=\"json-punctuation\">")
                  .Append(WebUtility.HtmlEncode(t.Groups["close"].Value)).Append("&gt;</span>");
            }
            sb.Append(WebUtility.HtmlEncode(xml.Substring(last)));
            return sb.ToString();
        }
    }
}

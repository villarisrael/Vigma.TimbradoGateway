using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Vigma.TimbradoGateway.Utils;

/// <summary>
/// Limpia los espacios de los valores de texto de un JSON de timbrado (estructura MultiFacturas):
///  - convierte tabs, saltos de línea, NBSP y otros espacios Unicode a espacio normal
///  - elimina caracteres de control y de ancho cero
///  - colapsa espacios consecutivos ("MATE  REF" -> "MATE REF")
///  - quita espacios al inicio y al final
/// El SAT normaliza así los espacios en la cadena original; si el PAC recibe dobles
/// espacios o caracteres raros puede fallar el sellado o responder vacío.
/// No toca los nodos "conf" (cer/key/pass) ni "PAC" (credenciales).
/// </summary>
public static class JsonCfdiSanitizer
{
    private static readonly HashSet<string> _excluir = new(StringComparer.OrdinalIgnoreCase) { "conf", "PAC" };
    private static readonly Regex _multiEspacio = new(@" {2,}", RegexOptions.Compiled);

    /// <returns>Cantidad de valores que se modificaron.</returns>
    public static int Sanitize(JToken token)
    {
        int cambios = 0;
        SanitizeNode(token, ref cambios);
        return cambios;
    }

    private static void SanitizeNode(JToken token, ref int cambios)
    {
        switch (token)
        {
            case JObject obj:
                foreach (var prop in obj.Properties())
                {
                    if (_excluir.Contains(prop.Name)) continue;
                    SanitizeNode(prop.Value, ref cambios);
                }
                break;

            case JArray arr:
                foreach (var item in arr) SanitizeNode(item, ref cambios);
                break;

            case JValue val when val.Type == JTokenType.String:
                var original = (string?)val.Value ?? "";
                var limpio = LimpiarTexto(original);
                if (!string.Equals(original, limpio, StringComparison.Ordinal))
                {
                    val.Value = limpio;
                    cambios++;
                }
                break;
        }
    }

    public static string LimpiarTexto(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;

        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            // Ancho cero / BOM: se eliminan
            if (ch is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF') continue;

            if (char.IsWhiteSpace(ch)) { sb.Append(' '); continue; } // \t \r \n NBSP, etc.
            if (char.IsControl(ch)) continue;                         // otros de control

            sb.Append(ch);
        }

        return _multiEspacio.Replace(sb.ToString(), " ").Trim();
    }
}

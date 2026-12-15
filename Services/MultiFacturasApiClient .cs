using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Vigma.TimbradoGateway.Services;

public interface IMultiFacturasApiClient
{
    /// <summary>
    /// Timbra enviando JSON al endpoint /api.
    /// MF requiere típicamente: modo=JSON, json={...}
    /// </summary>
    Task<string> TimbrarJsonAsync(string json, CancellationToken ct = default);

    /// <summary>
    /// Cancela un CFDI usando cancelacion2022.
    /// Envía modo=JSON, json={modulo:"cancelacion2022", accion:"cancelar", ...}
    /// </summary>
    Task<string> CancelarJsonAsync(string json, CancellationToken ct = default);
}

public sealed class MultiFacturasApiClient : IMultiFacturasApiClient
{
    private readonly HttpClient _http;
    private readonly ILogger<MultiFacturasApiClient> _log;

    // Opciones de serialización (por si en el futuro mandamos objeto, ahorita recibimos string json)
    private static readonly JsonSerializerOptions _jsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public MultiFacturasApiClient(HttpClient http, ILogger<MultiFacturasApiClient> log)
    {
        _http = http;
        _log = log;
    }

    public async Task<string> TimbrarJsonAsync(string json, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ArgumentException("El JSON es requerido.", nameof(json));

        // MF: según tu prueba en Postman -> 2 variables "modo" y "json"
        // Lo mandamos como form-url-encoded (es lo más común en estos servicios)
        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string,string>("modo", "JSON"),
            new KeyValuePair<string,string>("json", json)
        });

        // POST a baseAddress (https://ws.multifacturas.com/api/) sin path extra
        using var resp = await _http.PostAsync("", content, ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);

        // Si MF responde 200 con error en body, no lo tratamos como excepción HTTP.
        // Si quieres forzar exception para != 2xx, descomenta:
        // resp.EnsureSuccessStatusCode();

        _log.LogInformation("MF API status={StatusCode} len={Len}", (int)resp.StatusCode, raw?.Length ?? 0);

        if (string.IsNullOrWhiteSpace(raw))
            return RespuestaVaciaComoJson(resp, json.Length);

        return raw;
    }

    /// <summary>
    /// MF a veces responde sin cuerpo (error interno de su lado, timeout del proxy, etc.).
    /// En lugar de un texto genérico, devolvemos un JSON con el status HTTP para que
    /// quede en el log de errores y se pueda diagnosticar.
    /// </summary>
    private string RespuestaVaciaComoJson(HttpResponseMessage resp, int largoJsonEnviado)
    {
        var status = (int)resp.StatusCode;
        var texto =
            $"Respuesta vacía del PAC/MF (HTTP {status} {resp.ReasonPhrase}, " +
            $"content-type={resp.Content.Headers.ContentType?.ToString() ?? "n/a"}, " +
            $"json enviado={largoJsonEnviado} caracteres).";

        _log.LogWarning("MF API respondió vacío. {Detalle}", texto);

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["codigo_mf_numero"] = null,
            ["codigo_mf_texto"]  = texto,
            ["http_status"]      = status
        });
    }

    public async Task<string> CancelarJsonAsync(string json, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ArgumentException("El JSON de cancelación es requerido.", nameof(json));

        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("modo", "JSON"),
            new KeyValuePair<string, string>("json", json)
        });

        using var resp = await _http.PostAsync("", content, ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);

        _log.LogInformation("MF Cancelar status={StatusCode} len={Len}", (int)resp.StatusCode, raw?.Length ?? 0);

        return raw;
    }
}

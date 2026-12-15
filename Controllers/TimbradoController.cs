using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;
using TimbradoGateway.Contracts.Mf;
using Vigma.TimbradoGateway.DTOs;
using Vigma.TimbradoGateway.Infrastructure;
using Vigma.TimbradoGateway.Services;

namespace Vigma.TimbradoGateway.Controllers;

[ApiController]
[Route("v1/timbrar")]
public class TimbradoController : ControllerBase
{
    private readonly ITimbradoService _svc;
   

    private readonly HashSet<string> _optionalHeaderNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Cuenta",
            "Tipo",
            "IDCliente",
            "Referencia",
            "Comunidad",
            "Articulos"
        };
    private List<KeyValuePair<string, string>> _headersAdicionales = new();

    public TimbradoController(ITimbradoService svc)
    {
        _svc = svc;
        
    }

    // ✅ Health check (sin API Key)
    [HttpGet("health")]
    [AllowAnonymous] // si no usas autenticación global, puedes quitarlo
    public IActionResult Health()
    {
        return Ok(new
        {
            ok = true,
            service = "Vigma.TimbradoGateway",
            controller = "TimbradoController",
            route = "/v1/timbrar/health",
            utc = DateTime.UtcNow,
            uptimeSeconds = (long)TimeSpan.FromMilliseconds(Environment.TickCount64).TotalSeconds
        });
    }

    private bool TryGetApiKey(out string apiKey)
    {
        apiKey = string.Empty;

       

        if (Request.Headers.TryGetValue("X-Api-Key", out var v) && !string.IsNullOrWhiteSpace(v))
        {
            apiKey = v.ToString().Trim();
            return true;
        }
        if (Request.Headers.TryGetValue("X-API-KEY", out var v2) && !string.IsNullOrWhiteSpace(v2))
        {
            apiKey = v2.ToString().Trim();
            return true;
        }

        if (Request.Headers.TryGetValue("Authorization", out var auth) && !string.IsNullOrWhiteSpace(auth))
        {
            var s = auth.ToString();
            const string prefix = "Bearer ";
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                apiKey = s.Substring(prefix.Length).Trim();
                if (!string.IsNullOrWhiteSpace(apiKey)) return true;
            }
        }

        return false;
    }

    private IActionResult ApiKeyMissing()
        => Unauthorized(new { ok = false, mensaje = "Falta API Key. Envia header X-Api-Key o Authorization: Bearer {apiKey}." });

    [HttpPost("ini")]
    public async Task<IActionResult> TimbrarIni([FromBody] TimbradoIniRequest? req, CancellationToken ct)
    {
        CapturarHeadersAdicionales();
        var adicionales = _headersAdicionales
      .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);  //checa que datos adicionales trae en el header

        if (!TryGetApiKey(out var apiKey)) return ApiKeyMissing();
        if (req is null || string.IsNullOrWhiteSpace(req.ini))
            return BadRequest(new { ok = false, mensaje = "El campo 'ini' es requerido." });

        try
        {
            var resp = await _svc.TimbrarDesdeIniAsync(apiKey, req.ini,adicionales, ct);
            return Ok(resp);
        }
        catch (TenantSuspendidoException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { ok = false, codigo = TenantSuspendidoException.Codigo, mensaje = ex.Message }); }
        catch (UnauthorizedAccessException ex) { return Unauthorized(new { ok = false, mensaje = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { ok = false, mensaje = ex.Message }); }
        catch (Exception ex) { return StatusCode(500, new { ok = false, mensaje = ex.Message }); }
    }

    [HttpPost("ini-json")]
    public async Task<IActionResult> TimbrarIniJson([FromBody] TimbradoIniRequest? req, CancellationToken ct)
    {
        CapturarHeadersAdicionales();
        var adicionales = _headersAdicionales
     .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase); //checa que datos adicionales trae en el header de la solcitud 
        if (!TryGetApiKey(out var apiKey)) return ApiKeyMissing(); 
        if (req is null || string.IsNullOrWhiteSpace(req.ini))
            return BadRequest(new { ok = false, mensaje = "El campo 'ini' es requerido." });

        try
        {
            var resp = await _svc.TimbrarDesdeIniJsonAsync(apiKey, req.ini, adicionales, ct );
            return Ok(resp);
        }
        catch (TenantSuspendidoException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { ok = false, codigo = TenantSuspendidoException.Codigo, mensaje = ex.Message }); }
        catch (UnauthorizedAccessException ex) { return Unauthorized(new { ok = false, mensaje = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { ok = false, mensaje = ex.Message }); }
        catch (Exception ex) { return StatusCode(500, new { ok = false, mensaje = ex.Message }); }
    }

    /// <summary>
    /// POST /v1/timbrar/json
    /// El cliente manda el JSON ya construido (estructura MultiFacturas).
    /// El gateway inyecta PAC + certificado del tenant y lo pasa directo a MF.
    /// </summary>
    [HttpPost("json")]
    public async Task<IActionResult> TimbrarDesdeJson([FromBody] TimbradoRawJsonRequest? req, CancellationToken ct)
    {
        CapturarHeadersAdicionales();
        var adicionales = _headersAdicionales
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);

        if (!TryGetApiKey(out var apiKey)) return ApiKeyMissing();

        if (req is null || string.IsNullOrWhiteSpace(req.json))
            return BadRequest(new { ok = false, mensaje = "El campo 'json' es requerido." });

        try
        {
            var resp = await _svc.TimbrarDesdeJsonAsync(apiKey, req.json, adicionales, ct);
            return Ok(resp);
        }
        catch (TenantSuspendidoException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { ok = false, codigo = TenantSuspendidoException.Codigo, mensaje = ex.Message }); }
        catch (UnauthorizedAccessException ex) { return Unauthorized(new { ok = false, mensaje = ex.Message }); }
        catch (ArgumentException ex)           { return BadRequest(new { ok = false, mensaje = ex.Message }); }
        catch (Exception ex)                   { return StatusCode(500, new { ok = false, mensaje = ex.Message }); }
    }

    // ********************************************checar estados y estadisticas *****///////////


    /// <summary>
    /// POST /v1/timbrar/xml
    /// El cliente manda el CFDI XML sin el atributo Sello.
    /// El gateway lee el keyPEM del tenant y delega sellado+timbrado a FacturaLO PLUS.
    /// Siempre timbra con FacturaLO PLUS, sin importar el pac_proveedor del tenant (requiere API Key de FacturaLO).
    /// </summary>
    [HttpPost("xml")]
    public async Task<IActionResult> TimbrarDesdeXml([FromBody] TimbradoXmlRequest? req, CancellationToken ct)
    {
        CapturarHeadersAdicionales();
        var adicionales = _headersAdicionales
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);

        if (!TryGetApiKey(out var apiKey)) return ApiKeyMissing();

        if (req is null || string.IsNullOrWhiteSpace(req.xml))
            return BadRequest(new { ok = false, mensaje = "El campo 'xml' es requerido." });

        try
        {
            var resp = await _svc.TimbrarDesdeXmlAsync(apiKey, req.xml, adicionales, ct);
            return Ok(resp);
        }
        catch (TenantSuspendidoException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { ok = false, codigo = TenantSuspendidoException.Codigo, mensaje = ex.Message }); }
        catch (UnauthorizedAccessException ex)  { return Unauthorized(new { ok = false, mensaje = ex.Message }); }
        catch (ArgumentException ex)             { return BadRequest(new { ok = false, mensaje = ex.Message }); }
        catch (InvalidOperationException ex)     { return BadRequest(new { ok = false, mensaje = ex.Message }); }
        catch (Exception ex)                     { return StatusCode(500, new { ok = false, mensaje = ex.Message }); }
    }

    private void CapturarHeadersAdicionales()  // captura si viene cuenta, idcliente, tipo, referencia
    {
        var list = new List<KeyValuePair<string, string>>();

        foreach (var name in _optionalHeaderNames)
        {
            if (Request.Headers.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                // Si el header trae múltiples valores, los unimos por coma
                list.Add(new KeyValuePair<string, string>(name, value.ToString().Trim()));
            }
        }

        _headersAdicionales = list;
    }

}

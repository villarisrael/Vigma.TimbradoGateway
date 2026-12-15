using Vigma.TimbradoGateway.Infrastructure;
using Vigma.TimbradoGateway.Models;
using Vigma.TimbradoGateway.Utils;

using Microsoft.EntityFrameworkCore;
using Vigma.TimbradoGateway.Infrastructure;
using Vigma.TimbradoGateway.Models;
using Vigma.TimbradoGateway.Utils;

namespace Vigma.TimbradoGateway.Services;

/// <summary>
/// El tenant existe y la API Key es correcta, pero la cuenta está suspendida (Activo = false).
/// Hereda de UnauthorizedAccessException para que cualquier catch existente la siga tratando como rechazo;
/// los controllers la atrapan antes y responden 403.
/// </summary>
public class TenantSuspendidoException : UnauthorizedAccessException
{
    public const string Codigo = "CUENTA_SUSPENDIDA";
    public TenantSuspendidoException()
        : base("Tu cuenta ha sido suspendida. Contacta a soporte para más información.") { }
}



public interface ITenantConfigService
{
    Task<(Tenant tenant, Certificado cert)> GetByApiKeyAsync(string apiKey, string rfcEmisor);

    Task<Tenant> GetTenantByIdAsync(long tenantId);

    /// <summary>
    /// Resuelve tenant + certificado a partir de tenantId y rfcEmisor.
    /// Uso interno (monitor web), no requiere API Key.
    /// </summary>
    Task<(Tenant tenant, Certificado cert)> GetByTenantIdAsync(long tenantId, string rfcEmisor);
}


public class TenantConfigService : ITenantConfigService
{
    private readonly TimbradoDbContext _db;

    public TenantConfigService(TimbradoDbContext db) => _db = db;


    public async Task<Tenant> GetTenantByIdAsync(long tenantId)
    {
        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId && t.Activo);
        if (tenant == null) throw new Exception("Tenant no encontrado o inactivo.");
        return tenant;
    }

    public async Task<(Tenant tenant, Certificado cert)> GetByApiKeyAsync(string apiKey, string rfcEmisor)
    {
        var keyHash = HashHelper.Sha256(apiKey);

        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.ApiKeyHash == keyHash);
        if (tenant == null)
            throw new UnauthorizedAccessException("API Key inválida.");
        if (!tenant.Activo)
            throw new TenantSuspendidoException();

        var cert = await _db.Certificados.FirstOrDefaultAsync(c => c.TenantId == tenant.Id && c.RFC == rfcEmisor);
        if (cert == null) throw new Exception("No hay certificado registrado para ese RFC emisor.");

        return (tenant, cert);
    }

    public async Task<(Tenant tenant, Certificado cert)> GetByTenantIdAsync(long tenantId, string rfcEmisor)
    {
        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId && t.Activo);
        if (tenant == null) throw new Exception("Tenant no encontrado o inactivo.");

        var cert = await _db.Certificados.FirstOrDefaultAsync(c => c.TenantId == tenantId && c.RFC == rfcEmisor);
        if (cert == null) throw new Exception("No hay certificado registrado para ese RFC emisor.");

        return (tenant, cert);
    }
}

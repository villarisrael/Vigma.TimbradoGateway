using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Vigma.TimbradoGateway.Infrastructure;
using Vigma.TimbradoGateway.Services;
using Vigma.TimbradoGateway.Util;

namespace Vigma.TimbradoGateway.Pages.Monitor.Tenants.Certificados;

public class EditModel : PageModel
{
    private readonly TimbradoDbContext _db;
    private readonly IConfiguration _cfg;
    private readonly OpenSslService _openssl;

    public int TenantId { get; set; }
    public int CertId { get; set; }
    public string RFC { get; set; } = "";

    [BindProperty] public bool Activo { get; set; }
    [BindProperty] public string? KeyPassword { get; set; }

    [BindProperty] public IFormFile? CerFile { get; set; }
    [BindProperty] public IFormFile? KeyFile { get; set; }
    [BindProperty] public IFormFile? PfxFile { get; set; }

    public bool Ok { get; set; }
    public string? Message { get; set; }

    public EditModel(TimbradoDbContext db, IConfiguration cfg, OpenSslService openssl)
    {
        _db = db;
        _cfg = cfg;
        _openssl = openssl;
    }

    public async Task<IActionResult> OnGetAsync(int tenantId, int certId)
    {
        TenantId = tenantId;
        CertId = certId;

        var c = await _db.Certificados.FirstOrDefaultAsync(x => x.Id == certId && x.TenantId == tenantId);
        if (c == null) return NotFound();

        RFC = c.RFC;
        Activo = (bool)c.Activo;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int tenantId, int certId)
    {
        // OJO: OnGetAsync re-lee el certificado de BD y pisa las propiedades enlazadas,
        // así que conservamos el valor que envió el formulario antes de llamarlo.
        var activoForm = Activo;

        await OnGetAsync(tenantId, certId);

        Activo = activoForm;

        try
        {
            var c = await _db.Certificados.FirstOrDefaultAsync(x => x.Id == certId && x.TenantId == tenantId);
            if (c == null) return NotFound();

            c.Activo = Activo;

            var basePath = _cfg["Timbrado:CertBasePath"] ?? "/opt/timbrado/certs";
            var dir = Path.Combine(basePath, tenantId.ToString(), c.RFC);
            Directory.CreateDirectory(dir);

            // ── Convención unificada con la pantalla de Alta (Create.cshtml.cs) ──
            //   {RFC}.cer / {RFC}.key / {RFC}.pfx   -> archivos originales (DER / PKCS#12)
            //   {RFC}.cer.pem / {RFC}.key.pem       -> convertidos a PEM (FacturaLO PLUS)
            // Antes esta pantalla guardaba "original.cer"/"original.key" y dejaba
            // cer_path/key_path apuntando al .pem, lo que rompía el timbrado porque
            // MultiFacturas espera el DER en base64.
            var cerDer = Path.Combine(dir, $"{c.RFC}.cer");
            var keyDer = Path.Combine(dir, $"{c.RFC}.key");
            var pfxDer = Path.Combine(dir, $"{c.RFC}.pfx");
            var cerPem = Path.Combine(dir, $"{c.RFC}.cer.pem");
            var keyPem = Path.Combine(dir, $"{c.RFC}.key.pem");

            // password nuevo?
            if (!string.IsNullOrWhiteSpace(KeyPassword))
                c.KeyPasswordEnc = KeyPassword;

            var pass = c.KeyPasswordEnc ?? "";

            // Reemplazo por PFX tiene prioridad
            if (PfxFile != null && PfxFile.Length > 0)
            {
                await SaveAsync(PfxFile, pfxDer);
                await _openssl.RunAsync($"pkcs12 -in \"{pfxDer}\" -clcerts -nokeys -out \"{cerPem}\" -passin pass:\"{Escape(pass)}\"");
                await _openssl.RunAsync($"pkcs12 -in \"{pfxDer}\" -nocerts -nodes -out \"{keyPem}\" -passin pass:\"{Escape(pass)}\"");

                c.TipoCarga = "PFX";
                c.PfxPath = pfxDer;
            }
            else
            {
                if (CerFile != null && CerFile.Length > 0) await SaveAsync(CerFile, cerDer);
                if (KeyFile != null && KeyFile.Length > 0) await SaveAsync(KeyFile, keyDer);

                // Regenera PEM si subieron algo
                if (CerFile != null && CerFile.Length > 0)
                    await _openssl.RunAsync($"x509 -inform DER -in \"{cerDer}\" -out \"{cerPem}\"");

                if (KeyFile != null && KeyFile.Length > 0)
                    await _openssl.RunAsync($"pkcs8 -inform DER -in \"{keyDer}\" -passin pass:\"{Escape(pass)}\" -out \"{keyPem}\"");

                // Igual que en el alta: el .cer y el .key deben ser del mismo par SAT.
                if ((CerFile != null || KeyFile != null)
                    && System.IO.File.Exists(cerDer) && System.IO.File.Exists(keyDer))
                {
                    await _openssl.VerificarParClavesAsync(cerDer, keyDer, pass);
                }

                if (CerFile != null && CerFile.Length > 0) c.TipoCarga = "CERKEY";
            }

            // ── Vigencia y NoCertificado ──
            // Se leen del DER con el mismo lector que usa el alta, porque el SAT exige
            // el NoCertificado de 20 dígitos y OpenSSL devuelve el serial en hexadecimal.
            var certInfo = System.IO.File.Exists(cerDer)
                ? CertificadoReader.LeerCertificado(cerDer)
                : null;

            if (certInfo != null)
            {
                c.VigenciaInicio = certInfo.VigenciaInicio;
                c.VigenciaFin = certInfo.VigenciaFin;
                c.NoCertificado = certInfo.NoCertificado;
            }
            else if (System.IO.File.Exists(cerPem))
            {
                // Sin DER (carga por PFX) sólo actualizamos vigencias.
                // NO tocamos NoCertificado para no dejar el serial hexadecimal en BD.
                var (start, end, _) = await _openssl.ReadCertInfoAsync(cerPem);
                c.VigenciaInicio = start;
                c.VigenciaFin = end;
            }

            // ── Rutas: sólo se persiste lo que realmente existe en disco ──
            if (System.IO.File.Exists(cerDer)) c.CerPath = cerDer;
            if (System.IO.File.Exists(keyDer)) c.KeyPath = keyDer;
            if (System.IO.File.Exists(cerPem)) c.CerPemPath = cerPem;
            if (System.IO.File.Exists(keyPem)) c.KeyPemPath = keyPem;

            c.ActualizadoUtc = DateTime.UtcNow;

            await _db.SaveChangesAsync();

            Ok = true;
            Message = "Cambios guardados.";
        }
        catch (Exception ex)
        {
            Ok = false;
            Message = ex.Message;
        }

        return Page();
    }

    private static async Task SaveAsync(IFormFile f, string path)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        await f.CopyToAsync(fs);
    }

    private static string Escape(string pass) => pass.Replace("\"", "\\\"");
}

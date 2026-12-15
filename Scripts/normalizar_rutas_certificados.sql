-- ============================================================================
--  OPCIONAL — normalización de rutas de certificados
--  Vigma.TimbradoGateway  ·  base: timbrado_gateway  ·  tabla: certificados
-- ============================================================================
--
--  NO ES NECESARIO EJECUTARLO.
--
--  El gateway ya resuelve solo estos casos: TimbradoService.ResolverDerPath()
--  localiza el .cer/.key en formato DER aunque cer_path/key_path apunten al
--  .pem o aunque el archivo en disco se llame "original.cer"/"original.key".
--
--  Este script sirve únicamente si algún día se quiere dejar la base de datos
--  y el disco con la convención única:
--
--      /opt/timbrado/certs/{tenant_id}/{RFC}/{RFC}.cer       <- DER  (cer_path)
--      /opt/timbrado/certs/{tenant_id}/{RFC}/{RFC}.key       <- DER  (key_path)
--      /opt/timbrado/certs/{tenant_id}/{RFC}/{RFC}.cer.pem   <- PEM  (cer_pem_path)
--      /opt/timbrado/certs/{tenant_id}/{RFC}/{RFC}.key.pem   <- PEM  (key_pem_path)
--
--  ORDEN CORRECTO: primero renombrar los archivos en el servidor (paso 0),
--  después ejecutar los UPDATE. Si se hace al revés, la BD apunta a archivos
--  que todavía no existen.
-- ============================================================================


-- ── PASO 0 · en el servidor Linux, renombrar los "original.*" ───────────────
--
--   cd /opt/timbrado/certs
--   for d in */*/ ; do
--       rfc=$(basename "$d")
--       [ -f "$d/original.cer" ] && mv -n "$d/original.cer" "$d/$rfc.cer"
--       [ -f "$d/original.key" ] && mv -n "$d/original.key" "$d/$rfc.key"
--       [ -f "$d/original.pfx" ] && mv -n "$d/original.pfx" "$d/$rfc.pfx"
--   done
--
--   (mv -n no sobreescribe si el destino ya existe)


-- ── PASO 1 · diagnóstico: ¿qué registros están desalineados? ────────────────

SELECT
    c.id,
    c.tenant_id,
    c.rfc,
    c.cer_path,
    c.key_path,
    c.cer_pem_path,
    c.key_pem_path,
    CASE
        WHEN c.cer_path LIKE '%.pem' OR c.key_path LIKE '%.pem'       THEN 'apunta al PEM'
        WHEN c.cer_path LIKE '%original.cer'
          OR c.key_path LIKE '%original.key'                          THEN 'nombre original.*'
        ELSE 'ok'
    END AS diagnostico
FROM certificados c
ORDER BY diagnostico DESC, c.tenant_id, c.rfc;


-- ── PASO 2 · respaldo de las columnas antes de tocar nada ───────────────────

CREATE TABLE IF NOT EXISTS certificados_rutas_backup AS
SELECT id, tenant_id, rfc, cer_path, key_path, cer_pem_path, key_pem_path, NOW() AS respaldado
FROM certificados;


-- ── PASO 3 · normalizar las cuatro rutas ───────────────────────────────────
--  Se reconstruyen a partir de tenant_id y rfc, que es la convención que usa
--  la pantalla de alta (Pages/Monitor/Tenants/Certificados/Create.cshtml.cs).
--  Ajusta '/opt/timbrado/certs' si cambiaste Timbrado:CertBasePath.

START TRANSACTION;

UPDATE certificados
SET
    cer_path     = CONCAT('/opt/timbrado/certs/', tenant_id, '/', rfc, '/', rfc, '.cer'),
    key_path     = CONCAT('/opt/timbrado/certs/', tenant_id, '/', rfc, '/', rfc, '.key'),
    cer_pem_path = CONCAT('/opt/timbrado/certs/', tenant_id, '/', rfc, '/', rfc, '.cer.pem'),
    key_pem_path = CONCAT('/opt/timbrado/certs/', tenant_id, '/', rfc, '/', rfc, '.key.pem')
WHERE tipo_carga IS NULL OR tipo_carga <> 'PFX';

-- Los certificados cargados por .pfx no tienen .cer/.key en DER:
-- para esos sólo se normalizan las rutas de los PEM y el propio .pfx.
UPDATE certificados
SET
    pfx_path     = CONCAT('/opt/timbrado/certs/', tenant_id, '/', rfc, '/', rfc, '.pfx'),
    cer_pem_path = CONCAT('/opt/timbrado/certs/', tenant_id, '/', rfc, '/', rfc, '.cer.pem'),
    key_pem_path = CONCAT('/opt/timbrado/certs/', tenant_id, '/', rfc, '/', rfc, '.key.pem')
WHERE tipo_carga = 'PFX';

-- Revisa el resultado antes de confirmar:
--   SELECT id, tenant_id, rfc, cer_path, key_path FROM certificados ORDER BY tenant_id, rfc;

COMMIT;
-- ROLLBACK;  -- usar en su lugar si algo no cuadra


-- ── PASO 4 · si hiciera falta volver atrás ─────────────────────────────────
--
-- UPDATE certificados c
-- JOIN certificados_rutas_backup b ON b.id = c.id
-- SET c.cer_path     = b.cer_path,
--     c.key_path     = b.key_path,
--     c.cer_pem_path = b.cer_pem_path,
--     c.key_pem_path = b.key_pem_path;

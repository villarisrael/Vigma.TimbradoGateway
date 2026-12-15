using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;
using Vigma.TimbradoGateway.Models;

namespace Vigma.TimbradoGateway.Services.Facturalo;

/// <summary>
/// Convierte un JObject con la estructura JSON estilo MultiFacturas
/// (la que produce IniToMfRequestMapper o la que envía el cliente al endpoint /json)
/// en un CFDI 4.0 XML SIN atributo Sello.
///
/// FacturaLO PLUS recibirá este XML + el keyPEM y se encargará de sellar y timbrar.
///
/// Soporta: TipoDeComprobante I, E, P (Pagos 2.0).
/// Inyecta NoCertificado y el certificado .cer.pem en base64 desde el modelo Certificado.
/// </summary>
public sealed class JsonMfToCfdiXmlBuilder
{
    // ── Namespaces CFDI 4.0 ──────────────────────────────────────────────────
    private static readonly XNamespace NsCfdi  = "http://www.sat.gob.mx/cfd/4";
    private static readonly XNamespace NsXsi   = "http://www.w3.org/2001/XMLSchema-instance";
    private static readonly XNamespace NsPago  = "http://www.sat.gob.mx/Pagos20";
    private static readonly XNamespace NsCartaPorte = "http://www.sat.gob.mx/CartaPorte31";

    private const string SchemaLocCfdi =
        "http://www.sat.gob.mx/cfd/4 http://www.sat.gob.mx/sitio_internet/cfd/4/cfdv40.xsd";
    private const string SchemaLocPago =
        "http://www.sat.gob.mx/Pagos20 http://www.sat.gob.mx/sitio_internet/cfd/Pagos/Pagos20.xsd";
    private const string SchemaLocCartaPorte =
        "http://www.sat.gob.mx/CartaPorte31 http://www.sat.gob.mx/sitio_internet/cfd/CartaPorte/CartaPorte31.xsd";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// Para XML que llega ya armado (endpoint /xml): agrega NoCertificado y Certificado
    /// del CSD del tenant al nodo cfdi:Comprobante si no vienen o vienen vacíos.
    /// No modifica ningún otro atributo ni nodo.
    /// </summary>
    public string InyectarCertificado(string xmlSinSello, Certificado cert)
    {
        if (string.IsNullOrWhiteSpace(xmlSinSello)) throw new ArgumentException("XML vacío.", nameof(xmlSinSello));
        if (cert is null) throw new ArgumentNullException(nameof(cert));

        var doc = XDocument.Parse(xmlSinSello, LoadOptions.PreserveWhitespace);
        var comp = doc.Root ?? throw new ArgumentException("El XML no tiene nodo raíz.");
        if (comp.Name != NsCfdi + "Comprobante")
            throw new ArgumentException("El nodo raíz debe ser cfdi:Comprobante (CFDI 4.0).");

        var cambio = false;

        if (string.IsNullOrWhiteSpace((string?)comp.Attribute("NoCertificado")))
        {
            comp.SetAttributeValue("NoCertificado", NormalizarNoCertificado(cert.NoCertificado));
            cambio = true;
        }

        if (string.IsNullOrWhiteSpace((string?)comp.Attribute("Certificado")))
        {
            comp.SetAttributeValue("Certificado", LeerCertificadoEnBase64(ResolveCerPemPath(cert)));
            cambio = true;
        }

        return cambio ? SerializeUtf8(doc) : xmlSinSello;
    }

    /// <summary>
    /// Construye el XML CFDI 4.0 sin Sello a partir del JSON estilo MF.
    /// </summary>
    /// <param name="jsonMf">JObject con: factura, emisor, receptor, conceptos, impuestos, pagos20, CfdisRelacionados, InformacionGlobal.</param>
    /// <param name="cert">Certificado del tenant (proporciona NoCertificado y la ruta del .cer.pem).</param>
    public string BuildXmlSinSello(JObject jsonMf, Certificado cert)
    {
        if (jsonMf is null) throw new ArgumentNullException(nameof(jsonMf));
        if (cert   is null) throw new ArgumentNullException(nameof(cert));

        var factura  = jsonMf["factura"]  as JObject ?? throw new ArgumentException("Falta nodo 'factura' en el JSON.");
        var emisor   = jsonMf["emisor"]   as JObject ?? throw new ArgumentException("Falta nodo 'emisor' en el JSON.");
        var receptor = jsonMf["receptor"] as JObject ?? throw new ArgumentException("Falta nodo 'receptor' en el JSON.");

        var tipoComp = (factura.Value<string>("tipocomprobante") ?? "").Trim().ToUpperInvariant();
        if (tipoComp is not ("I" or "E" or "P" or "T"))
            throw new InvalidOperationException(
                $"TipoDeComprobante '{tipoComp}' no soportado por FacturaLO en este builder. Soportados: I, E, P, T.");

        // ── 1) Datos del certificado ─────────────────────────────────────────
        var noCertificado = NormalizarNoCertificado(cert.NoCertificado);
        if (string.IsNullOrWhiteSpace(noCertificado))
            throw new InvalidOperationException("El certificado del tenant no tiene 'no_certificado'.");

        var pemPath = ResolveCerPemPath(cert);
        var certBase64 = LeerCertificadoEnBase64(pemPath);

        // ── 2) Comprobante (atributos) ───────────────────────────────────────
        var comprobante = new XElement(NsCfdi + "Comprobante",
            new XAttribute(XNamespace.Xmlns + "cfdi", NsCfdi.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "xsi",  NsXsi.NamespaceName)
        );

        // Schema location (con o sin pagos20 / cartaporte31)
        var schemaLoc = SchemaLocCfdi;
        var hasPagos = tipoComp == "P" && jsonMf["pagos20"] is JObject;
        var hasCartaPorte = jsonMf["cartaporte31"] is JObject;
        if (hasPagos)
        {
            comprobante.Add(new XAttribute(XNamespace.Xmlns + "pago20", NsPago.NamespaceName));
            schemaLoc = SchemaLocCfdi + " " + SchemaLocPago;
        }
        if (hasCartaPorte)
        {
            comprobante.Add(new XAttribute(XNamespace.Xmlns + "cartaporte31", NsCartaPorte.NamespaceName));
            schemaLoc += " " + SchemaLocCartaPorte;
        }
        comprobante.Add(new XAttribute(NsXsi + "schemaLocation", schemaLoc));

        // Atributos requeridos
        AddAttr(comprobante, "Version", factura.Value<string>("version") ?? jsonMf.Value<string>("version_cfdi") ?? "4.0");
        AddAttrIfPresent(comprobante, "Serie",  factura.Value<string>("serie"));
        AddAttrIfPresent(comprobante, "Folio",  factura.Value<string>("folio"));

        var fechaIso = ResolverFecha(factura["fecha_expedicion"]);
        AddAttr(comprobante, "Fecha", fechaIso);

        // FormaPago: requerido para I/E (cuando MetodoPago=PUE). No aplica para P ni T.
        if (tipoComp is "I" or "E")
            AddAttrIfPresent(comprobante, "FormaPago", factura.Value<string>("forma_pago"));

        AddAttr(comprobante, "NoCertificado", noCertificado);
        AddAttr(comprobante, "Certificado",  certBase64);

        // CondicionesDePago (solo I/E)
        if (tipoComp is "I" or "E")
            AddAttrIfPresent(comprobante, "CondicionesDePago", factura.Value<string>("condicionesDePago"));

        // Totales
        // En P y T: SubTotal=0, Total=0 por regla del SAT
        if (tipoComp is "P" or "T")
        {
            AddAttr(comprobante, "SubTotal", "0");
        }
        else
        {
            AddAttr(comprobante, "SubTotal", FmtMonto(factura.Value<string>("subtotal")));
            var descStr = factura.Value<string>("descuento");
            if (!string.IsNullOrWhiteSpace(descStr) && decimal.TryParse(descStr, NumberStyles.Any, Inv, out var d) && d > 0m)
                AddAttr(comprobante, "Descuento", FmtMonto(descStr));
        }

        // Moneda: T usa "XXX" (sin valor monetario); P y demás usan lo que traigan
        AddAttr(comprobante, "Moneda", factura.Value<string>("moneda") ?? (tipoComp == "T" ? "XXX" : "MXN"));
        var tc = factura.Value<string>("tipocambio");
        if (!string.IsNullOrWhiteSpace(tc) && !string.Equals(factura.Value<string>("moneda"), "MXN", StringComparison.OrdinalIgnoreCase)
            && tipoComp != "T") // T no lleva TipoCambio
            AddAttr(comprobante, "TipoCambio", FmtDecimal(tc, 6));

        if (tipoComp is "P" or "T")
            AddAttr(comprobante, "Total", "0");
        else
            AddAttr(comprobante, "Total", FmtMonto(factura.Value<string>("total")));

        AddAttr(comprobante, "TipoDeComprobante", tipoComp);
        AddAttr(comprobante, "Exportacion", factura.Value<string>("Exportacion") ?? factura.Value<string>("exportacion") ?? "01");

        // MetodoPago: requerido para I/E. No aplica para P ni T.
        if (tipoComp is "I" or "E")
            AddAttrIfPresent(comprobante, "MetodoPago", factura.Value<string>("metodo_pago"));

        AddAttrIfPresent(comprobante, "LugarExpedicion", factura.Value<string>("LugarExpedicion") ?? factura.Value<string>("lugarexpedicion"));
        AddAttrIfPresent(comprobante, "Confirmacion", factura.Value<string>("Confirmacion"));

        // ── 3) InformacionGlobal (opcional) ──────────────────────────────────
        if (jsonMf["InformacionGlobal"] is JObject ig && ig.HasValues)
        {
            var elIg = new XElement(NsCfdi + "InformacionGlobal");
            CopyAttrsFromObject(elIg, ig, "Periodicidad", "Meses", "Año");
            comprobante.Add(elIg);
        }

        // ── 4) CfdiRelacionados (opcional) — viene como arreglo desde MF ─────
        if (jsonMf["CfdisRelacionados"] is JArray rels && rels.Count > 0)
        {
            foreach (var rel in rels.OfType<JObject>())
            {
                var elRels = new XElement(NsCfdi + "CfdiRelacionados");
                AddAttrIfPresent(elRels, "TipoRelacion", rel.Value<string>("TipoRelacion"));

                if (rel["UUID"] is JArray uuids)
                {
                    foreach (var u in uuids)
                    {
                        var uu = u?.ToString();
                        if (string.IsNullOrWhiteSpace(uu)) continue;
                        var elRel = new XElement(NsCfdi + "CfdiRelacionado",
                            new XAttribute("UUID", uu));
                        elRels.Add(elRel);
                    }
                }
                comprobante.Add(elRels);
            }
        }

        // ── 5) Emisor ─────────────────────────────────────────────────────────
        var elEmisor = new XElement(NsCfdi + "Emisor");
        AddAttr(elEmisor, "Rfc", emisor.Value<string>("rfc") ?? "");
        AddAttr(elEmisor, "Nombre", emisor.Value<string>("nombre") ?? "");
        AddAttr(elEmisor, "RegimenFiscal", emisor.Value<string>("RegimenFiscal") ?? emisor.Value<string>("regimenfiscal") ?? "");
        AddAttrIfPresent(elEmisor, "FacAtrAdquirente", emisor.Value<string>("FacAtrAdquirente"));
        comprobante.Add(elEmisor);

        // ── 6) Receptor ───────────────────────────────────────────────────────
        var elReceptor = new XElement(NsCfdi + "Receptor");
        AddAttr(elReceptor, "Rfc", receptor.Value<string>("rfc") ?? "");
        AddAttr(elReceptor, "Nombre", receptor.Value<string>("nombre") ?? "");
        AddAttr(elReceptor, "DomicilioFiscalReceptor", receptor.Value<string>("DomicilioFiscalReceptor") ?? receptor.Value<string>("domiciliofiscalreceptor") ?? "");
        AddAttrIfPresent(elReceptor, "ResidenciaFiscal", receptor.Value<string>("ResidenciaFiscal"));
        AddAttrIfPresent(elReceptor, "NumRegIdTrib", receptor.Value<string>("NumRegIdTrib"));
        AddAttr(elReceptor, "RegimenFiscalReceptor", receptor.Value<string>("RegimenFiscalReceptor") ?? receptor.Value<string>("regimenfiscalreceptor") ?? "");
        AddAttr(elReceptor, "UsoCFDI", receptor.Value<string>("UsoCFDI") ?? receptor.Value<string>("usocfdi") ?? "");
        comprobante.Add(elReceptor);

        // ── 7) Conceptos ──────────────────────────────────────────────────────
        var elConceptos = new XElement(NsCfdi + "Conceptos");
        if (jsonMf["conceptos"] is JArray conceptos)
        {
            foreach (var c in conceptos.OfType<JObject>())
                elConceptos.Add(BuildConcepto(c, tipoComp));
        }
        comprobante.Add(elConceptos);

        // ── 8) Impuestos globales (solo I/E) ──────────────────────────────────
        if (tipoComp is "I" or "E" && jsonMf["impuestos"] is JObject impG && impG.HasValues)
        {
            var elImp = BuildImpuestosGlobales(impG);
            if (elImp.HasElements || elImp.HasAttributes)
                comprobante.Add(elImp);
        }

        // ── 9) Complemento Pagos20 ────────────────────────────────────────────
        if (hasPagos && jsonMf["pagos20"] is JObject p20)
        {
            var elComplemento = new XElement(NsCfdi + "Complemento");
            elComplemento.Add(BuildPagos20(p20));
            comprobante.Add(elComplemento);
        }

        // ── 9b) Complemento CartaPorte 3.1 ───────────────────────────────────
        if (hasCartaPorte && jsonMf["cartaporte31"] is JObject cp31)
        {
            var elComplemento = new XElement(NsCfdi + "Complemento");
            elComplemento.Add(BuildCartaPorte31(cp31));
            comprobante.Add(elComplemento);
        }

        // ── 10) Serializar ────────────────────────────────────────────────────
        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            comprobante);

        return SerializeUtf8(doc);
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  CONCEPTOS
    // ─────────────────────────────────────────────────────────────────────────
    private XElement BuildConcepto(JObject c, string tipoComp)
    {
        var el = new XElement(NsCfdi + "Concepto");

        AddAttr(el, "ClaveProdServ", c.Value<string>("ClaveProdServ") ?? "");
        AddAttrIfPresent(el, "NoIdentificacion", c.Value<string>("NoIdentificacion"));

        // Para Pagos: Cantidad=1, ClaveUnidad=ACT, ValorUnitario=0, Importe=0, Descripcion="Pago"
        if (tipoComp == "P")
        {
            AddAttr(el, "Cantidad", "1");
            AddAttr(el, "ClaveUnidad", c.Value<string>("ClaveUnidad") ?? "ACT");
            AddAttr(el, "Descripcion", c.Value<string>("Descripcion") ?? "Pago");
            AddAttr(el, "ValorUnitario", "0");
            AddAttr(el, "Importe", "0");
            AddAttr(el, "ObjetoImp", c.Value<string>("ObjetoImp") ?? "01");
            return el;
        }

        // Para Traslado (CartaPorte): ValorUnitario=0, Importe=0, ObjetoImp=01
        if (tipoComp == "T")
        {
            AddAttr(el, "Cantidad", c.Value<string>("Cantidad") ?? "1");
            AddAttr(el, "ClaveUnidad", c.Value<string>("ClaveUnidad") ?? "E48");
            AddAttrIfPresent(el, "Unidad", c.Value<string>("Unidad"));
            AddAttr(el, "Descripcion", c.Value<string>("Descripcion") ?? "Servicio de traslado");
            AddAttr(el, "ValorUnitario", "0");
            AddAttr(el, "Importe", "0");
            AddAttr(el, "ObjetoImp", c.Value<string>("ObjetoImp") ?? "01");
            return el;
        }

        AddAttr(el, "Cantidad", FmtDecimal(c.Value<string>("Cantidad"), 6));
        AddAttr(el, "ClaveUnidad", c.Value<string>("ClaveUnidad") ?? "");
        AddAttrIfPresent(el, "Unidad", c.Value<string>("Unidad"));
        AddAttr(el, "Descripcion", c.Value<string>("Descripcion") ?? "");
        AddAttr(el, "ValorUnitario", FmtMonto(c.Value<string>("ValorUnitario")));
        AddAttr(el, "Importe", FmtMonto(c.Value<string>("Importe")));

        var descStr = c.Value<string>("Descuento");
        if (!string.IsNullOrWhiteSpace(descStr) && decimal.TryParse(descStr, NumberStyles.Any, Inv, out var d) && d > 0m)
            AddAttr(el, "Descuento", FmtMonto(descStr));

        AddAttr(el, "ObjetoImp", c.Value<string>("ObjetoImp") ?? "02");

        // Impuestos del concepto
        if (c["Impuestos"] is JObject impC && impC.HasValues)
        {
            var elImpC = new XElement(NsCfdi + "Impuestos");

            if (impC["Traslados"] is JArray tras && tras.Count > 0)
            {
                var elTras = new XElement(NsCfdi + "Traslados");
                foreach (var t in tras.OfType<JObject>())
                {
                    var elT = new XElement(NsCfdi + "Traslado");
                    AddAttr(elT, "Base",       FmtMonto(t.Value<string>("Base")));
                    AddAttr(elT, "Impuesto",   t.Value<string>("Impuesto") ?? "");
                    AddAttr(elT, "TipoFactor", t.Value<string>("TipoFactor") ?? "");
                    var tipoFactor = t.Value<string>("TipoFactor") ?? "";
                    if (!string.Equals(tipoFactor, "Exento", StringComparison.OrdinalIgnoreCase))
                    {
                        AddAttr(elT, "TasaOCuota", FmtDecimal(t.Value<string>("TasaOCuota"), 6));
                        AddAttr(elT, "Importe",    FmtMonto(t.Value<string>("Importe")));
                    }
                    elTras.Add(elT);
                }
                if (elTras.HasElements) elImpC.Add(elTras);
            }

            if (impC["Retenciones"] is JArray rets && rets.Count > 0)
            {
                var elRets = new XElement(NsCfdi + "Retenciones");
                foreach (var r in rets.OfType<JObject>())
                {
                    var elR = new XElement(NsCfdi + "Retencion");
                    AddAttr(elR, "Base",       FmtMonto(r.Value<string>("Base")));
                    AddAttr(elR, "Impuesto",   r.Value<string>("Impuesto") ?? "");
                    AddAttr(elR, "TipoFactor", r.Value<string>("TipoFactor") ?? "Tasa");
                    AddAttr(elR, "TasaOCuota", FmtDecimal(r.Value<string>("TasaOCuota"), 6));
                    AddAttr(elR, "Importe",    FmtMonto(r.Value<string>("Importe")));
                    elRets.Add(elR);
                }
                if (elRets.HasElements) elImpC.Add(elRets);
            }

            if (elImpC.HasElements) el.Add(elImpC);
        }

        return el;
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  IMPUESTOS GLOBALES (Comprobante.Impuestos)
    // ─────────────────────────────────────────────────────────────────────────
    private XElement BuildImpuestosGlobales(JObject imp)
    {
        var el = new XElement(NsCfdi + "Impuestos");

        // TotalImpuestosRetenidos
        var totRet = imp.Value<string>("TotalImpuestosRetenidos");
        if (!string.IsNullOrWhiteSpace(totRet))
            AddAttr(el, "TotalImpuestosRetenidos", FmtMonto(totRet));

        // TotalImpuestosTrasladados
        var totTras = imp.Value<string>("TotalImpuestosTrasladados");
        if (!string.IsNullOrWhiteSpace(totTras))
            AddAttr(el, "TotalImpuestosTrasladados", FmtMonto(totTras));

        // Retenciones (mapper las llama "retenciones" minúsculas)
        var arrRetA = imp["retenciones"] as JArray ?? imp["Retenciones"] as JArray;
        if (arrRetA != null && arrRetA.Count > 0)
        {
            var elRets = new XElement(NsCfdi + "Retenciones");
            foreach (var r in arrRetA.OfType<JObject>())
            {
                var elR = new XElement(NsCfdi + "Retencion");
                AddAttr(elR, "Impuesto", r.Value<string>("impuesto") ?? r.Value<string>("Impuesto") ?? "");
                AddAttr(elR, "Importe",  FmtMonto(r.Value<string>("importe") ?? r.Value<string>("Importe")));
                elRets.Add(elR);
            }
            if (elRets.HasElements) el.Add(elRets);
        }

        // Traslados (mapper los llama "translados" — typo conservado en el JSON MF)
        var arrTrasA = imp["translados"] as JArray ?? imp["Traslados"] as JArray ?? imp["traslados"] as JArray;
        if (arrTrasA != null && arrTrasA.Count > 0)
        {
            var elTras = new XElement(NsCfdi + "Traslados");
            foreach (var t in arrTrasA.OfType<JObject>())
            {
                var elT = new XElement(NsCfdi + "Traslado");
                AddAttr(elT, "Base",       FmtMonto(t.Value<string>("Base") ?? t.Value<string>("base")));
                AddAttr(elT, "Impuesto",   t.Value<string>("impuesto") ?? t.Value<string>("Impuesto") ?? "");
                AddAttr(elT, "TipoFactor", t.Value<string>("TipoFactor") ?? "Tasa");
                AddAttr(elT, "TasaOCuota", FmtDecimal(t.Value<string>("tasa") ?? t.Value<string>("TasaOCuota"), 6));
                AddAttr(elT, "Importe",    FmtMonto(t.Value<string>("importe") ?? t.Value<string>("Importe")));
                elTras.Add(elT);
            }
            if (elTras.HasElements) el.Add(elTras);
        }

        return el;
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  COMPLEMENTO PAGOS 2.0
    // ─────────────────────────────────────────────────────────────────────────
    private XElement BuildPagos20(JObject p20)
    {
        var elPagos = new XElement(NsPago + "Pagos",
            new XAttribute("Version", "2.0"));

        // Totales
        if (p20["Totales"] is JObject tot && tot.HasValues)
        {
            var elTot = new XElement(NsPago + "Totales");

            CopyMontoAttr(elTot, tot, "TotalRetencionesIVA");
            CopyMontoAttr(elTot, tot, "TotalRetencionesISR");
            CopyMontoAttr(elTot, tot, "TotalRetencionesIEPS");

            CopyMontoAttr(elTot, tot, "TotalTrasladosBaseIVA16");
            CopyMontoAttr(elTot, tot, "TotalTrasladosImpuestoIVA16");
            CopyMontoAttr(elTot, tot, "TotalTrasladosBaseIVA8");
            CopyMontoAttr(elTot, tot, "TotalTrasladosImpuestoIVA8");
            CopyMontoAttr(elTot, tot, "TotalTrasladosBaseIVA0");
            CopyMontoAttr(elTot, tot, "TotalTrasladosImpuestoIVA0");
            CopyMontoAttr(elTot, tot, "TotalTrasladosBaseIVAExento");

            // Aliases con 08/00 que produce el mapper
            CopyMontoAttr(elTot, tot, "TotalTrasladosBaseIVA08", attrNameOverride: "TotalTrasladosBaseIVA8");
            CopyMontoAttr(elTot, tot, "TotalTrasladosImpuestoIVA08", attrNameOverride: "TotalTrasladosImpuestoIVA8");
            CopyMontoAttr(elTot, tot, "TotalTrasladosBaseIVA00", attrNameOverride: "TotalTrasladosBaseIVA0");
            CopyMontoAttr(elTot, tot, "TotalTrasladosImpuestoIVA00", attrNameOverride: "TotalTrasladosImpuestoIVA0");

            CopyMontoAttr(elTot, tot, "MontoTotalPagos");

            elPagos.Add(elTot);
        }

        // Pagos
        if (p20["Pagos"] is JArray pagos)
        {
            foreach (var p in pagos.OfType<JObject>())
                elPagos.Add(BuildPago(p));
        }

        return elPagos;
    }

    private XElement BuildPago(JObject p)
    {
        var el = new XElement(NsPago + "Pago");

        AddAttr(el, "FechaPago", FechaIso(p, "FechaPago"));
        AddAttr(el, "FormaDePagoP", p.Value<string>("FormaDePagoP") ?? "");
        AddAttr(el, "MonedaP", p.Value<string>("MonedaP") ?? "MXN");
        // SAT: si MonedaP = MXN, TipoCambioP debe ser exactamente "1"
        if (string.Equals(p.Value<string>("MonedaP") ?? "MXN", "MXN", StringComparison.OrdinalIgnoreCase))
            AddAttr(el, "TipoCambioP", "1");
        else
            AddAttrIfPresent(el, "TipoCambioP", FmtTipoCambio(p.Value<string>("TipoCambioP"), 6));
        AddAttr(el, "Monto", FmtMonto(p.Value<string>("Monto")));

        AddAttrIfPresent(el, "NumOperacion", p.Value<string>("NumOperacion"));
        AddAttrIfPresent(el, "RfcEmisorCtaOrd", p.Value<string>("RfcEmisorCtaOrd"));
        AddAttrIfPresent(el, "NomBancoOrdExt", p.Value<string>("NomBancoOrdExt"));
        AddAttrIfPresent(el, "CtaOrdenante", p.Value<string>("CtaOrdenante"));
        AddAttrIfPresent(el, "RfcEmisorCtaBen", p.Value<string>("RfcEmisorCtaBen"));
        AddAttrIfPresent(el, "CtaBeneficiario", p.Value<string>("CtaBeneficiario"));
        AddAttrIfPresent(el, "TipoCadPago", p.Value<string>("TipoCadPago"));
        AddAttrIfPresent(el, "CertPago", p.Value<string>("CertPago"));
        AddAttrIfPresent(el, "CadPago", p.Value<string>("CadPago"));
        AddAttrIfPresent(el, "SelloPago", p.Value<string>("SelloPago"));

        // DoctoRelacionado (mapper lo guarda en singular como arreglo)
        var docs = p["DoctoRelacionado"] as JArray ?? p["DoctosRelacionados"] as JArray;
        if (docs != null)
        {
            foreach (var d in docs.OfType<JObject>())
                el.Add(BuildDoctoRelacionado(d));
        }

        // ImpuestosP (a nivel pago)
        if (p["ImpuestosP"] is JObject impP && impP.HasValues)
        {
            var elImpP = new XElement(NsPago + "ImpuestosP");

            if (impP["RetencionesP"] is JArray retP && retP.Count > 0)
            {
                var elRets = new XElement(NsPago + "RetencionesP");
                foreach (var r in retP.OfType<JObject>())
                {
                    var elR = new XElement(NsPago + "RetencionP");
                    AddAttr(elR, "ImpuestoP", r.Value<string>("ImpuestoP") ?? "");
                    AddAttr(elR, "ImporteP", FmtMonto(r.Value<string>("ImporteP")));
                    elRets.Add(elR);
                }
                if (elRets.HasElements) elImpP.Add(elRets);
            }

            if (impP["TrasladosP"] is JArray trasP && trasP.Count > 0)
            {
                var elTras = new XElement(NsPago + "TrasladosP");
                foreach (var t in trasP.OfType<JObject>())
                {
                    var elT = new XElement(NsPago + "TrasladoP");
                    AddAttr(elT, "BaseP",       FmtMonto(t.Value<string>("BaseP")));
                    AddAttr(elT, "ImpuestoP",   t.Value<string>("ImpuestoP") ?? "");
                    AddAttr(elT, "TipoFactorP", t.Value<string>("TipoFactorP") ?? "Tasa");
                    AddAttr(elT, "TasaOCuotaP", FmtDecimal(t.Value<string>("TasaOCuotaP"), 6));
                    AddAttr(elT, "ImporteP",    FmtMonto(t.Value<string>("ImporteP")));
                    elTras.Add(elT);
                }
                if (elTras.HasElements) elImpP.Add(elTras);
            }

            if (elImpP.HasElements) el.Add(elImpP);
        }

        return el;
    }

    private XElement BuildDoctoRelacionado(JObject d)
    {
        var el = new XElement(NsPago + "DoctoRelacionado");

        AddAttr(el, "IdDocumento", d.Value<string>("IdDocumento") ?? "");
        AddAttrIfPresent(el, "Serie", d.Value<string>("Serie"));
        AddAttrIfPresent(el, "Folio", d.Value<string>("Folio"));
        AddAttr(el, "MonedaDR", d.Value<string>("MonedaDR") ?? "MXN");

        var monedaDR = d.Value<string>("MonedaDR") ?? "MXN";
        // SAT: si MonedaDR = MonedaP, EquivalenciaDR debe ser exactamente "1"
        if (string.Equals(monedaDR, "MXN", StringComparison.OrdinalIgnoreCase))
            AddAttr(el, "EquivalenciaDR", "1");
        else
            AddAttrIfPresent(el, "EquivalenciaDR", FmtTipoCambio(d.Value<string>("EquivalenciaDR"), 10));

        AddAttr(el, "NumParcialidad", d.Value<string>("NumParcialidad") ?? "1");
        AddAttr(el, "ImpSaldoAnt",    FmtMonto(d.Value<string>("ImpSaldoAnt")));
        AddAttr(el, "ImpPagado",      FmtMonto(d.Value<string>("ImpPagado")));
        AddAttr(el, "ImpSaldoInsoluto", FmtMonto(d.Value<string>("ImpSaldoInsoluto")));
        AddAttr(el, "ObjetoImpDR", d.Value<string>("ObjetoImpDR") ?? "01");

        // ImpuestosDR
        if (d["ImpuestosDR"] is JObject impDR && impDR.HasValues)
        {
            var elImpDR = new XElement(NsPago + "ImpuestosDR");

            if (impDR["RetencionesDR"] is JArray retDR && retDR.Count > 0)
            {
                var elRets = new XElement(NsPago + "RetencionesDR");
                foreach (var r in retDR.OfType<JObject>())
                {
                    var elR = new XElement(NsPago + "RetencionDR");
                    AddAttr(elR, "BaseDR",       FmtMonto(r.Value<string>("BaseDR")));
                    AddAttr(elR, "ImpuestoDR",   r.Value<string>("ImpuestoDR") ?? "");
                    AddAttr(elR, "TipoFactorDR", r.Value<string>("TipoFactorDR") ?? "Tasa");
                    AddAttr(elR, "TasaOCuotaDR", FmtDecimal(r.Value<string>("TasaOCuotaDR"), 6));
                    AddAttr(elR, "ImporteDR",    FmtMonto(r.Value<string>("ImporteDR")));
                    elRets.Add(elR);
                }
                if (elRets.HasElements) elImpDR.Add(elRets);
            }

            // El mapper expone "TrasladoDR" (singular), pero el SAT pide "TrasladosDR" -> "TrasladoDR"
            var trasArr = impDR["TrasladoDR"] as JArray
                       ?? impDR["TrasladosDR"] as JArray;
            if (trasArr != null && trasArr.Count > 0)
            {
                var elTras = new XElement(NsPago + "TrasladosDR");
                foreach (var t in trasArr.OfType<JObject>())
                {
                    var elT = new XElement(NsPago + "TrasladoDR");
                    AddAttr(elT, "BaseDR",       FmtMonto(t.Value<string>("BaseDR")));
                    AddAttr(elT, "ImpuestoDR",   t.Value<string>("ImpuestoDR") ?? "");
                    AddAttr(elT, "TipoFactorDR", t.Value<string>("TipoFactorDR") ?? "Tasa");
                    var tipoFactor = t.Value<string>("TipoFactorDR") ?? "Tasa";
                    if (!string.Equals(tipoFactor, "Exento", StringComparison.OrdinalIgnoreCase))
                    {
                        AddAttr(elT, "TasaOCuotaDR", FmtDecimal(t.Value<string>("TasaOCuotaDR"), 6));
                        AddAttr(elT, "ImporteDR",    FmtMonto(t.Value<string>("ImporteDR")));
                    }
                    elTras.Add(elT);
                }
                if (elTras.HasElements) elImpDR.Add(elTras);
            }

            if (elImpDR.HasElements) el.Add(elImpDR);
        }

        return el;
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  COMPLEMENTO CARTA PORTE 3.1
    //  Ref XSD: http://www.sat.gob.mx/sitio_internet/cfd/CartaPorte/CartaPorte31.xsd
    //  Soporta: Autotransporte (traslado nacional)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Construye el nodo cartaporte31:CartaPorte con Ubicaciones, Mercancias
    /// (Autotransporte) y FiguraTransporte a partir de un JObject con la
    /// estructura equivalente al SDK de MultiFacturas.
    ///
    /// Estructura JSON esperada (estilo MF / SDK):
    /// {
    ///   "atrs": { "TranspInternac":"No", "IdCCP":"...", "TotalDistRec":"..." },
    ///   "Ubicacion": [
    ///     { "atrs":{ "TipoUbicacion":"Origen", ... }, "domicilio":{ "Calle":"..", ... } },
    ///     { "atrs":{ "TipoUbicacion":"Destino", ... }, "domicilio":{ ... } }
    ///   ],
    ///   "Mercancias": {
    ///     "atrs": { "PesoBrutoTotal":"...", "NumTotalMercancias":"...", "UnidadPeso":"KGM" },
    ///     "Mercancia": [
    ///       { "atrs":{ "BienesTransp":"...", "Descripcion":"...", ... } }
    ///     ],
    ///     "Autotransporte": {
    ///       "atrs": { "PermSCT":"...", "NumPermisoSCT":"..." },
    ///       "IdentificacionVehicular": { "ConfigVehicular":"...", ... },
    ///       "Seguros": { "AseguraRespCivil":"...", "PolizaRespCivil":"...", ... },
    ///       "Remolques": [ { "SubTipoRem":"...", "Placa":"..." } ]
    ///     }
    ///   },
    ///   "FiguraTransporte": {
    ///     "TiposFigura": [
    ///       { "atrs": { "TipoFigura":"01", "RFCFigura":"...", "NumLicencia":"...", "NombreFigura":"..." } }
    ///     ]
    ///   }
    /// }
    /// </summary>
    private XElement BuildCartaPorte31(JObject cp)
    {
        var elCP = new XElement(NsCartaPorte + "CartaPorte",
            new XAttribute("Version", "3.1"));

        // ── Atributos raíz ────────────────────────────────────────────────────
        var atrs = cp["atrs"] as JObject;
        if (atrs != null)
        {
            AddAttr(elCP, "TranspInternac", atrs.Value<string>("TranspInternac") ?? "No");
            AddAttrIfPresent(elCP, "EntradaSalidaMerc", atrs.Value<string>("EntradaSalidaMerc"));
            AddAttrIfPresent(elCP, "PaisOrigenDestino", atrs.Value<string>("PaisOrigenDestino"));
            AddAttrIfPresent(elCP, "ViaEntradaSalida", atrs.Value<string>("ViaEntradaSalida"));
            AddAttrIfPresent(elCP, "TotalDistRec", atrs.Value<string>("TotalDistRec"));
            AddAttrIfPresent(elCP, "IdCCP", atrs.Value<string>("IdCCP"));
        }
        else
        {
            AddAttr(elCP, "TranspInternac", "No");
        }

        // ── RegimenesAduaneros (opcional, para internacionales) ───────────────
        if (cp["RegimenesAduaneros"] is JArray regsAdu && regsAdu.Count > 0)
        {
            var elRegs = new XElement(NsCartaPorte + "RegimenesAduaneros");
            foreach (var ra in regsAdu.OfType<JObject>())
            {
                var elRa = new XElement(NsCartaPorte + "RegimenAduaneroCCP");
                AddAttrIfPresent(elRa, "RegimenAduanero", ra.Value<string>("RegimenAduanero"));
                elRegs.Add(elRa);
            }
            elCP.Add(elRegs);
        }

        // ── Ubicaciones ──────────────────────────────────────────────────────
        var elUbicaciones = new XElement(NsCartaPorte + "Ubicaciones");
        var ubicaciones = cp["Ubicacion"] as JArray
                       ?? cp["Ubicaciones"] as JArray;

        if (ubicaciones != null && ubicaciones.Count > 0)
        {
            // Ordenar: Origen primero, Destino después (como espera el XSD)
            var ubList = ubicaciones.OfType<JObject>().ToList();
            var origenes = ubList.Where(u =>
                string.Equals(GetAtrsValue(u, "TipoUbicacion"), "Origen", StringComparison.OrdinalIgnoreCase));
            var destinos = ubList.Where(u =>
                string.Equals(GetAtrsValue(u, "TipoUbicacion"), "Destino", StringComparison.OrdinalIgnoreCase));

            foreach (var u in origenes.Concat(destinos))
            {
                elUbicaciones.Add(BuildUbicacion(u));
            }
        }
        elCP.Add(elUbicaciones);

        // ── Mercancias ───────────────────────────────────────────────────────
        var mercObj = cp["Mercancias"] as JObject;
        if (mercObj != null)
        {
            elCP.Add(BuildMercancias(mercObj));
        }

        // ── FiguraTransporte ─────────────────────────────────────────────────
        var figObj = cp["FiguraTransporte"] as JObject;
        if (figObj != null)
        {
            elCP.Add(BuildFiguraTransporte(figObj));
        }

        return elCP;
    }

    /// <summary>
    /// Obtiene un valor de un sub-JObject "atrs" o directamente del nodo.
    /// Soporta la estructura { "atrs": { "key": "val" } } del SDK de MF.
    /// </summary>
    private static string? GetAtrsValue(JObject obj, string key)
    {
        // Primero buscar en sub-nodo "atrs" (formato SDK MF)
        if (obj["atrs"] is JObject a)
        {
            var v = a.Value<string>(key);
            if (v != null) return v;
        }
        // Fallback: atributo directo (formato JSON plano)
        return obj.Value<string>(key);
    }

    private XElement BuildUbicacion(JObject u)
    {
        var el = new XElement(NsCartaPorte + "Ubicacion");

        var atrs = u["atrs"] as JObject ?? u;

        AddAttr(el, "TipoUbicacion", atrs.Value<string>("TipoUbicacion") ?? "");
        AddAttrIfPresent(el, "IDUbicacion", atrs.Value<string>("IDUbicacion"));
        AddAttr(el, "RFCRemitenteDestinatario", atrs.Value<string>("RFCRemitenteDestinatario") ?? "");
        AddAttrIfPresent(el, "NombreRemitenteDestinatario", atrs.Value<string>("NombreRemitenteDestinatario"));
        AddAttrIfPresent(el, "NumRegIdTrib", atrs.Value<string>("NumRegIdTrib"));
        AddAttrIfPresent(el, "ResidenciaFiscal", atrs.Value<string>("ResidenciaFiscal"));
        AddAttrIfPresent(el, "NumEstacion", atrs.Value<string>("NumEstacion"));
        AddAttrIfPresent(el, "NombreEstacion", atrs.Value<string>("NombreEstacion"));
        AddAttrIfPresent(el, "NavegacionTrafico", atrs.Value<string>("NavegacionTrafico"));
        AddAttr(el, "FechaHoraSalidaLlegada", FechaIso(atrs, "FechaHoraSalidaLlegada"));
        AddAttrIfPresent(el, "TipoEstacion", atrs.Value<string>("TipoEstacion"));
        AddAttrIfPresent(el, "DistanciaRecorrida", atrs.Value<string>("DistanciaRecorrida"));

        // Domicilio
        var dom = u["domicilio"] as JObject ?? u["Domicilio"] as JObject;
        if (dom != null)
        {
            var elDom = new XElement(NsCartaPorte + "Domicilio");
            AddAttrIfPresent(elDom, "Calle", dom.Value<string>("Calle"));
            AddAttrIfPresent(elDom, "NumeroExterior", dom.Value<string>("NumeroExterior"));
            AddAttrIfPresent(elDom, "NumeroInterior", dom.Value<string>("NumeroInterior"));
            AddAttrIfPresent(elDom, "Colonia", dom.Value<string>("Colonia"));
            AddAttrIfPresent(elDom, "Localidad", dom.Value<string>("Localidad"));
            AddAttrIfPresent(elDom, "Referencia", dom.Value<string>("Referencia"));
            AddAttrIfPresent(elDom, "Municipio", dom.Value<string>("Municipio"));
            AddAttr(elDom, "Estado", dom.Value<string>("Estado") ?? "");
            AddAttr(elDom, "Pais", dom.Value<string>("Pais") ?? "MEX");
            AddAttr(elDom, "CodigoPostal", dom.Value<string>("CodigoPostal") ?? "");
            el.Add(elDom);
        }

        return el;
    }

    private XElement BuildMercancias(JObject mercObj)
    {
        var el = new XElement(NsCartaPorte + "Mercancias");

        // Atributos de Mercancias
        var atrs = mercObj["atrs"] as JObject ?? mercObj;
        AddAttr(el, "PesoBrutoTotal", atrs.Value<string>("PesoBrutoTotal") ?? "0");
        AddAttr(el, "UnidadPeso", atrs.Value<string>("UnidadPeso") ?? "KGM");
        AddAttr(el, "NumTotalMercancias", atrs.Value<string>("NumTotalMercancias") ?? "0");
        AddAttrIfPresent(el, "CargoPorTasacion", atrs.Value<string>("CargoPorTasacion"));
        AddAttrIfPresent(el, "LogisticaInversaReworWorReworking", atrs.Value<string>("LogisticaInversaReworWorReworking"));

        // Mercancia (items)
        var mercancias = mercObj["Mercancia"] as JArray
                      ?? mercObj["mercancias"] as JArray;

        // Si viene como objetos indexados ("0", "1", ...) del SDK MF
        if (mercancias == null)
        {
            mercancias = new JArray();
            for (int i = 0; ; i++)
            {
                var item = mercObj[i.ToString()] as JObject;
                if (item == null) break;
                mercancias.Add(item);
            }
        }

        foreach (var m in mercancias.OfType<JObject>())
        {
            el.Add(BuildMercancia(m));
        }

        // ── Autotransporte ───────────────────────────────────────────────────
        var autoObj = mercObj["Autotransporte"] as JObject;
        // También buscar dentro de la primera mercancía (formato SDK MF)
        if (autoObj == null && mercancias.Count > 0)
        {
            autoObj = mercancias[0]?["Autotransporte"] as JObject;
        }
        if (autoObj != null)
        {
            el.Add(BuildAutotransporte(autoObj));
        }

        // ── TransporteMaritimo (futuro) ──────────────────────────────────────
        // ── TransporteAereo (futuro) ─────────────────────────────────────────
        // ── TransporteFerroviario (futuro) ───────────────────────────────────

        return el;
    }

    private XElement BuildMercancia(JObject m)
    {
        var el = new XElement(NsCartaPorte + "Mercancia");

        // Los atributos pueden venir dentro de "Mercancia" > "atrs" (formato SDK MF)
        // o como { "atrs": { ... } } directamente
        var innerMerc = m["Mercancia"] as JObject;
        var atrs = innerMerc != null
            ? (innerMerc["atrs"] as JObject ?? innerMerc)
            : (m["atrs"] as JObject ?? m);

        AddAttr(el, "BienesTransp", atrs.Value<string>("BienesTransp") ?? "");
        AddAttrIfPresent(el, "ClaveSTCC", atrs.Value<string>("ClaveSTCC"));
        AddAttr(el, "Descripcion", atrs.Value<string>("Descripcion") ?? "");
        AddAttr(el, "Cantidad", FmtDecimal(atrs.Value<string>("Cantidad"), 6));
        AddAttr(el, "ClaveUnidad", atrs.Value<string>("ClaveUnidad") ?? "");
        AddAttrIfPresent(el, "Unidad", atrs.Value<string>("Unidad"));
        AddAttrIfPresent(el, "Dimensiones", atrs.Value<string>("Dimensiones"));
        AddAttrIfPresent(el, "MaterialPeligroso", atrs.Value<string>("MaterialPeligroso"));
        AddAttrIfPresent(el, "CveMaterialPeligroso", atrs.Value<string>("CveMaterialPeligroso"));
        AddAttrIfPresent(el, "Embalaje", atrs.Value<string>("Embalaje"));
        AddAttrIfPresent(el, "DescripEmbalaje", atrs.Value<string>("DescripEmbalaje"));
        AddAttr(el, "PesoEnKg", FmtDecimal(atrs.Value<string>("PesoEnKg") ?? atrs.Value<string>("PesoKg"), 3));
        AddAttrIfPresent(el, "ValorMercancia", atrs.Value<string>("ValorMercancia"));
        AddAttrIfPresent(el, "Moneda", atrs.Value<string>("Moneda"));
        AddAttrIfPresent(el, "FraccionArancelaria", atrs.Value<string>("FraccionArancelaria"));
        AddAttrIfPresent(el, "UUIDComercioExt", atrs.Value<string>("UUIDComercioExt"));
        AddAttrIfPresent(el, "TipoMateria", atrs.Value<string>("TipoMateria"));
        AddAttrIfPresent(el, "DescripcionMateria", atrs.Value<string>("DescripcionMateria"));

        // ── DocumentacionAduanera ────────────────────────────────────────────
        var srcDoc = innerMerc ?? m;
        if (srcDoc["DocumentacionAduanera"] is JArray docs)
        {
            foreach (var d in docs.OfType<JObject>())
            {
                var elDoc = new XElement(NsCartaPorte + "DocumentacionAduanera");
                CopyAttrsFromObject(elDoc, d,
                    "TipoDocumento", "NumPedimento", "IdentDocAduanero",
                    "RFCImpo", "FechaExpedicion");
                el.Add(elDoc);
            }
        }

        // ── GuiasIdentificacion ──────────────────────────────────────────────
        if (srcDoc["GuiasIdentificacion"] is JArray guias)
        {
            foreach (var g in guias.OfType<JObject>())
            {
                var elGuia = new XElement(NsCartaPorte + "GuiasIdentificacion");
                CopyAttrsFromObject(elGuia, g,
                    "NumeroGuiaIdentificacion", "DescripGuiaIdentificacion", "PesoGuiaIdentificacion");
                el.Add(elGuia);
            }
        }

        // ── CantidadTransporta ───────────────────────────────────────────────
        var ctArr = srcDoc["CantidadTransporta"] as JArray;
        if (ctArr != null)
        {
            foreach (var ct in ctArr.OfType<JObject>())
            {
                var elCT = new XElement(NsCartaPorte + "CantidadTransporta");
                AddAttr(elCT, "Cantidad", FmtDecimal(ct.Value<string>("Cantidad"), 6));
                AddAttrIfPresent(elCT, "IDOrigen", ct.Value<string>("IDOrigen"));
                AddAttrIfPresent(elCT, "IDDestino", ct.Value<string>("IDDestino"));
                AddAttrIfPresent(elCT, "CvesTransporte", ct.Value<string>("CvesTransporte"));
                el.Add(elCT);
            }
        }

        // ── DetalleMercancia ─────────────────────────────────────────────────
        if (srcDoc["DetalleMercancia"] is JObject detM)
        {
            var elDet = new XElement(NsCartaPorte + "DetalleMercancia");
            CopyAttrsFromObject(elDet, detM,
                "UnidadPesoMerc", "PesoBruto", "PesoNeto", "PesoTara",
                "NumPiezas");
            el.Add(elDet);
        }

        return el;
    }

    private XElement BuildAutotransporte(JObject auto)
    {
        var el = new XElement(NsCartaPorte + "Autotransporte");

        var atrs = auto["atrs"] as JObject ?? auto;
        AddAttr(el, "PermSCT", atrs.Value<string>("PermSCT") ?? "");
        AddAttr(el, "NumPermisoSCT", atrs.Value<string>("NumPermisoSCT") ?? "");

        // IdentificacionVehicular
        var idVeh = auto["IdentificacionVehicular"] as JObject;
        if (idVeh != null)
        {
            var elIdVeh = new XElement(NsCartaPorte + "IdentificacionVehicular");
            AddAttr(elIdVeh, "ConfigVehicular", idVeh.Value<string>("ConfigVehicular") ?? "");
            AddAttr(elIdVeh, "PesoBrutoVehicular", FmtDecimal(idVeh.Value<string>("PesoBrutoVehicular"), 2));
            AddAttr(elIdVeh, "PlacaVM", idVeh.Value<string>("PlacaVM") ?? "");
            AddAttr(elIdVeh, "AnioModeloVM", idVeh.Value<string>("AnioModeloVM") ?? "");
            el.Add(elIdVeh);
        }

        // Seguros
        var seguros = auto["Seguros"] as JObject;
        if (seguros != null)
        {
            var elSeg = new XElement(NsCartaPorte + "Seguros");
            AddAttr(elSeg, "AseguraRespCivil", seguros.Value<string>("AseguraRespCivil") ?? "");
            AddAttr(elSeg, "PolizaRespCivil", seguros.Value<string>("PolizaRespCivil") ?? "");
            AddAttrIfPresent(elSeg, "AseguraMedAmbiente", seguros.Value<string>("AseguraMedAmbiente"));
            AddAttrIfPresent(elSeg, "PolizaMedAmbiente", seguros.Value<string>("PolizaMedAmbiente"));
            AddAttrIfPresent(elSeg, "AseguraCarga", seguros.Value<string>("AseguraCarga"));
            AddAttrIfPresent(elSeg, "PolizaCarga", seguros.Value<string>("PolizaCarga"));
            AddAttrIfPresent(elSeg, "PrimaSeguro", seguros.Value<string>("PrimaSeguro"));
            el.Add(elSeg);
        }

        // Remolques (máximo 2)
        var remolques = auto["Remolques"] as JArray;
        if (remolques != null && remolques.Count > 0)
        {
            var elRems = new XElement(NsCartaPorte + "Remolques");
            foreach (var r in remolques.OfType<JObject>().Take(2))
            {
                var elR = new XElement(NsCartaPorte + "Remolque");
                AddAttr(elR, "SubTipoRem", r.Value<string>("SubTipoRem") ?? "");
                AddAttr(elR, "Placa", r.Value<string>("Placa") ?? "");
                elRems.Add(elR);
            }
            el.Add(elRems);
        }

        return el;
    }

    private XElement BuildFiguraTransporte(JObject fig)
    {
        var el = new XElement(NsCartaPorte + "FiguraTransporte");

        var tiposFigura = fig["TiposFigura"] as JArray;

        // Formato SDK MF: TiposFigura es JObject con índices "0", "1", ...
        if (tiposFigura == null && fig["TiposFigura"] is JObject tfObj)
        {
            tiposFigura = new JArray();
            for (int i = 0; ; i++)
            {
                var item = tfObj[i.ToString()] as JObject;
                if (item == null) break;
                tiposFigura.Add(item);
            }
        }

        if (tiposFigura != null)
        {
            foreach (var tf in tiposFigura.OfType<JObject>())
            {
                var elTF = new XElement(NsCartaPorte + "TiposFigura");

                var atrs = tf["atrs"] as JObject ?? tf;
                AddAttr(elTF, "TipoFigura", atrs.Value<string>("TipoFigura") ?? "");
                AddAttrIfPresent(elTF, "RFCFigura", atrs.Value<string>("RFCFigura"));
                AddAttrIfPresent(elTF, "NumLicencia", atrs.Value<string>("NumLicencia"));
                AddAttrIfPresent(elTF, "NombreFigura", atrs.Value<string>("NombreFigura"));
                AddAttrIfPresent(elTF, "NumRegIdTribFigura", atrs.Value<string>("NumRegIdTribFigura"));
                AddAttrIfPresent(elTF, "ResidenciaFiscalFigura", atrs.Value<string>("ResidenciaFiscalFigura"));

                // PartesTransporte (si aplica, ej. operador logístico)
                if (tf["PartesTransporte"] is JArray partes)
                {
                    foreach (var pt in partes.OfType<JObject>())
                    {
                        var elPT = new XElement(NsCartaPorte + "PartesTransporte");
                        CopyAttrsFromObject(elPT, pt, "ParteTransporte");
                        elPT.Add(BuildDomicilioFigura(pt));
                        elTF.Add(elPT);
                    }
                }

                // Domicilio de la figura (opcional)
                var domFig = tf["domicilio"] as JObject ?? tf["Domicilio"] as JObject;
                if (domFig != null)
                {
                    elTF.Add(BuildDomicilioFigura(domFig));
                }

                el.Add(elTF);
            }
        }

        return el;
    }

    private XElement BuildDomicilioFigura(JObject dom)
    {
        var elDom = new XElement(NsCartaPorte + "Domicilio");
        AddAttrIfPresent(elDom, "Calle", dom.Value<string>("Calle"));
        AddAttrIfPresent(elDom, "NumeroExterior", dom.Value<string>("NumeroExterior"));
        AddAttrIfPresent(elDom, "NumeroInterior", dom.Value<string>("NumeroInterior"));
        AddAttrIfPresent(elDom, "Colonia", dom.Value<string>("Colonia"));
        AddAttrIfPresent(elDom, "Localidad", dom.Value<string>("Localidad"));
        AddAttrIfPresent(elDom, "Referencia", dom.Value<string>("Referencia"));
        AddAttrIfPresent(elDom, "Municipio", dom.Value<string>("Municipio"));
        AddAttr(elDom, "Estado", dom.Value<string>("Estado") ?? "");
        AddAttr(elDom, "Pais", dom.Value<string>("Pais") ?? "MEX");
        AddAttr(elDom, "CodigoPostal", dom.Value<string>("CodigoPostal") ?? "");
        return elDom;
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Helpers de certificado
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// El SAT espera NoCertificado como exactamente 20 dígitos. Algunos certs en BD
    /// quedaron guardados con el SerialNumber en hexadecimal (cada par hex = un byte
    /// ASCII de un dígito). Esta función detecta ese caso y lo decodifica.
    /// </summary>
    private static string NormalizarNoCertificado(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();

        // Caso A — ya viene en formato correcto: 20 dígitos
        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d{20}$"))
            return s;

        // Caso B — viene como hex de bytes ASCII (longitud par y solo hex)
        if (s.Length >= 40 && s.Length % 2 == 0 &&
            System.Text.RegularExpressions.Regex.IsMatch(s, @"^[0-9A-Fa-f]+$"))
        {
            try
            {
                var bytes = new byte[s.Length / 2];
                for (int i = 0; i < bytes.Length; i++)
                    bytes[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);

                var ascii = System.Text.Encoding.ASCII.GetString(bytes);
                var soloDigitos = new string(ascii.Where(char.IsDigit).ToArray());

                if (soloDigitos.Length == 20) return soloDigitos;
                if (soloDigitos.Length > 20) return soloDigitos[^20..];
                if (soloDigitos.Length > 0)  return soloDigitos.PadLeft(20, '0');
            }
            catch { /* cae al fallback */ }
        }

        // Caso C — algo inesperado: devolver tal cual (que truene el PAC con info)
        return s;
    }

    private static string ResolveCerPemPath(Certificado cert)
    {
        // Preferir cer_pem_path si está configurado
        if (!string.IsNullOrWhiteSpace(cert.CerPemPath) && File.Exists(cert.CerPemPath))
            return cert.CerPemPath!;

        // Convención del proyecto: junto al .cer existe el .cer.pem
        if (!string.IsNullOrWhiteSpace(cert.CerPath))
        {
            var sibling = cert.CerPath + ".pem"; // /path/cert.cer  ->  /path/cert.cer.pem
            if (File.Exists(sibling)) return sibling;

            // Otro intento: reemplazando extensión
            var dir = Path.GetDirectoryName(cert.CerPath);
            var fn  = Path.GetFileNameWithoutExtension(cert.CerPath);
            if (!string.IsNullOrWhiteSpace(dir) && !string.IsNullOrWhiteSpace(fn))
            {
                var alt = Path.Combine(dir!, fn + ".pem");
                if (File.Exists(alt)) return alt;
            }
        }

        throw new InvalidOperationException(
            "No se encontró el archivo .cer.pem del certificado. " +
            "Configura cer_pem_path o asegúrate que exista <cer_path>.pem.");
    }

    /// <summary>
    /// Lee el .cer.pem y devuelve la cadena base64 SIN headers BEGIN/END ni saltos de línea.
    /// </summary>
    private static string LeerCertificadoEnBase64(string pemPath)
    {
        var contenido = File.ReadAllText(pemPath);

        // Si ya viene en PEM (con headers)
        if (contenido.Contains("BEGIN CERTIFICATE", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new StringBuilder(contenido.Length);
            foreach (var line in contenido.Split('\n'))
            {
                var t = line.Trim();
                if (string.IsNullOrEmpty(t)) continue;
                if (t.StartsWith("-----")) continue;
                sb.Append(t);
            }
            return sb.ToString();
        }

        // Si el archivo es base64 puro (sin headers) lo devolvemos limpio
        return new string(contenido.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Helpers de fecha / formato
    // ─────────────────────────────────────────────────────────────────────────
    /// <summary>
    /// Hora actual del centro de México, sin depender de la zona horaria del servidor
    /// (si el servidor está en UTC, DateTime.Now queda 6 h adelante y el PAC rechaza la fecha).
    /// </summary>
    private static DateTime AhoraMexico()
    {
        foreach (var id in new[] { "America/Mexico_City", "Central Standard Time (Mexico)" })
        {
            try { return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(id)); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return DateTime.UtcNow.AddHours(-6); // CDMX: UTC-6 fijo desde 2022 (sin horario de verano)
    }

    private static readonly string[] FormatosFecha =
    {
        "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm",
        "yyyy-MM-dd HH:mm:ss",   "yyyy-MM-dd HH:mm:ss.FFFFFFF",   "yyyy-MM-dd HH:mm",
        "dd/MM/yyyy HH:mm:ss",   "dd/MM/yyyy H:mm:ss",            "dd/MM/yyyy HH:mm",
        "dd/MM/yyyy hh:mm:ss tt","dd/MM/yyyy h:mm:ss tt",         "dd/MM/yyyy",
        "yyyy-MM-dd"
    };

    /// <summary>
    /// Devuelve la fecha del comprobante en formato t_FechaH (yyyy-MM-ddTHH:mm:ss).
    /// - "AUTO" o vacío: hora actual del centro de México.
    /// - Token fecha (JObject.Parse convierte los ISO a DateTime): se formatea directo.
    /// - Texto: se aceptan ISO y dd/MM/yyyy (incluye "p. m." / "a. m." de es-MX).
    /// </summary>
    private static string ResolverFecha(JToken? tok)
    {
        if (tok != null && tok.Type == JTokenType.Date)
        {
            var v = ((JValue)tok).Value;
            var dt0 = v is DateTimeOffset dto ? dto.DateTime : (DateTime)v!;
            return dt0.ToString("yyyy-MM-dd'T'HH:mm:ss", Inv);
        }

        var fechaIni = tok == null || tok.Type == JTokenType.Null ? null : tok.ToString().Trim();

        if (string.IsNullOrWhiteSpace(fechaIni) ||
            string.Equals(fechaIni, "AUTO", StringComparison.OrdinalIgnoreCase))
        {
            return AhoraMexico().ToString("yyyy-MM-dd'T'HH:mm:ss", Inv);
        }

        // Normalizar "p. m." / "a. m." (es-MX) a PM / AM
        var norm = fechaIni
            .Replace("p. m.", "PM", StringComparison.OrdinalIgnoreCase)
            .Replace("a. m.", "AM", StringComparison.OrdinalIgnoreCase)
            .Replace("p.m.",  "PM", StringComparison.OrdinalIgnoreCase)
            .Replace("a.m.",  "AM", StringComparison.OrdinalIgnoreCase)
            .Replace('\u00A0', ' ').Replace('\u202F', ' ');

        if (DateTime.TryParseExact(norm, FormatosFecha, Inv, DateTimeStyles.AllowWhiteSpaces, out var dt))
            return dt.ToString("yyyy-MM-dd'T'HH:mm:ss", Inv);

        throw new ArgumentException(
            $"fecha_expedicion '{fechaIni}' no tiene un formato válido. Use AUTO o yyyy-MM-ddTHH:mm:ss.");
    }

    private static string FmtMonto(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "0.00";
        if (decimal.TryParse(raw, NumberStyles.Any, Inv, out var d))
            return Math.Round(d, 2, MidpointRounding.AwayFromZero).ToString("F2", Inv);
        return raw!;
    }

    /// <summary>Como FmtDecimal, pero un valor igual a 1 se emite como "1" (sin punto), como exige el SAT.</summary>
    private static string FmtTipoCambio(string? raw, int decimales)
    {
        if (decimal.TryParse(raw, NumberStyles.Any, Inv, out var d) && d == 1m) return "1";
        return FmtDecimal(raw, decimales);
    }

    private static string FmtDecimal(string? raw, int decimales)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "0";
        if (decimal.TryParse(raw, NumberStyles.Any, Inv, out var d))
            return Math.Round(d, decimales, MidpointRounding.AwayFromZero)
                       .ToString("F" + decimales, Inv);
        return raw!;
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Helpers XML
    // ─────────────────────────────────────────────────────────────────────────
    /// <summary>
    /// Lee una fecha del JSON y la devuelve como t_FechaH del SAT (yyyy-MM-ddTHH:mm:ss).
    /// JObject.Parse convierte por defecto los textos ISO a DateTime, y Value&lt;string&gt;
    /// los regresaria como "MM/dd/yyyy HH:mm:ss" (cultura invariante), que el SAT rechaza.
    /// </summary>
    private static string FechaIso(JObject o, string key)
    {
        var t = o[key];
        if (t == null || t.Type == JTokenType.Null) return "";
        if (t.Type == JTokenType.Date)
        {
            var v = ((JValue)t).Value;
            if (v is DateTimeOffset dto) return dto.DateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", Inv);
            return ((DateTime)v!).ToString("yyyy-MM-dd'T'HH:mm:ss", Inv);
        }
        return t.ToString();
    }

    private static void AddAttr(XElement el, string name, string value)
        => el.Add(new XAttribute(name, value ?? ""));

    private static void AddAttrIfPresent(XElement el, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            el.Add(new XAttribute(name, value!));
    }

    private static void CopyAttrsFromObject(XElement el, JObject o, params string[] keys)
    {
        foreach (var k in keys)
        {
            var v = o.Value<string>(k);
            if (!string.IsNullOrWhiteSpace(v))
                el.Add(new XAttribute(k, v!));
        }
    }

    private static void CopyMontoAttr(XElement el, JObject o, string keyJson, string? attrNameOverride = null)
    {
        var v = o.Value<string>(keyJson);
        if (string.IsNullOrWhiteSpace(v)) return;
        var attrName = attrNameOverride ?? keyJson;
        if (el.Attribute(attrName) != null) return; // no pisar
        el.Add(new XAttribute(attrName, FmtMonto(v)));
    }

    private static string SerializeUtf8(XDocument doc)
    {
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = false,
            Encoding = new UTF8Encoding(false),
            Indent = false
        };

        using var ms = new MemoryStream();
        using (var xw = XmlWriter.Create(ms, settings))
            doc.Save(xw);

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

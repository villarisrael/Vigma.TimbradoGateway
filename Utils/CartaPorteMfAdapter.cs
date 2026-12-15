using Newtonsoft.Json.Linq;

namespace Vigma.TimbradoGateway.Utils;

/// <summary>
/// Convierte el complemento Carta Porte que mandan los clientes en formato "plano"
/// (atributos directos, "Ubicaciones", "Domicilio", "Mercancia": [..]) al formato que
/// espera la API JSON de MultiFacturas, donde los atributos de cada nodo van en "atrs":
///
///   cartaporte31: { atrs:{IdCCP,...}, Ubicacion:[{atrs:{...}, domicilio:{...}}],
///                   Mercancias:{ atrs:{...},
///                                "0":{ Mercancia:{atrs:{...}, CantidadTransporta:[..]},
///                                      Autotransporte:{atrs:{PermSCT,NumPermisoSCT},
///                                                      IdentificacionVehicular:{..}, Seguros:{..}, Remolque:[..]} },
///                                "1":{ Mercancia:{...} } ... },
///                   FiguraTransporte:{ TiposFigura:[{atrs:{...}, ...}] } }
///
/// Si el JSON ya viene en formato MF (cartaporte31.atrs existe) no se modifica.
/// Con el formato plano MF no puede armar el complemento y responde vacío.
/// </summary>
public static class CartaPorteMfAdapter
{
    private static readonly string[] Claves = { "cartaporte31", "cartaporte30" };

    /// <returns>true si se convirtió algún complemento.</returns>
    public static bool Adaptar(JObject root)
    {
        var convertido = false;
        foreach (var clave in Claves)
        {
            if (root[clave] is not JObject cp) continue;
            if (cp["atrs"] != null) continue; // ya viene en formato MF

            root[clave] = ConvertirCartaPorte(cp);
            convertido = true;
        }
        return convertido;
    }

    private static JObject ConvertirCartaPorte(JObject cp)
    {
        var res = new JObject { ["atrs"] = Escalares(cp) };

        // Ubicaciones -> Ubicacion[]
        var ubicaciones = Get(cp, "Ubicaciones") ?? Get(cp, "Ubicacion");
        if (ubicaciones != null)
        {
            var arr = new JArray();
            foreach (var u in ComoLista(ubicaciones))
            {
                var nu = new JObject { ["atrs"] = Escalares(u) };
                var dom = Get(u, "Domicilio") ?? Get(u, "domicilio");
                if (dom != null) nu["domicilio"] = dom.DeepClone();
                arr.Add(nu);
            }
            res["Ubicacion"] = arr;
        }

        // Mercancias
        if (Get(cp, "Mercancias") is JObject merc)
            res["Mercancias"] = ConvertirMercancias(merc);

        // FiguraTransporte
        if (Get(cp, "FiguraTransporte") is JObject fig)
        {
            var nf = new JObject();
            var tipos = Get(fig, "TiposFigura");
            if (tipos != null)
            {
                var arr = new JArray();
                foreach (var t in ComoLista(tipos))
                {
                    var nt = new JObject { ["atrs"] = Escalares(t) };
                    CopiarNoEscalares(t, nt, renombrar: n => n == "Domicilio" ? "domicilio" : n);
                    arr.Add(nt);
                }
                nf["TiposFigura"] = arr;
            }
            res["FiguraTransporte"] = nf;
        }

        // Cualquier otro nodo compuesto que no conocemos se pasa tal cual
        foreach (var p in cp.Properties())
        {
            if (p.Value is JValue) continue;
            if (p.Name is "Ubicaciones" or "Ubicacion" or "Mercancias" or "FiguraTransporte") continue;
            res[p.Name] = p.Value.DeepClone();
        }

        return res;
    }

    private static JObject ConvertirMercancias(JObject merc)
    {
        var res = new JObject { ["atrs"] = Escalares(merc) };

        var lista = Get(merc, "Mercancia") is JToken m ? ComoLista(m) : new List<JObject>();
        var idx = 0;
        foreach (var item in lista)
        {
            var nm = new JObject { ["atrs"] = Escalares(item) };
            CopiarNoEscalares(item, nm);
            res[idx.ToString()] = new JObject { ["Mercancia"] = nm };
            idx++;
        }
        if (idx == 0) res["0"] = new JObject();

        // Autotransporte va dentro del índice "0" (igual que el ejemplo de MF)
        if (Get(merc, "Autotransporte") is JObject auto)
        {
            var na = new JObject
            {
                ["atrs"] = Escalares(auto)
            };
            foreach (var p in auto.Properties())
            {
                if (p.Value is JValue) continue;
                var nombre = p.Name == "Remolques" ? "Remolque" : p.Name;
                var valor = p.Value;
                // "Remolques": { "Remolque": [..] }  ->  "Remolque": [..]
                if (p.Name == "Remolques" && valor is JObject ro && Get(ro, "Remolque") is JToken inner)
                    valor = inner;
                if (nombre == "Remolque" && valor is JObject single)
                    valor = new JArray(single);
                na[nombre] = valor.DeepClone();
            }
            ((JObject)res["0"]!)["Autotransporte"] = na;
        }

        // Otros transportes / nodos compuestos se pasan tal cual
        foreach (var p in merc.Properties())
        {
            if (p.Value is JValue) continue;
            if (p.Name is "Mercancia" or "Autotransporte") continue;
            res[p.Name] = p.Value.DeepClone();
        }

        return res;
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static JObject Escalares(JObject o)
    {
        var a = new JObject();
        foreach (var p in o.Properties())
            if (p.Value is JValue v && v.Type != JTokenType.Null)
                a[p.Name] = v.DeepClone();
        return a;
    }

    private static void CopiarNoEscalares(JObject origen, JObject destino, Func<string, string>? renombrar = null)
    {
        foreach (var p in origen.Properties())
        {
            if (p.Value is JValue) continue;
            destino[renombrar?.Invoke(p.Name) ?? p.Name] = p.Value.DeepClone();
        }
    }

    private static List<JObject> ComoLista(JToken t) => t switch
    {
        JArray a  => a.OfType<JObject>().ToList(),
        JObject o => new List<JObject> { o },
        _         => new List<JObject>()
    };

    private static JToken? Get(JObject o, string name)
        => o.GetValue(name, StringComparison.OrdinalIgnoreCase);
}

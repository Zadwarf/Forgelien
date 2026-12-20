using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Connector.Core.Configuration;

namespace Connector.BackOffice;

/// <summary>Un réglage affiché à l'écran : chemin pointé (ex. « B2B.ImportUnpaid »), valeur en texte, et s'il faut le masquer.</summary>
public sealed record SettingItem(string Key, string Value, bool IsSecret);

/// <summary>Une liaison moyen de paiement boutique → mode de règlement Sage.</summary>
public sealed record PaymentLink(string Shop, string SageMode);

/// <summary>Options de publication des articles modifiables depuis la mise en service.</summary>
public sealed record ArticleOptions(bool PublishVariants, int CatTarif, bool UnpublishRemoved, string ExcludedRefs);

/// <summary>
/// Édition de Config.json pour l'interface d'administration. Travaille sur le JSON lui-même (les réglages propres aux plugins
/// sont conservés tels quels) ; rien n'est écrit sans que la configuration complète soit valide ; une copie .bak du fichier
/// précédent est conservée. Les commentaires du fichier ne sont pas conservés.
/// </summary>
public sealed class ConfigEditor
{
    public const string Referential = "Referential";
    public const string Shop = "Shop";
    public const string Orders = "Orders";

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly string[] SecretWords = { "password", "secret", "token", "apikey", "api_key", "key", "pwd" };

    private JsonObject _root;

    public string Path { get; }

    private ConfigEditor(string path, JsonObject root)
    {
        Path = path;
        _root = root;
    }

    public static ConfigEditor Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Fichier de configuration introuvable : {path}");
        var node = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        }) as JsonObject ?? throw new InvalidDataException("Configuration vide ou invalide.");
        return new ConfigEditor(path, node);
    }

    /// <summary>Configuration vierge (aucune société) : point de départ d'une mise en service. N'écrase jamais un fichier existant.</summary>
    public static void CreateEmpty(string path)
    {
        if (File.Exists(path)) return;
        var root = new JsonObject
        {
            ["StoreDirectory"] = "data",
            ["License"] = new JsonObject { ["Path"] = "License.lic" },
            ["Companies"] = new JsonArray()
        };
        File.WriteAllText(path, root.ToJsonString(WriteOptions));
    }

    public IReadOnlyList<string> CompanyNames =>
        Companies().Select(c => c["Name"]?.GetValue<string>() ?? "").Where(n => n != "").ToList();

    private static bool IsSqlWithPassword(string name, string text) =>
        name.Equals("SqlConnectionString", StringComparison.OrdinalIgnoreCase)
        && (text.Contains("Password=", StringComparison.OrdinalIgnoreCase) || text.Contains("PWD=", StringComparison.OrdinalIgnoreCase));

    public static bool LooksSecret(string key)
    {
        var last = key.Split('.')[^1].ToLowerInvariant();
        return SecretWords.Any(w => last.Contains(w)) && !last.EndsWith("metakey") && !last.EndsWith("metafield");
    }

    // ---- Lecture ---------------------------------------------------------------------------------

    /// <summary>Type du plugin (Referential.Type ou Shop.Type), ou null.</summary>
    public string? GetPluginType(string company, string section) =>
        (Company(company)[section] as JsonObject)?["Type"]?.GetValue<string>();

    public void SetType(string company, string section, string type)
    {
        if (section is not (Referential or Shop)) throw new ArgumentException("Seuls Referential et Shop ont un type.");
        Section(company, section, create: true)["Type"] = type.Trim();
    }

    /// <summary>
    /// Réglages d'une section à plat. Referential et Shop : le contenu de Settings. Orders : tous les réglages de commandes,
    /// valeurs par défaut comprises (un réglage absent du fichier s'affiche avec sa valeur par défaut). Les tableaux ne sont pas listés.
    /// </summary>
    public IReadOnlyList<SettingItem> GetSettings(string company, string section)
    {
        var flat = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (section == Orders)
        {
            var defaults = JsonSerializer.SerializeToNode(new OrderFlowConfig()) as JsonObject;
            if (defaults is not null) Flatten(defaults, "", flat);
        }
        Flatten(Target(company, section, create: false), "", flat);
        // Secrets chiffrés : affichés en clair à l'écran (masqués par défaut), illisibles s'ils viennent d'un autre poste.
        return flat.Select(kv => new SettingItem(kv.Key,
            Secret.IsProtected(kv.Value) ? Secret.TryReveal(kv.Value) ?? "" : kv.Value,
            LooksSecret(kv.Key) || Secret.IsProtected(kv.Value))).ToList();
    }

    public IReadOnlyList<PaymentLink> GetPaymentLinks(string company)
    {
        var mappings = (Company(company)[Orders] as JsonObject)?["Payments"]?["Mappings"] as JsonArray;
        if (mappings is null) return Array.Empty<PaymentLink>();
        return mappings.OfType<JsonObject>()
            .Select(m => new PaymentLink(m["Shop"]?.GetValue<string>() ?? "", m["SageMode"]?.GetValue<string>() ?? ""))
            .ToList();
    }

    // ---- Modification ----------------------------------------------------------------------------

    /// <summary>Modifie un réglage (chemin pointé). Le type JSON de l'ancienne valeur est conservé (booléen, nombre, texte).</summary>
    public void SetSetting(string company, string section, string key, string text)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Nom de réglage vide.");
        var target = Target(company, section, create: true);
        var parts = key.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var node = target;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (node[parts[i]] is not JsonObject child)
            {
                child = new JsonObject();
                node[parts[i]] = child;
            }
            node = child;
        }

        var name = parts[^1];
        var existing = node[name];
        // Secrets : enregistrés chiffrés pour ce poste (DPAPI), jamais en clair dans Config.json.
        if (section != Orders && (LooksSecret(key) || IsSqlWithPassword(name, text))) { node[name] = Secret.Protect(text.Trim()); return; }
        var defaultKind = section == Orders ? DefaultKind(key) : null;
        // Réglages des plugins (Referential, Shop) : pas de modèle de type ; « true » / « false » sont toujours des booléens
        // (QueryStringAuth...), sinon le plugin refuse la configuration.
        if (section != Orders && bool.TryParse(text.Trim(), out var flag)) { node[name] = JsonValue.Create(flag); return; }
        node[name] = Typed(text, existing ?? defaultKind);
    }

    /// <summary>Options de publication des articles (section Articles), valeurs par défaut comprises.</summary>
    public ArticleOptions GetArticleOptions(string company)
    {
        var defaults = new ArticleFlowConfig();
        var a = Section(company, "Articles", create: false);
        bool B(string k, bool d) => a[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : d;
        int I(string k, int d) => a[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : d;
        var excluded = (a["ExcludedRefs"] as JsonArray)?.Select(n => n?.ToString() ?? "").Where(s => s.Trim() != "") ?? defaults.ExcludedRefs;
        return new ArticleOptions(B("PublishVariants", defaults.PublishVariants), I("CatTarif", defaults.CatTarif),
            B("UnpublishRemoved", defaults.UnpublishRemoved), string.Join(", ", excluded));
    }

    /// <summary>Enregistre les options de publication des articles ; les références exclues se saisissent séparées par des virgules.</summary>
    public void SetArticleOptions(string company, ArticleOptions options)
    {
        var a = Section(company, "Articles", create: true);
        a["PublishVariants"] = options.PublishVariants;
        a["CatTarif"] = Math.Max(0, options.CatTarif);
        a["UnpublishRemoved"] = options.UnpublishRemoved;
        var refs = new JsonArray();
        foreach (var r in options.ExcludedRefs.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
            refs.Add(r);
        a["ExcludedRefs"] = refs;
    }

    public void SetPaymentLinks(string company, IEnumerable<PaymentLink> links)
    {
        var orders = Section(company, Orders, create: true);
        if (orders["Payments"] is not JsonObject payments)
        {
            payments = new JsonObject();
            orders["Payments"] = payments;
        }
        var array = new JsonArray();
        foreach (var l in links.Where(l => !string.IsNullOrWhiteSpace(l.Shop) || !string.IsNullOrWhiteSpace(l.SageMode)))
            array.Add(new JsonObject { ["Shop"] = l.Shop.Trim(), ["SageMode"] = l.SageMode.Trim() });
        payments["Mappings"] = array;
    }

    // ---- Mise en service -------------------------------------------------------------------------

    /// <summary>Chemin complet du fichier de licence (License.Path, relatif au fichier de configuration).</summary>
    public string LicensePath
    {
        get
        {
            var path = (_root["License"] as JsonObject)?["Path"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(path)) path = "License.lic";
            return System.IO.Path.IsPathRooted(path)
                ? path
                : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!, path);
        }
    }

    /// <summary>Valeur d'un réglage (chemin pointé), ou "" s'il est absent.</summary>
    public string GetValue(string company, string section, string key) =>
        GetSettings(company, section).FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";

    /// <summary>
    /// Ajoute une société avec les réglages à renseigner pour Sage et la boutique choisie (woocommerce ou shopify). Les commandes
    /// vont par défaut sur le client WEB avec l'article de port PORT, comme une installation type.
    /// </summary>
    public void AddCompany(string name, string shopType)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("Indiquez le nom de la société.");
        if (CompanyNames.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"La société « {name} » existe déjà.");

        var shopSettings = shopType.Trim().ToLowerInvariant() switch
        {
            "woocommerce" => new JsonObject { ["BaseUrl"] = "https://", ["ConsumerKey"] = "", ["ConsumerSecret"] = "" },
            "shopify" => new JsonObject { ["ShopDomain"] = "", ["AccessToken"] = "", ["ApiVersion"] = "2026-10", ["LocationId"] = "" },
            _ => throw new ArgumentException("Type de boutique attendu : woocommerce ou shopify.")
        };

        if (_root["Companies"] is not JsonArray companies)
        {
            companies = new JsonArray();
            _root["Companies"] = companies;
        }
        companies.Add(new JsonObject
        {
            ["Name"] = name,
            ["Referential"] = new JsonObject
            {
                ["Type"] = "sage100c",
                ["Settings"] = new JsonObject
                {
                    ["SqlConnectionString"] = "", ["MaePath"] = "", ["GcmPath"] = "", ["User"] = "<Administrateur>", ["Password"] = ""
                }
            },
            ["Shop"] = new JsonObject { ["Type"] = shopType.Trim().ToLowerInvariant(), ["Settings"] = shopSettings },
            ["Orders"] = new JsonObject
            {
                ["Enabled"] = true, ["ClientMode"] = "Unique", ["WebCustomerNumber"] = "WEB", ["ShippingArticleRef"] = "PORT",
                ["DocumentRefPrefix"] = shopType.Trim().ToLowerInvariant() == "shopify" ? "SH" : "WC"
            }
        });
    }

    public void RemoveCompany(string name)
    {
        var companies = _root["Companies"] as JsonArray ?? throw new KeyNotFoundException($"Société introuvable : {name}");
        companies.Remove(Company(name));
    }

    // ---- Validation et enregistrement ------------------------------------------------------------

    /// <summary>Contrôles de la configuration complète (mêmes règles que l'exécutable). Liste vide = valide.</summary>
    public IReadOnlyList<string> Validate()
    {
        try
        {
            var config = _root.Deserialize<ConnectorConfig>(ConnectorConfig.JsonOptions)
                         ?? throw new InvalidDataException("Configuration vide.");
            return config.Validate();
        }
        catch (JsonException ex)
        {
            return new[] { "Configuration illisible : " + ex.Message };
        }
    }

    /// <summary>Écrit le fichier si la configuration est valide. Renvoie les erreurs (rien n'est écrit) ou une liste vide.</summary>
    public IReadOnlyList<string> Save()
    {
        var errors = Validate();
        if (errors.Count > 0) return errors;
        return SaveUnchecked();
    }

    /// <summary>Écrit le fichier sans contrôle : réservé à la mise en service (configuration sans société, en cours de saisie).</summary>
    public IReadOnlyList<string> SaveUnchecked()
    {
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!;
        var temp = System.IO.Path.Combine(directory, System.IO.Path.GetFileName(Path) + ".tmp");
        File.WriteAllText(temp, _root.ToJsonString(WriteOptions));

        if (File.Exists(Path))
            File.Replace(temp, Path, Path + ".bak");   // le fichier précédent reste disponible en .bak
        else
            File.Move(temp, Path);
        return Array.Empty<string>();
    }

    // ---- Technique -------------------------------------------------------------------------------

    private IEnumerable<JsonObject> Companies() => (_root["Companies"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>();

    private JsonObject Company(string name) =>
        Companies().FirstOrDefault(c => string.Equals(c["Name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException($"Société introuvable : {name}");

    /// <summary>Section de la société (Referential, Shop ou Orders).</summary>
    private JsonObject Section(string company, string section, bool create)
    {
        var c = Company(company);
        if (c[section] is JsonObject o) return o;
        if (!create) return new JsonObject();
        o = new JsonObject();
        c[section] = o;
        return o;
    }

    /// <summary>Objet dont on édite les réglages : Settings pour Referential et Shop, la section elle-même pour Orders.</summary>
    private JsonObject Target(string company, string section, bool create)
    {
        if (section == Orders) return Section(company, Orders, create);
        if (section is not (Referential or Shop)) throw new ArgumentException($"Section inconnue : {section}");

        var s = Section(company, section, create);
        if (s["Settings"] is JsonObject settings) return settings;
        if (!create) return new JsonObject();
        settings = new JsonObject();
        s["Settings"] = settings;
        return settings;
    }

    private static void Flatten(JsonObject obj, string prefix, IDictionary<string, string> into)
    {
        foreach (var (name, value) in obj)
        {
            var key = prefix == "" ? name : prefix + "." + name;
            switch (value)
            {
                case JsonObject child: Flatten(child, key, into); break;
                case JsonArray: break;   // listes : éditées ailleurs (liaisons de paiement) ou dans le fichier
                case null: into[key] = ""; break;
                case JsonValue v: into[key] = Display(v); break;
            }
        }
    }

    private static string Display(JsonValue v)
    {
        return v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => v.ToJsonString()
        };
    }

    private static JsonNode? DefaultKind(string key)
    {
        var defaults = JsonSerializer.SerializeToNode(new OrderFlowConfig()) as JsonObject;
        JsonNode? node = defaults;
        foreach (var part in key.Split('.'))
            node = (node as JsonObject)?[part];
        return node;
    }

    /// <summary>Convertit le texte saisi vers le type de la valeur d'origine ; texte si aucune indication.</summary>
    private static JsonNode? Typed(string text, JsonNode? like)
    {
        var t = text.Trim();
        if (like is JsonValue v)
        {
            switch (v.GetValueKind())
            {
                case JsonValueKind.True or JsonValueKind.False:
                    if (bool.TryParse(t, out var b)) return JsonValue.Create(b);
                    throw new FormatException($"« {text} » n'est pas un booléen (true ou false).");
                case JsonValueKind.Number:
                    if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
                    if (decimal.TryParse(t.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return JsonValue.Create(d);
                    throw new FormatException($"« {text} » n'est pas un nombre.");
            }
        }
        return JsonValue.Create(text);
    }
}

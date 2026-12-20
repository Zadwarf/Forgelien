using System.Text.Json;

namespace Connector.Core.Configuration;

public sealed class ConnectorConfig
{
    /// <summary>Dossier des bases SQLite (correspondances + journal), une base par société.</summary>
    public string StoreDirectory { get; set; } = "data";

    public List<CompanyConfig> Companies { get; set; } = new();

    public LicenseConfig License { get; set; } = new();

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>Dossier des bases SQLite : relatif au fichier de configuration quand StoreDirectory n'est pas absolu.</summary>
    public string ResolveStoreDirectory(string configPath) =>
        Path.IsPathRooted(StoreDirectory)
            ? StoreDirectory
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, StoreDirectory);

    public static ConnectorConfig Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Fichier de configuration introuvable : {path}");

        var config = JsonSerializer.Deserialize<ConnectorConfig>(File.ReadAllText(path), JsonOptions)
                     ?? throw new InvalidDataException("Configuration vide ou invalide.");

        var errors = config.Validate();
        if (errors.Count > 0)
            throw new InvalidDataException("Configuration invalide :\n - " + string.Join("\n - ", errors));

        return config;
    }

    /// <summary>
    /// Contrôles génériques. Les réglages propres à un plugin (clés d'API, chemins Sage...) sont validés
    /// par le plugin lui-même quand l'hôte le construit.
    /// </summary>
    public List<string> Validate()
    {
        var errors = new List<string>();
        if (Companies.Count == 0) errors.Add("Aucune société dans Companies.");

        foreach (var c in Companies)
        {
            var n = string.IsNullOrWhiteSpace(c.Name) ? "(sans nom)" : c.Name;
            if (string.IsNullOrWhiteSpace(c.Name)) errors.Add("Une société n'a pas de Name.");
            if (string.IsNullOrWhiteSpace(c.Referential.Type)) errors.Add($"{n} : Referential.Type est obligatoire (par exemple \"sage100c\").");
            if (string.IsNullOrWhiteSpace(c.Shop.Type)) errors.Add($"{n} : Shop.Type est obligatoire (par exemple \"woocommerce\" ou \"shopify\").");

            if (c.Orders.Enabled)
            {
                var mode = c.Orders.ClientMode;
                if (mode is not ("Unique" or "ParAcheteur"))
                    errors.Add($"{n} : Orders.ClientMode doit valoir Unique ou ParAcheteur.");
                if (mode == "Unique" && string.IsNullOrWhiteSpace(c.Orders.WebCustomerNumber))
                    errors.Add($"{n} : Orders.WebCustomerNumber est obligatoire en mode Unique.");

                if (c.Orders.IdempotenceField is not ("DO_NoWeb" or "DO_Ref"))
                    errors.Add($"{n} : Orders.IdempotenceField doit valoir DO_NoWeb ou DO_Ref.");
                if (c.Orders.Retry.BackoffMinutes.Count == 0 || c.Orders.Retry.BackoffMinutes.Any(m => m < 1))
                    errors.Add($"{n} : Orders.Retry.BackoffMinutes doit contenir au moins un délai (minutes, ≥ 1).");
                if (c.Orders.Retry.ActionRequiredAfterAttempts < 1)
                    errors.Add($"{n} : Orders.Retry.ActionRequiredAfterAttempts doit être ≥ 1.");

                if (mode == "ParAcheteur" && c.Orders.GuestsOnWebCustomer && string.IsNullOrWhiteSpace(c.Orders.WebCustomerNumber))
                    errors.Add($"{n} : Orders.WebCustomerNumber est obligatoire avec GuestsOnWebCustomer (client des commandes sans compte).");

                var b2b = c.Orders.B2B;
                if (b2b.Detection is not ("Siret" or "SiretOuTva" or "SiretTvaOuSociete"))
                    errors.Add($"{n} : Orders.B2B.Detection doit valoir Siret, SiretOuTva ou SiretTvaOuSociete.");
                if (b2b.Enabled && b2b.DocumentType is not null
                    && b2b.DocumentType is not ("Commande" or "PrepaLivraison" or "Livraison" or "Facture"))
                    errors.Add($"{n} : Orders.B2B.DocumentType doit valoir Commande, PrepaLivraison, Livraison ou Facture.");

                var pay = c.Orders.Payments;
                if (pay.Enabled)
                {
                    if (pay.Mappings.Count == 0 && string.IsNullOrWhiteSpace(pay.DefaultSageMode))
                        errors.Add($"{n} : Orders.Payments est activé sans Mappings ni DefaultSageMode.");
                    foreach (var m in pay.Mappings)
                        if (string.IsNullOrWhiteSpace(m.Shop) || string.IsNullOrWhiteSpace(m.SageMode))
                            errors.Add($"{n} : chaque ligne de Orders.Payments.Mappings doit avoir Shop et SageMode.");
                    var dupPay = pay.Mappings.GroupBy(m => m.Shop.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
                    if (dupPay is not null) errors.Add($"{n} : moyen de paiement en double dans Orders.Payments.Mappings : {dupPay.Key}.");
                }
            }

            if (c.Customers.Kind is not ("All" or "B2B" or "B2C"))
                errors.Add($"{n} : Customers.Kind doit valoir All, B2B ou B2C.");

            if (c.Invoices.Enabled)
            {
                var mail = c.Invoices.Mail;
                if (string.IsNullOrWhiteSpace(mail.Host)) errors.Add($"{n} : Invoices.Mail.Host est obligatoire (envoi des factures).");
                if (string.IsNullOrWhiteSpace(mail.From)) errors.Add($"{n} : Invoices.Mail.From est obligatoire (adresse d'expédition).");
            }
        }

        var dup = Companies.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) errors.Add($"Nom de société en double : {dup.Key}.");
        return errors;
    }
}

public sealed class LicenseConfig
{
    /// <summary>Fichier de licence, relatif au fichier de configuration.</summary>
    public string Path { get; set; } = "License.lic";

    /// <summary>Serveur de licences pour le renouvellement en ligne. Vide = renouvellement par dépôt d'un nouveau fichier.</summary>
    public string RenewUrl { get; set; } = "";

    /// <summary>Le renouvellement en ligne n'est tenté qu'à moins de ce nombre de jours de l'échéance (et après).</summary>
    public int RenewWindowDays { get; set; } = 10;
}

/// <summary>Un plugin choisi par la configuration : son type, et ses réglages propres (liberté totale de forme).</summary>
public sealed class PluginConfig
{
    public string Type { get; set; } = "";
    public JsonElement Settings { get; set; }
}

public sealed class CompanyConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Système de référence (ERP) : par exemple sage100c.</summary>
    public PluginConfig Referential { get; set; } = new();

    /// <summary>Boutique ou plateforme de commandes : par exemple woocommerce, shopify.</summary>
    public PluginConfig Shop { get; set; } = new();

    public ArticleFlowConfig Articles { get; set; } = new();
    public CustomerFlowConfig Customers { get; set; } = new();
    public OrderFlowConfig Orders { get; set; } = new();
    public InvoiceFlowConfig Invoices { get; set; } = new();
}

/// <summary>
/// Secrets de la configuration (mots de passe, clés d'API, chaîne SQL avec mot de passe), jamais en clair dans Config.json :
/// <list type="bullet">
/// <item>« dpapi:… » : valeur chiffrée par Windows (DPAPI, portée machine) lors de l'enregistrement dans l'administration.
/// Tout compte de ce poste peut la déchiffrer (la tâche planifiée tourne sous un autre compte que l'administrateur), aucun
/// autre poste ne le peut : une configuration copiée ailleurs doit voir ses secrets ressaisis.</item>
/// <item>« env:NOM » : valeur lue dans la variable d'environnement NOM.</item>
/// </list>
/// Une valeur sans préfixe est utilisée telle quelle (ancienne configuration) ; l'administration la chiffre au prochain enregistrement.
/// </summary>
public static class Secret
{
    public const string DpapiPrefix = "dpapi:";
    private static readonly byte[] Entropy = System.Text.Encoding.UTF8.GetBytes("Forgelien/Nain Dependant/secret de configuration v1");

    public static bool IsProtected(string? value) => value?.StartsWith(DpapiPrefix, StringComparison.Ordinal) == true;

    /// <summary>Chiffre une valeur pour ce poste (vide, déjà chiffrée ou « env:NOM » : inchangée).</summary>
    public static string Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain) || IsProtected(plain) || plain.StartsWith("env:", StringComparison.OrdinalIgnoreCase)) return plain ?? "";
        if (!OperatingSystem.IsWindows()) return plain;
        var bytes = System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(plain), Entropy,
            System.Security.Cryptography.DataProtectionScope.LocalMachine);
        return DpapiPrefix + Convert.ToBase64String(bytes);
    }

    /// <summary>Déchiffre pour l'affichage dans l'administration ; null si le secret vient d'un autre poste.</summary>
    public static string? TryReveal(string? value)
    {
        if (!IsProtected(value)) return value ?? "";
        try { return Resolve(value!); } catch (InvalidDataException) { return null; }
    }

    public static string Resolve(string value)
    {
        if (IsProtected(value))
        {
            if (!OperatingSystem.IsWindows()) throw new InvalidDataException("Secret chiffré (dpapi:) illisible hors de Windows.");
            try
            {
                var bytes = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(value[DpapiPrefix.Length..]), Entropy,
                    System.Security.Cryptography.DataProtectionScope.LocalMachine);
                return System.Text.Encoding.UTF8.GetString(bytes);
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException)
            {
                throw new InvalidDataException("Secret chiffré illisible : il a été enregistré sur un autre poste. Ressaisissez-le dans « Mise en service ».", ex);
            }
        }
        if (value is null || !value.StartsWith("env:", StringComparison.OrdinalIgnoreCase)) return value ?? "";
        var name = value[4..];
        return Environment.GetEnvironmentVariable(name)
               ?? throw new InvalidDataException($"Variable d'environnement introuvable : {name}");
    }
}

/// <summary>Convertit la section Settings d'un plugin en son type de configuration, en résolvant les valeurs « env:NOM ».</summary>
public static class SettingsBinder
{
    public static T Bind<T>(JsonElement settings) where T : new()
    {
        var value = settings.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? new T()
            : settings.Deserialize<T>(ConnectorConfig.JsonOptions) ?? new T();

        foreach (var property in typeof(T).GetProperties())
        {
            if (property.PropertyType != typeof(string) || !property.CanRead || !property.CanWrite) continue;
            if (property.GetValue(value) is string text)
                property.SetValue(value, Secret.Resolve(text));
        }
        return value;
    }
}

// ---- Réglages des flux : communs à tous les plugins -----------------------------------------------
// Certaines options décrivent la sélection côté référentiel (dépôts, clients à publier, type de document) :
// un autre référentiel les ignorerait ou les interpréterait à sa façon.

public sealed class ArticleFlowConfig
{
    public bool Enabled { get; set; } = true;
    public bool SimplesOnly { get; set; } = true;
    public bool ExcludeSommeil { get; set; } = true;

    /// <summary>Ne synchroniser que les articles cochés « publié sur le site marchand » (AR_Publie).</summary>
    public bool PublieOnly { get; set; } = true;

    /// <summary>Dépôts pris en compte pour le stock. Vide = tous les dépôts.</summary>
    public List<int> DepotNumbers { get; set; } = new();

    /// <summary>"Disponible" = stock - réservé ; "Reel" = stock physique.</summary>
    public string StockMode { get; set; } = "Disponible";

    /// <summary>Champs écrasés côté boutique à chaque changement : name, price, stock, weight.</summary>
    public List<string> SyncFields { get; set; } = new() { "name", "price", "stock", "weight" };

    /// <summary>Statut des produits créés : draft (par défaut, rien n'est publié sans relecture) ou active.</summary>
    public string NewProductStatus { get; set; } = "draft";

    /// <summary>La boutique saisit-elle ses prix TTC ? Doit correspondre à AR_PrixTTC côté Sage (pas de conversion en v1).</summary>
    public bool ShopPricesIncludeTax { get; set; }

    /// <summary>Facteur pour convertir AR_PoidsNet en kg (1 si Sage est en kg, 0.001 s'il est en grammes).</summary>
    public decimal WeightToKgFactor { get; set; } = 1m;

    public int MaxArticles { get; set; } = 100_000;

    /// <summary>Références jamais publiées (articles techniques : port, remise, acompte...). Les articles de port et de frais des commandes sont toujours exclus.</summary>
    public List<string> ExcludedRefs { get; set; } = new();

    /// <summary>Catégorie tarifaire dont le prix est publié (F_ARTCLIENT) quand elle en définit un ; 0 = prix de vente de la fiche article.</summary>
    public int CatTarif { get; set; }

    /// <summary>Catégorie comptable dont le taux de TVA est retenu (conversion HT/TTC, classe de taxe de la boutique).</summary>
    public int CatCompta { get; set; } = 1;

    /// <summary>Classe de taxe de la boutique par taux de TVA (« 20 » → "" = classe standard). Un taux absent : classe standard.</summary>
    public Dictionary<string, string> TaxClasses { get; set; } = new()
    {
        ["20"] = "", ["10"] = "reduced-rate", ["5.5"] = "reduced-rate", ["2.1"] = "reduced-rate", ["0"] = "zero-rate"
    };

    /// <summary>Articles à gammes ou à conditionnements publiés comme produits à variantes (une variante par énuméré / conditionnement).</summary>
    public bool PublishVariants { get; set; } = true;

    /// <summary>Un article qui n'est plus à publier (mis en sommeil, décoché « publié », exclu) est repassé en brouillon dans la boutique.</summary>
    public bool UnpublishRemoved { get; set; } = true;
}

public sealed class CustomerFlowConfig
{
    /// <summary>
    /// Désactivé par défaut : selon la boutique, la création d'un client par l'API peut envoyer un e-mail
    /// d'invitation ou « nouveau compte » à chaque client. À activer en connaissance de cause, avec SqlFilter.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Condition SQL optionnelle sur F_COMPTET pour limiter les clients publiés, par exemple
    /// "CT_Num LIKE 'W%'". Écrite par l'administrateur dans Config.json : ne jamais la construire depuis une saisie externe.
    /// </summary>
    public string? SqlFilter { get; set; }

    /// <summary>
    /// Type de clients publiés : "All", "B2B" (clients Sage ayant un SIRET) ou "B2C" (sans SIRET).
    /// Se combine avec SqlFilter (les deux conditions s'appliquent).
    /// </summary>
    public string Kind { get; set; } = "All";

    public string DefaultCountryIso2 { get; set; } = "FR";
}

public sealed class B2BOrderConfig
{
    /// <summary>
    /// Active la distinction particulier / professionnel. Une commande dont l'acheteur a un SIRET est rattachée au client
    /// Sage portant ce SIRET (et non à WebCustomerNumber) ; sans correspondance elle est rejetée avec un motif.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Importe aussi les commandes de professionnels non payées en ligne (virement à échéance, paiement différé).
    /// Les commandes de particuliers non payées ne sont jamais importées. Aucun règlement n'est alors enregistré à l'import.
    /// </summary>
    public bool ImportUnpaid { get; set; } = true;

    /// <summary>Type de pièce créé pour les professionnels si différent de Orders.DocumentType (ex. "Commande" pour B2B, "Facture" pour B2C). Vide = identique.</summary>
    public string? DocumentType { get; set; }

    /// <summary>
    /// Active le flux « reglements » : pour les commandes professionnelles importées sans paiement, constate dans la boutique
    /// que la facture Sage a été réglée.
    /// </summary>
    public bool TrackSettlement { get; set; } = true;

    /// <summary>
    /// Ce qui fait d'une commande une commande de professionnel : "Siret" (défaut, SIRET valide), "SiretOuTva" (SIRET ou
    /// numéro de TVA intracommunautaire) ou "SiretTvaOuSociete" (l'un des deux, ou une raison sociale dans l'adresse de facturation).
    /// </summary>
    public string Detection { get; set; } = "Siret";

    /// <summary>
    /// Crée le client professionnel dans Sage quand ni son SIRET ni son numéro de TVA n'y sont trouvés. Désactivé par défaut :
    /// la commande est alors rejetée pour contrôle (la fiche d'un client en compte appartient à Sage).
    /// </summary>
    public bool CreateCustomerIfMissing { get; set; }

    /// <summary>Préfixe du numéro des clients professionnels créés (suivi de l'identifiant du compte boutique).</summary>
    public string CustomerNumberPrefix { get; set; } = "P";

    /// <summary>Catégorie tarifaire Sage (intitulé) des professionnels créés, par exemple une catégorie en prix HT.</summary>
    public string CatTarif { get; set; } = "";

    /// <summary>
    /// Catégories comptables Sage (intitulés) des professionnels créés, selon le pays de facturation : France ; Union européenne
    /// avec numéro de TVA (autoliquidation) ; hors Union européenne (export). Vide = valeur par défaut de Sage.
    /// </summary>
    public string CatComptaFrance { get; set; } = "";
    public string CatComptaUe { get; set; } = "";
    public string CatComptaExport { get; set; } = "";
}

public sealed class PaymentMapping
{
    /// <summary>Identifiant technique du moyen de paiement dans la boutique (voir --payments), ou à défaut son libellé exact.</summary>
    public string Shop { get; set; } = "";

    /// <summary>Libellé exact du mode de règlement dans Sage (voir --payments).</summary>
    public string SageMode { get; set; } = "";
}

public sealed class PaymentFlowConfig
{
    public bool Enabled { get; set; }

    public List<PaymentMapping> Mappings { get; set; } = new();

    /// <summary>Mode de règlement Sage utilisé quand le moyen de paiement de la commande n'est pas dans Mappings. Vide = la commande est rejetée.</summary>
    public string? DefaultSageMode { get; set; }

    /// <summary>
    /// Enregistre dans Sage un règlement (acompte) du montant payé en ligne quand la commande est payée.
    /// Désactivé : seul le contrôle des modes est fait, aucun règlement n'est écrit.
    /// </summary>
    public bool RecordPayment { get; set; } = true;
}

public sealed class MailConfig
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;

    /// <summary>STARTTLS / TLS. À laisser actif sauf relais interne sans chiffrement.</summary>
    public bool UseSsl { get; set; } = true;

    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "";
    public string FromName { get; set; } = "";

    /// <summary>Copie cachée (archivage, comptabilité). Vide = aucune.</summary>
    public string Bcc { get; set; } = "";

    /// <summary>Variables : {invoice} numéro de facture, {customer} nom du client, {date} date de la facture.</summary>
    public string Subject { get; set; } = "Votre facture {invoice}";
    public string Body { get; set; } = "Bonjour {customer},\r\n\r\nVeuillez trouver ci-joint votre facture {invoice} du {date}.\r\n\r\nCordialement";
}

public sealed class InvoiceFlowConfig
{
    /// <summary>
    /// Envoie par e-mail, avec le PDF en pièce jointe, la facture de chaque commande importée dès qu'elle est émise dans Sage.
    /// Destinataire : l'e-mail du client dans Sage. L'origine du PDF se règle côté référentiel (Referential.Settings).
    /// </summary>
    public bool Enabled { get; set; }

    public int MaxPerRun { get; set; } = 50;

    public MailConfig Mail { get; set; } = new();
}

public sealed class RetryConfig
{
    /// <summary>Délais entre deux essais, en minutes ; le dernier est répété (5, 15, 30, puis toutes les 60 min).</summary>
    public List<int> BackoffMinutes { get; set; } = new() { 5, 15, 30, 60 };

    /// <summary>Après ce nombre d'essais, la commande est signalée « action requise » (elle continue d'être réessayée).</summary>
    public int ActionRequiredAfterAttempts { get; set; } = 5;
}

public sealed class OrderFlowConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>Commande, PrepaLivraison, Livraison ou Facture.</summary>
    public string DocumentType { get; set; } = "Commande";

    /// <summary>Préfixe de DO_Ref (DO_Ref = préfixe + numéro de commande, 17 caractères max). Un préfixe par boutique évite les collisions.</summary>
    public string DocumentRefPrefix { get; set; } = "WC";

    /// <summary>
    /// Clé d'idempotence : "DO_NoWeb" (défaut) écrit le numéro de commande web dans DO_NoWeb et s'en sert pour ne jamais créer
    /// deux fois une pièce (DO_Ref reste informatif et modifiable). "DO_Ref" : ancien comportement, DO_Ref seul.
    /// </summary>
    public string IdempotenceField { get; set; } = "DO_NoWeb";

    /// <summary>File de réessai des commandes refusées ou en erreur.</summary>
    public RetryConfig Retry { get; set; } = new();

    /// <summary>"Unique" : tout sur WebCustomerNumber. "ParAcheteur" : un client Sage par acheteur (recherche par e-mail).</summary>
    public string ClientMode { get; set; } = "Unique";
    public string WebCustomerNumber { get; set; } = "";

    /// <summary>
    /// Sage est le référentiel clients : désactivé par défaut, une commande d'un acheteur inconnu de Sage est rejetée.
    /// À n'activer que si l'on accepte explicitement que des commandes créent des clients dans Sage.
    /// </summary>
    public bool CreateCustomerIfMissing { get; set; } = false;

    public string CustomerNumberPrefix { get; set; } = "W";
    public string CompteCollectif { get; set; } = "411000";

    /// <summary>
    /// Mode ParAcheteur : une commande passée sans compte boutique (invité), et dont l'e-mail n'est pas connu de Sage, va sur
    /// WebCustomerNumber au lieu de créer un client Sage par commande.
    /// </summary>
    public bool GuestsOnWebCustomer { get; set; }

    /// <summary>Catégorie tarifaire Sage (intitulé) des particuliers créés par les commandes. Vide = valeur par défaut de Sage.</summary>
    public string CustomerCatTarif { get; set; } = "";

    /// <summary>Catégorie comptable Sage (intitulé) des particuliers créés par les commandes. Vide = valeur par défaut de Sage.</summary>
    public string CustomerCatCompta { get; set; } = "";

    /// <summary>Souche de numérotation (intitulé) des pièces créées par le connecteur. Vide = souche par défaut du type de pièce.</summary>
    public string Souche { get; set; } = "";

    /// <summary>Article Sage utilisé pour les frais de port (obligatoire si une commande a du port).</summary>
    public string ShippingArticleRef { get; set; } = "";

    /// <summary>Article Sage utilisé pour les frais additionnels (lignes de frais de la boutique).</summary>
    public string FeeArticleRef { get; set; } = "";

    public int MaxOrdersPerRun { get; set; } = 50;

    /// <summary>Écart toléré entre le total TTC boutique et celui du document Sage (arrondis de TVA).</summary>
    public decimal TotalTolerance { get; set; } = 0.05m;

    public string DefaultCountryIso2 { get; set; } = "FR";

    /// <summary>Traitement des commandes de professionnels (clients ayant un SIRET).</summary>
    public B2BOrderConfig B2B { get; set; } = new();

    /// <summary>Correspondance des moyens de paiement boutique avec les modes de règlement Sage, et enregistrement des règlements.</summary>
    public PaymentFlowConfig Payments { get; set; } = new();
}

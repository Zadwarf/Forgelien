using System.Runtime.InteropServices;
using Connector.Core;
using Connector.Core.Configuration;
using Objets100cLib;
using Sage.Mapping;
using Sage.Models;

namespace Sage.ObjetsMetiers;

/// <summary>
/// Écriture des commandes boutique dans Sage 100c via les Objets métiers (jamais en SQL).
///
/// ATTENTION : ce fichier n'a pas pu être compilé ni exécuté lors de sa rédaction (pas de Sage dans l'environnement).
/// Les noms d'objets et de membres ci-dessous suivent l'API Objets100cLib telle que je la connais ; à valider
/// sur votre version à la première compilation, puis par un essai sur une société de test.
/// Points les plus susceptibles de varier : ouverture de la connexion (Open), CreateType, SetDefaultClient,
/// SetDefaultArticle, SetDefaultDO_Piece, types double/decimal des montants.
///
/// Tous les appels passent par un thread STA unique. La connexion est ouverte au premier appel et conservée.
/// </summary>
public sealed class SageObjetsMetiersWriter(SageConfig sage, OrderFlowConfig orders) : IOrderSink, IConnectionProbe, IPrerequisiteWriter, IDisposable
{
    private readonly StaThread _sta = new();
    private BSCPTAApplication100c? _compta;
    private BSCIALApplication100c? _cial;

    /// <summary>
    /// Traduit une référence vendue qui n'est pas une référence d'article (énuméré de gamme, conditionnement) en article Sage
    /// et énumérés / conditionnement à reprendre sur la ligne. Lecture SQL fournie par le référentiel ; null = articles simples seulement.
    /// </summary>
    public Func<string, SageLineArticle?>? ResolveVariant { get; init; }

    /// <summary>Taxes annexes d'un article (éco-contribution...) comprises dans le prix web ; Sage les ajoute à la ligne, elles sont donc retirées du prix unitaire.</summary>
    public Func<string, ArticleLevy?>? LevyOf { get; init; }

    public Task<OrderSinkResult> CreateOrderAsync(OrderSinkRequest request, CancellationToken ct) =>
        _sta.RunAsync(() => CreateOrder(request), ct);

    /// <summary>Diagnostic : ouvre la connexion Objets métiers (utilisateur API_WEB, fichiers .mae et .gcm) sans rien écrire.</summary>
    public Task<string> ProbeAsync(CancellationToken ct) =>
        _sta.RunAsync(() =>
        {
            EnsureOpen();
            return $"connexion Objets métiers ouverte ({sage.GcmPath}, utilisateur {sage.User})";
        }, ct);

    // ---- Éléments indispensables (bouton « Créer les éléments manquants ») --------------------

    public Task<IReadOnlyList<DiagnosticResult>> CreateMissingAsync(CancellationToken ct) =>
        _sta.RunAsync<IReadOnlyList<DiagnosticResult>>(() =>
        {
            var cial = EnsureOpen();
            var results = new List<DiagnosticResult>();
            void Try(string check, Func<string> action)
            {
                try { results.Add(new DiagnosticResult(check, DiagnosticStatus.Ok, action())); }
                catch (Exception ex) when (ex is COMException or RejectedException or InvalidOperationException)
                {
                    results.Add(new DiagnosticResult(check, DiagnosticStatus.Error, ex.Message));
                }
            }

            var web = orders.WebCustomerNumber.Trim();
            if (web != "")
                Try($"Sage : création du client {web}", () => CreateWebCustomer(cial, web));
            if (orders.ShippingArticleRef.Trim() != "")
                Try($"Sage : création de l'article {orders.ShippingArticleRef.Trim()}", () => CreateServiceArticle(cial, orders.ShippingArticleRef.Trim(), "Frais de port"));
            if (orders.FeeArticleRef.Trim() != "")
                Try($"Sage : création de l'article {orders.FeeArticleRef.Trim()}", () => CreateServiceArticle(cial, orders.FeeArticleRef.Trim(), "Frais additionnels"));
            if (results.Count == 0)
                results.Add(new DiagnosticResult("Sage : éléments manquants", DiagnosticStatus.Warning, "aucun client générique ni article de port à créer dans la configuration"));
            return results;
        }, ct);

    private string CreateWebCustomer(BSCIALApplication100c cial, string number)
    {
        if (cial.CptaApplication.FactoryClient.ExistNumero(number)) return $"le client {number} existe déjà : rien à faire";
        var address = new Address(null, null, "Clients internet", null, null, null, null, orders.DefaultCountryIso2, null, null);
        var customer = new Customer(number, "", null, null, "Clients internet", null, address, null);
        var client = CreateClient(cial, customer);
        Release(client);
        return $"client {number} « Clients internet » créé (compte collectif {orders.CompteCollectif})";
    }

    /// <summary>Article de service (non suivi en stock) dans la première famille de détail sans suivi de stock ; son taux de TVA vient de la famille.</summary>
    private static string CreateServiceArticle(BSCIALApplication100c cial, string reference, string designation)
    {
        if (cial.FactoryArticle.ExistReference(reference)) return $"l'article {reference} existe déjà : rien à faire";

        IBOFamille3? family = null, fallback = null;
        foreach (IBOFamille3 f in cial.FactoryFamille.List)
        {
            if (f.FA_Type != FamilleType.FamilleTypeDetail) continue;
            fallback ??= f;
            if (f.FA_SuiviStock == SuiviStockType.SuiviStockTypeAucun) { family = f; break; }
        }
        family ??= fallback ?? throw new RejectedException("aucune famille d'articles de détail dans Sage : créez une famille (par exemple SERVICES, sans suivi de stock).");

        var article = (IBOArticle3)cial.FactoryArticle.Create();
        article.AR_Ref = reference;
        article.Famille = family;
        article.SetDefault();
        article.AR_Design = designation;
        article.AR_SuiviStock = SuiviStockType.SuiviStockTypeAucun;
        article.Write();
        Release(article);
        return $"article {reference} « {designation} » créé, non suivi en stock, famille {family.FA_CodeFamille?.Trim()} (vérifiez le taux de TVA de la famille)";
    }

    // ---- Connexion ---------------------------------------------------------------------------

    private BSCIALApplication100c EnsureOpen()
    {
        if (_cial is not null) return _cial;

        if (string.IsNullOrWhiteSpace(sage.MaePath) || string.IsNullOrWhiteSpace(sage.GcmPath))
            throw new InvalidOperationException("Sage.MaePath et Sage.GcmPath sont obligatoires pour écrire dans Sage.");

        var compta = new BSCPTAApplication100c
        {
            Name = sage.MaePath
        };
        compta.Loggable.UserName = sage.User;
        compta.Loggable.UserPwd = sage.Password;

        var cial = new BSCIALApplication100c
        {
            CptaApplication = compta,
            Name = sage.GcmPath
        };
        cial.Loggable.UserName = sage.User;
        cial.Loggable.UserPwd = sage.Password;
        cial.Open();

        _compta = compta;
        _cial = cial;
        return cial;
    }

    // ---- Création d'une commande -------------------------------------------------------------

    /// <summary>
    /// DO_NoWeb (numéro de commande web), clé d'idempotence. Accès dynamique et isolé : le nom de la propriété sur
    /// IBODocumentVente3 est à valider sur la version 12 réelle (une erreur remonte avec un message explicite
    /// plutôt que de créer des pièces sans clé d'idempotence).
    /// </summary>
    private static void SetWebNumber(IBODocumentVente3 document, string webNumber)
    {
        try { ((dynamic)document).DO_NoWeb = webNumber; }
        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            throw new InvalidOperationException(
                "écriture de DO_NoWeb impossible (propriété à valider sur la version 12 réelle) : " + ex.Message, ex);
        }
    }

    private OrderSinkResult CreateOrder(OrderSinkRequest request)
    {
        var cial = EnsureOpen();
        var order = request.Order;

        IBOClient3? client = null;
        IBODocumentVente3? document = null;
        var documentWritten = false;

        try
        {
            client = request.CustomerToCreate is null
                ? ReadClient(cial, request.CustomerNumber)
                : CreateClient(cial, request.CustomerToCreate);

            var type = Enum.Parse<DocumentType>("DocumentTypeVente" + (request.DocumentType ?? orders.DocumentType), ignoreCase: true);
            document = (IBODocumentVente3)cial.FactoryDocumentVente.CreateType(type);
            document.SetDefaultClient(client);
            document.DO_Date = order.Date.Date;
            document.DO_Ref = request.DocumentReference;
            if (!string.IsNullOrWhiteSpace(orders.Souche))
                document.Souche = cial.FactorySoucheVente.ReadIntitule(orders.Souche.Trim())
                    ?? throw new RejectedException($"souche « {orders.Souche} » introuvable dans Sage (Orders.Souche)");
            if (request.WebNumber is not null) SetWebNumber(document, request.WebNumber);
            // Le port de la commande web arrive en ligne (article de port) : pas de frais d'expédition ajoutés par Sage
            // d'après le mode d'expédition du client (sinon ils seraient comptés deux fois).
            string? feesWarning = null;
            try { ((dynamic)document).FraisExpedition = 0d; }
            catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException)
            {
                feesWarning = $"frais d'expédition automatiques de Sage non retirés ({ex.Message}) : vérifiez le total de la pièce";
            }
            document.SetDefaultDO_Piece();
            document.Write();
            documentWritten = true;

            foreach (var line in order.Lines)
            {
                var reference = line.Kind == OrderLineKind.Fee ? orders.FeeArticleRef : line.Sku!;
                AddLine(cial, document, reference, line.Quantity, line.UnitPriceExclTax, line.Kind == OrderLineKind.Product ? ResolveVariant : null,
                    line.Kind == OrderLineKind.Product ? LevyOf : null);
            }

            if (order.ShippingExclTax != 0)
                AddLine(cial, document, orders.ShippingArticleRef, 1m, order.ShippingExclTax);

            // Règlement (acompte) : le document et ses lignes sont déjà écrits. Un échec ici ne les annule pas :
            // il est renvoyé comme avertissement, le flux le consigne et la commande reste importée.
            var paymentRecorded = false;
            string? paymentWarning = null;
            if (request.Payment is { } payment)
            {
                try
                {
                    RecordPayment(cial, document, payment);
                    paymentRecorded = true;
                }
                catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidOperationException)
                {
                    paymentWarning = $"règlement non enregistré ({ex.Message})";
                }
            }

            // Le total est contrôlé par le flux, qui le relit en SQL (DO_TotalTTC) : null ici.
            var warning = string.Join(" ; ", new[] { feesWarning, paymentWarning }.Where(w => w is not null));
            return new OrderSinkResult(document.DO_Piece, null, paymentRecorded, warning == "" ? null : warning);
        }
        catch
        {
            // Pas de document à moitié créé : s'il a été écrit avant l'échec, on le supprime.
            // Un client créé pour l'occasion est conservé (il sera retrouvé par e-mail au prochain essai).
            if (documentWritten && document is not null)
            {
                try { document.Remove(); }
                catch (COMException) { /* suppression impossible : la reprise retrouvera la pièce par DO_Ref */ }
            }
            throw;
        }
        finally
        {
            Release(document, client);
        }
    }

    /// <summary>
    /// Enregistre le règlement (acompte) du document : mode de règlement Sage, montant, date, référence de transaction.
    ///
    /// À VALIDER sur Sage 100c v12 : c'est la partie de ce fichier dont les noms de membres sont les moins sûrs
    /// (collection de règlements du document, propriété du mode de règlement, montant). Elle est donc appelée en liaison
    /// tardive : si un nom ne correspond pas à votre version, l'erreur est explicite (« règlement non enregistré (...) »)
    /// et la commande reste importée sans règlement, au lieu d'empêcher la compilation. Une fois les noms confirmés,
    /// remplacer par des appels typés.
    /// </summary>
    private void RecordPayment(BSCIALApplication100c cial, IBODocumentVente3 document, PaymentRequest payment)
    {
        dynamic doc = document;
        dynamic? reglement = null;
        try
        {
            reglement = doc.FactoryDocumentReglement.Create();
            reglement.RG_Date = payment.Date.Date;
            reglement.RG_Montant = (double)payment.Amount;
            if (!string.IsNullOrWhiteSpace(payment.Reference))
                reglement.RG_Reference = Cut(payment.Reference, 17);

            // Le mode est retrouvé par son libellé dans la table des modes de règlement de la société.
            dynamic compta = cial.CptaApplication;
            dynamic modes = compta.FactoryReglement;
            reglement.Reglement = modes.ReadIntitule(payment.Mode.Label);
            reglement.Write();
        }
        finally
        {
            Release((object?)reglement);
        }
    }

    private static void AddLine(BSCIALApplication100c cial, IBODocumentVente3 document, string articleRef, decimal quantity, decimal unitPriceExclTax,
        Func<string, SageLineArticle?>? resolveVariant = null, Func<string, ArticleLevy?>? levyOf = null)
    {
        IBOArticle3? article = null;
        IBODocumentVenteLigne3? line = null;
        object? enum1 = null, enum2 = null, cond = null;
        try
        {
            // Référence de variante (énuméré de gamme, conditionnement) : on retrouve l'article et ce qui précise la ligne.
            SageLineArticle? target = null;
            if (resolveVariant is not null && !Exists(cial, articleRef))
                target = resolveVariant(articleRef);
            var reference = target?.ArticleRef ?? articleRef;

            try
            {
                article = cial.FactoryArticle.ReadReference(reference);
            }
            catch (COMException ex)
            {
                throw new RejectedException($"article {reference} illisible dans Sage : {ex.Message}");
            }
            if (article is null)
                throw new RejectedException($"article inconnu dans Sage : {articleRef}");

            line = (IBODocumentVenteLigne3)document.FactoryDocumentLigne.Create();
            if (target?.Condition is { } condition)
            {
                var c = FindCondition(article, condition)
                        ?? throw new RejectedException($"conditionnement « {condition} » introuvable sur l'article {reference} (référence vendue : {articleRef})");
                cond = c;
                line.SetDefaultArticleConditionnement(c, (double)quantity);
            }
            else if (target?.Gamme1 is { } g1)
            {
                var e1 = FindEnum(article.FactoryArticleGammeEnum1, g1)
                         ?? throw new RejectedException($"énuméré de gamme « {g1} » introuvable sur l'article {reference} (référence vendue : {articleRef})");
                enum1 = e1;
                if (target.Gamme2 is { } g2)
                {
                    var e2 = FindEnum(article.FactoryArticleGammeEnum2, g2)
                             ?? throw new RejectedException($"énuméré de gamme « {g2} » introuvable sur l'article {reference} (référence vendue : {articleRef})");
                    enum2 = e2;
                    line.SetDefaultArticleDoubleGamme(e1, e2, (double)quantity);
                }
                else line.SetDefaultArticleMonoGamme(e1, (double)quantity);
            }
            else line.SetDefaultArticle(article, (double)quantity);

            // Article facturé au poids : Sage multiplie le prix unitaire par le poids net. Le prix web est un prix par pièce,
            // on le ramène au prix par unité de poids pour que le montant de la ligne soit celui payé sur la boutique.
            var price = (double)unitPriceExclTax;
            if (article.AR_FactPoids && article.AR_PoidsNet > 0) price = Math.Round(price / article.AR_PoidsNet, 6);
            line.DL_PrixUnitaire = price;
            line.Write();

            // Le prix web est le prix final de la ligne. Si Sage a calculé autrement (conditionnement exprimé dans une autre
            // unité, remise automatique du client...), le prix unitaire est corrigé pour retrouver le montant payé.
            // Taxes annexes (éco-contribution...) : comprises dans le prix web, ajoutées par Sage en plus du HT de la ligne.
            var paid = quantity * unitPriceExclTax;
            if (levyOf?.Invoke(reference) is { } levy)
                paid = (paid - levy.PerUnit * (decimal)line.DL_Qte) / (1m + levy.Percent / 100m);
            var expected = Math.Round((double)paid, 2);
            var actual = line.DL_MontantHT;
            if (expected > 0 && actual > 0 && Math.Abs(actual - expected) > 0.005)
            {
                line.DL_PrixUnitaire = Math.Round(price * expected / actual, 6);
                line.Write();
            }
        }
        finally
        {
            Release(line, enum1, enum2, cond, article);
        }
    }

    private static bool Exists(BSCIALApplication100c cial, string reference)
    {
        try { return cial.FactoryArticle.ExistReference(reference); }
        catch (COMException) { return false; }
    }

    private static IBOArticleCond3? FindCondition(IBOArticle3 article, string label)
    {
        foreach (IBOArticleCond3 c in article.FactoryArticleCond.List)
        {
            if (string.Equals(c.EC_Enumere?.Trim(), label, StringComparison.OrdinalIgnoreCase)) return c;
            Release(c);
        }
        return null;
    }

    private static IBOArticleGammeEnum3? FindEnum(IBOArticleGammeEnumFactory factory, string value)
    {
        foreach (IBOArticleGammeEnum3 e in factory.List)
        {
            if (string.Equals(e.EG_Enumere?.Trim(), value, StringComparison.OrdinalIgnoreCase)) return e;
            Release(e);
        }
        return null;
    }

    // ---- Clients -----------------------------------------------------------------------------

    private static IBOClient3 ReadClient(BSCIALApplication100c cial, string number)
    {
        IBOClient3? client;
        try
        {
            client = cial.CptaApplication.FactoryClient.ReadNumero(number);
        }
        catch (COMException ex)
        {
            throw new RejectedException($"client {number} illisible dans Sage : {ex.Message}");
        }
        return client ?? throw new RejectedException($"client inconnu dans Sage : {number}");
    }

    private IBOClient3 CreateClient(BSCIALApplication100c cial, Customer customer)
    {
        var cpta = cial.CptaApplication;

        var collectif = cpta.FactoryCompteG.ReadNumero(orders.CompteCollectif)
            ?? throw new RejectedException($"compte collectif {orders.CompteCollectif} introuvable dans Sage (Orders.CompteCollectif)");

        var name = !string.IsNullOrWhiteSpace(customer.Company)
            ? customer.Company
            : $"{customer.LastName} {customer.FirstName}".Trim();
        if (string.IsNullOrWhiteSpace(name)) name = customer.Email;

        var client = (IBOClient3)cpta.FactoryClient.Create();
        client.CT_Num = customer.SageNumber;
        client.CT_Intitule = Cut(name, 69);
        client.CompteGPrinc = collectif;
        client.SetDefault();

        var a = customer.Billing;
        client.Adresse.Adresse = Cut(a.Line1, 35);
        client.Adresse.Complement = Cut(a.Line2, 35);
        client.Adresse.CodePostal = Cut(a.PostalCode, 9);
        client.Adresse.Ville = Cut(a.City, 35);
        client.Adresse.Pays = Cut(CountryCodes.NameOf(a.CountryIso2), 35);
        client.Telecom.Telephone = Cut(a.Phone, 21);
        client.Telecom.EMail = Cut(customer.Email, 69);

        if (customer.Kind == BuyerKind.Business)
        {
            if (customer.Siret is not null) client.CT_Siret = Cut(customer.Siret, 14);
            if (!string.IsNullOrWhiteSpace(customer.VatNumber)) client.CT_Identifiant = Cut(customer.VatNumber.Replace(" ", ""), 25);
            SetCategories(cial, client, orders.B2B.CatTarif, BusinessCatCompta(a.CountryIso2, customer.VatNumber));
        }
        else SetCategories(cial, client, orders.CustomerCatTarif, orders.CustomerCatCompta);

        client.Write();
        return client;
    }

    private static readonly HashSet<string> EuCountries = new(StringComparer.OrdinalIgnoreCase)
    {
        "AT", "BE", "BG", "CY", "CZ", "DE", "DK", "EE", "ES", "FI", "FR", "GR", "HR", "HU", "IE", "IT", "LT", "LU", "LV",
        "MT", "NL", "PL", "PT", "RO", "SE", "SI", "SK", "MC"
    };

    /// <summary>
    /// Catégorie comptable d'un professionnel créé : France ; Union européenne avec n° de TVA (autoliquidation, facture HT) ;
    /// hors Union européenne (export). Un professionnel européen sans n° de TVA est facturé avec la TVA française.
    /// </summary>
    private string BusinessCatCompta(string? country, string? vat)
    {
        var c = string.IsNullOrWhiteSpace(country) ? "FR" : country.Trim();
        if (c.Equals("FR", StringComparison.OrdinalIgnoreCase) || c.Equals("MC", StringComparison.OrdinalIgnoreCase)) return orders.B2B.CatComptaFrance;
        if (!EuCountries.Contains(c)) return orders.B2B.CatComptaExport;
        return string.IsNullOrWhiteSpace(vat) ? orders.B2B.CatComptaFrance : orders.B2B.CatComptaUe;
    }

    private static void SetCategories(BSCIALApplication100c cial, IBOClient3 client, string catTarif, string catCompta)
    {
        if (!string.IsNullOrWhiteSpace(catTarif))
            client.CatTarif = cial.FactoryCategorieTarif.ReadIntitule(catTarif.Trim())
                ?? throw new RejectedException($"catégorie tarifaire « {catTarif} » introuvable dans Sage");
        if (!string.IsNullOrWhiteSpace(catCompta))
            client.CategorieCompta = (IBICategorieCompta)(cial.FactoryCategorieComptaVente.ReadIntitule(catCompta.Trim())
                ?? throw new RejectedException($"catégorie comptable « {catCompta} » introuvable dans Sage"));
    }

    // ---- Technique ---------------------------------------------------------------------------

    private static string Cut(string? value, int max)
    {
        var v = value?.Trim() ?? "";
        return v.Length <= max ? v : v[..max];
    }

    private static void Release(params object?[] comObjects)
    {
        foreach (var o in comObjects)
        {
            if (o is not null && Marshal.IsComObject(o))
                Marshal.ReleaseComObject(o);
        }
    }

    public void Dispose()
    {
        // La fermeture doit se faire sur le thread STA qui a ouvert la connexion.
        try
        {
            _sta.RunAsync(() =>
            {
                if (_cial is { IsOpen: true }) _cial.Close();
                if (_compta is { IsOpen: true }) _compta.Close();
                Release(_cial, _compta);
                _cial = null;
                _compta = null;
            }, CancellationToken.None).GetAwaiter().GetResult();
        }
        finally
        {
            _sta.Dispose();
        }
    }
}

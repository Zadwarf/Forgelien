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
public sealed class SageObjetsMetiersWriter(SageConfig sage, OrderFlowConfig orders) : IOrderSink, IConnectionProbe, IDisposable
{
    private readonly StaThread _sta = new();
    private BSCPTAApplication100c? _compta;
    private BSCIALApplication100c? _cial;

    public Task<OrderSinkResult> CreateOrderAsync(OrderSinkRequest request, CancellationToken ct) =>
        _sta.RunAsync(() => CreateOrder(request), ct);

    /// <summary>Diagnostic : ouvre la connexion Objets métiers (utilisateur API_WEB, fichiers .mae et .gcm) sans rien écrire.</summary>
    public Task<string> ProbeAsync(CancellationToken ct) =>
        _sta.RunAsync(() =>
        {
            EnsureOpen();
            return $"connexion Objets métiers ouverte ({sage.GcmPath}, utilisateur {sage.User})";
        }, ct);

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
            if (request.WebNumber is not null) SetWebNumber(document, request.WebNumber);
            document.SetDefaultDO_Piece();
            document.Write();
            documentWritten = true;

            foreach (var line in order.Lines)
            {
                var reference = line.Kind == OrderLineKind.Fee ? orders.FeeArticleRef : line.Sku!;
                AddLine(cial, document, reference, line.Quantity, line.UnitPriceExclTax, line.DiscountExclTax);
            }

            if (order.ShippingExclTax != 0)
                AddLine(cial, document, orders.ShippingArticleRef, 1m, order.ShippingExclTax, order.ShippingDiscountExclTax);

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
            return new OrderSinkResult(document.DO_Piece, null, paymentRecorded, paymentWarning);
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

    private static void AddLine(BSCIALApplication100c cial, IBODocumentVente3 document, string articleRef, decimal quantity, decimal unitPriceExclTax, decimal discountExclTax = 0m)
    {
        IBOArticle3? article = null;
        IBODocumentVenteLigne3? line = null;
        try
        {
            try
            {
                article = cial.FactoryArticle.ReadReference(articleRef);
            }
            catch (COMException ex)
            {
                throw new RejectedException($"article {articleRef} illisible dans Sage : {ex.Message}");
            }
            if (article is null)
                throw new RejectedException($"article inconnu dans Sage : {articleRef}");

            line = (IBODocumentVenteLigne3)document.FactoryDocumentLigne.Create();
            line.SetDefaultArticle(article, (double)quantity);
            line.DL_PrixUnitaire = (double)unitPriceExclTax;
            if (discountExclTax == 0)
            {
                line.Write();
                return;
            }

            // Remise répartie (PrestaShop) : écrite en remise de ligne, en montant, pour garder le prix d'origine visible.
            // Le taux de TVA reste celui de l'article de la ligne : c'est ce qui rend la remise juste par taux.
            var expected = Math.Round(quantity * unitPriceExclTax - discountExclTax, 2, MidpointRounding.AwayFromZero);
            SetLineDiscount(line, RemiseType.RemiseTypeMontant, (double)discountExclTax);
            line.Write();

            // Le sens exact de la remise « montant » (par ligne ou par unité) dépend de la version de Sage : on contrôle
            // le montant HT obtenu. S'il ne correspond pas, la remise est retirée et le prix unitaire passé en net :
            // le libellé de remise disparaît, mais le montant et la TVA de la ligne restent justes.
            line.Read();
            if (Math.Abs((decimal)line.DL_MontantHT - expected) > 0.005m)
            {
                SetLineDiscount(line, RemiseType.RemiseTypeMontant, 0d);
                line.DL_PrixUnitaire = (double)Math.Round(expected / quantity, 4, MidpointRounding.AwayFromZero);
                line.Write();
            }
        }
        finally
        {
            Release(line, article);
        }
    }

    private static void SetLineDiscount(IBODocumentVenteLigne3 line, RemiseType type, double value)
    {
        var remise = line.Remise;
        var element = remise.get_Remise(1);
        element.REM_Type = type;
        element.REM_Valeur = value;
        remise.set_Remise(1, element);
        line.Remise = remise;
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

        client.Write();
        return client;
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

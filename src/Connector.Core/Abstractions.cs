namespace Connector.Core;

public sealed record UpsertResult(string ExternalId, bool Created);

public sealed record Rejection(string Key, string Reason);

public sealed record CustomerBatch(IReadOnlyList<Customer> Customers, IReadOnlyList<Rejection> Rejections);

/// <summary>Erreur métier : l'élément ne peut pas être traité tel quel (article inconnu, données invalides...).</summary>
public sealed class RejectedException(string message) : Exception(message);

// ---- Côté Sage (référentiel) ------------------------------------------------------------------

public interface IProductSource
{
    Task<IReadOnlyList<Product>> GetProductsAsync(CancellationToken ct);
}

public interface ICustomerSource
{
    Task<CustomerBatch> GetCustomersAsync(CancellationToken ct);
}

/// <summary>Requêtes de recherche en lecture (SQL) utilisées par le flux commandes.</summary>
public interface IReferentialLookup
{
    /// <summary>Numéro de la pièce de vente dont DO_Ref = reference, ou null. Sert à l'idempotence.</summary>
    Task<string?> FindDocumentNumberByReferenceAsync(string reference, CancellationToken ct);

    /// <summary>
    /// Numéro de la pièce de vente dont DO_NoWeb (numéro de commande web) = webNumber, ou null. Clé d'idempotence principale :
    /// contrairement à DO_Ref, la zone est réservée aux commandes web et n'est pas modifiée par les utilisateurs.
    /// </summary>
    Task<string?> FindDocumentNumberByWebNumberAsync(string webNumber, CancellationToken ct);

    /// <summary>Numéro (CT_Num) du client dont l'e-mail correspond, ou null.</summary>
    Task<string?> FindCustomerNumberByEmailAsync(string email, CancellationToken ct);

    /// <summary>
    /// Numéro du client professionnel dont le SIRET (14 chiffres, normalisé) correspond, ou null.
    /// Lève RejectedException si plusieurs clients ont ce SIRET (on ne devine pas lequel choisir).
    /// </summary>
    Task<string?> FindCustomerNumberBySiretAsync(string siret, CancellationToken ct);

    /// <summary>Numéro du client dont le numéro de TVA intracommunautaire (sans espaces, casse ignorée) correspond, ou null.</summary>
    Task<string?> FindCustomerNumberByVatAsync(string vatNumber, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>Total TTC (DO_TotalTTC) d'une pièce de vente, lu après création pour contrôler les totaux.</summary>
    Task<decimal?> GetDocumentTotalInclTaxAsync(string documentNumber, CancellationToken ct);
}

/// <summary>Un mode de règlement du référentiel (pour Sage : une ligne de la table des modes de règlement).</summary>
public sealed record PaymentMode(string Id, string Label);

public interface IPaymentModeSource
{
    Task<IReadOnlyList<PaymentMode>> GetPaymentModesAsync(CancellationToken ct);
}

/// <summary>Règlement (acompte) à enregistrer sur la pièce, avec le mode de règlement du référentiel.</summary>
public sealed record PaymentRequest(PaymentMode Mode, decimal Amount, DateTime Date, string? Reference);

/// <param name="Order">Commande boutique.</param>
/// <param name="DocumentReference">Référence à porter dans DO_Ref (clé d'idempotence).</param>
/// <param name="CustomerNumber">Numéro client Sage à utiliser (ou à créer si CustomerToCreate est renseigné).</param>
/// <param name="CustomerToCreate">Client à créer dans Sage avant le document, sinon null.</param>
/// <param name="Payment">Règlement à enregistrer (commande payée en ligne), sinon null.</param>
/// <param name="DocumentType">Type de pièce à créer si différent du réglage général (ex. B2B), sinon null.</param>
/// <param name="WebNumber">Valeur à écrire dans DO_NoWeb (numéro de commande web), sinon null.</param>
public sealed record OrderSinkRequest(
    Order Order,
    string DocumentReference,
    string CustomerNumber,
    Customer? CustomerToCreate,
    PaymentRequest? Payment = null,
    string? DocumentType = null,
    string? WebNumber = null);

/// <param name="PaymentWarning">Renseigné si le document est créé mais que le règlement n'a pas pu être enregistré.</param>
public sealed record OrderSinkResult(string DocumentNumber, decimal? TotalInclTax, bool PaymentRecorded = false, string? PaymentWarning = null);

/// <summary>Écriture d'un document de vente dans Sage. Implémentée avec les Objets métiers.</summary>
public interface IOrderSink
{
    Task<OrderSinkResult> CreateOrderAsync(OrderSinkRequest request, CancellationToken ct);
}

public enum SettlementState
{
    /// <summary>Pas encore de facture pour cette commande : rien à constater.</summary>
    NotInvoiced,
    /// <summary>Facture émise, solde restant dû.</summary>
    Open,
    /// <summary>Facture entièrement réglée.</summary>
    Settled
}

public sealed record Settlement(SettlementState State, string? InvoiceNumber);

/// <summary>Suivi du règlement des pièces d'une commande (lecture seule), pour les clients payant à échéance.</summary>
public interface ISettlementLookup
{
    Task<Settlement> GetSettlementAsync(string documentReference, CancellationToken ct);
}

/// <param name="Number">Numéro de la facture.</param>
/// <param name="RecipientEmail">E-mail du client facturé, tel que tenu dans le référentiel.</param>
public sealed record InvoiceInfo(string Number, DateTime Date, string CustomerNumber, string? CustomerName, string? RecipientEmail, decimal? TotalInclTax);

public sealed record InvoiceFile(string FileName, byte[] Content);

/// <summary>Factures émises dans le référentiel et leur fichier (PDF).</summary>
public interface IInvoiceSource
{
    /// <summary>Facture émise à partir de la commande de référence donnée (DO_Ref), ou null si elle n'existe pas encore.</summary>
    Task<InvoiceInfo?> FindInvoiceAsync(string documentReference, CancellationToken ct);

    /// <summary>Fichier de la facture, ou null s'il n'est pas (encore) disponible.</summary>
    Task<InvoiceFile?> GetInvoiceFileAsync(InvoiceInfo invoice, CancellationToken ct);
}

/// <summary>Remise de la facture au client (e-mail par défaut). Indépendante de la boutique.</summary>
public interface IInvoiceSender
{
    Task SendAsync(InvoiceInfo invoice, InvoiceFile file, CancellationToken ct);
}

// ---- Côté boutique -----------------------------------------------------------------------------

public interface IProductPublisher
{
    Task<UpsertResult> UpsertAsync(Product product, string? knownExternalId, CancellationToken ct);

    /// <summary>Retire de la vente un produit qui n'est plus à publier (brouillon, jamais supprimé). False : non géré ou introuvable.</summary>
    Task<bool> UnpublishAsync(string externalId, CancellationToken ct) => Task.FromResult(false);
}

public interface ICustomerPublisher
{
    Task<UpsertResult> UpsertAsync(Customer customer, string? knownExternalId, CancellationToken ct);
}

public interface IOrderSource
{
    /// <summary>Commandes à importer (statuts configurés, pas encore marquées comme importées).</summary>
    Task<IReadOnlyList<Order>> GetPendingOrdersAsync(int max, CancellationToken ct);

    /// <summary>Marque la commande comme importée (méta-donnée, note, statut éventuel). Doit être idempotent.</summary>
    Task MarkImportedAsync(Order order, string sageDocumentNumber, string? warning, CancellationToken ct);
}

/// <summary>Un moyen de paiement tel que la boutique le désigne (identifiant technique + libellé).</summary>
public sealed record ShopPaymentMethod(string Id, string Label);

public interface IPaymentMethodSource
{
    /// <summary>Moyens de paiement connus de la boutique (liste de la boutique, ou à défaut ceux vus sur les commandes récentes).</summary>
    Task<IReadOnlyList<ShopPaymentMethod>> GetPaymentMethodsAsync(CancellationToken ct);
}

/// <summary>Constate dans la boutique qu'une commande à échéance a été réglée. Doit être idempotent.</summary>
public interface IPaymentStatusSink
{
    Task MarkPaidAsync(string externalOrderId, string invoiceNumber, CancellationToken ct);
}

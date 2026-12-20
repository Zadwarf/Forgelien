using System.Text.RegularExpressions;
using Connector.Core;
using Connector.Core.Configuration;

namespace Connector.Engine;

/// <summary>
/// Commandes boutique vers documents de vente Sage.
/// Garanties : une commande n'est jamais créée deux fois (correspondance locale + recherche de DO_Ref dans Sage),
/// et un échec sur une commande n'empêche pas le traitement des suivantes.
///
/// Idempotence : le numéro de commande web (préfixe boutique + numéro) est écrit dans DO_NoWeb et sert de clé de recherche
/// (Orders.IdempotenceField = DO_NoWeb, défaut) ; DO_Ref reste informatif et peut être modifié dans Sage sans provoquer de doublon.
/// File de réessai : une commande en échec est réessayée avec un délai croissant (Orders.Retry) ; la raison, lisible par le
/// client, est conservée. Elle passe « action requise » après plusieurs essais mais n'est jamais abandonnée, et quitte la file
/// dès qu'elle est importée ou qu'elle n'est plus à importer (annulée dans la boutique).
///
/// Particuliers et professionnels : si Orders.B2B.Enabled, une commande dont l'acheteur a un SIRET est rattachée au client
/// Sage portant ce SIRET, et peut être importée sans paiement (paiement à échéance) ; les commandes de particuliers
/// non payées ne sont jamais importées.
/// Règlements : si Orders.Payments.Enabled, le moyen de paiement de la boutique est converti en mode de règlement Sage et un
/// règlement du montant payé est enregistré avec le document.
/// </summary>
public sealed class OrderImportFlow(
    IOrderSource shop,
    IOrderSink writer,
    IReferentialLookup lookup,
    IIdMap map,
    IJournal journal,
    OrderFlowConfig config,
    string platform,
    IPaymentModeSource? paymentModes = null,
    bool trackInvoices = false,
    IRetryStore? retries = null,
    Func<DateTime>? utcNow = null)
{
    public const string FlowName = "commandes";

    /// <summary>Références des articles des commandes importées pendant ce passage (stock à renvoyer à la boutique).</summary>
    public HashSet<string> ImportedSkus { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Entité de correspondance des commandes importées (clé : numéro de pièce Sage).</summary>
    public const string OrderEntity = "order";

    /// <summary>Commandes professionnelles importées sans paiement, en attente de règlement (clé : DO_Ref, état « open » puis « paid »).</summary>
    public const string OpenSettlementEntity = "b2b-open";

    /// <summary>Factures à envoyer (clé : DO_Ref, état « pending » puis « sent »).</summary>
    public const string InvoiceEntity = "invoice";

    /// <summary>
    /// Décision prise dans l'administration pour une commande en attente faute de client connu (clé : numéro de commande,
    /// valeur dans Hash) : un numéro client Sage existant, <see cref="CreateCustomerDecision"/> ou <see cref="IgnoreDecision"/>.
    /// </summary>
    public const string CustomerDecisionEntity = "customer-decision";
    public const string CreateCustomerDecision = "*CREER*";
    public const string IgnoreDecision = "*IGNORER*";

    private const int MaxRefLength = 17;   // longueur de DO_Ref dans Sage

    private IReadOnlyList<PaymentMode>? _sageModes;
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);

    public async Task<FlowReport> RunAsync(bool dryRun, CancellationToken ct)
    {
        var report = new FlowReport(FlowName);
        var breaker = new CircuitBreaker(5);

        var orders = await shop.GetPendingOrdersAsync(config.MaxOrdersPerRun, ct);
        journal.Write(JournalLevel.Info, FlowName, "", $"{orders.Count} commande(s) à traiter.");

        var stopped = false;
        foreach (var order in orders)
        {
            ct.ThrowIfCancellationRequested();
            var key = order.Number;

            // En attente de son prochain essai : pas de nouvelle tentative, pas de bruit au journal.
            if (!dryRun && retries is not null)
            {
                var pending = await retries.GetAsync(platform, FlowName, key, ct);
                if (pending is not null && pending.NextUtc > _now())
                {
                    report.Skipped++;
                    continue;
                }
            }

            try
            {
                var reference = BuildReference(order);
                var buyer = order.BuyerOrConsumer;
                var isB2B = config.B2B.Enabled && IsBusiness(order);

                // 1) Déjà importée selon la correspondance locale, ou déjà présente dans Sage
                //    (plantage entre la création du document et l'écriture de la correspondance).
                var existing = await map.GetByExternalIdAsync(platform, OrderEntity, order.ExternalId, ct);
                var documentNumber = existing?.SageId;
                if (documentNumber is null && UseWebNumber)
                    documentNumber = await lookup.FindDocumentNumberByWebNumberAsync(reference, ct);
                documentNumber ??= await lookup.FindDocumentNumberByReferenceAsync(reference, ct);

                if (documentNumber is not null)
                {
                    journal.Write(JournalLevel.Info, FlowName, key, $"Déjà dans le référentiel (pièce {documentNumber}), marquage de la commande.");
                    if (!dryRun)
                    {
                        await SaveOrderMapAsync(order, documentNumber, ct);
                        await shop.MarkImportedAsync(order, documentNumber, null, ct);
                        await ResolveRetryAsync(key, ct);
                    }
                    report.Skipped++;
                    continue;
                }

                // 2) Commande non payée : seuls les professionnels à échéance sont importés. Les autres restent en attente
                //    dans la boutique (sans trace au journal : elles seraient relues, donc signalées, à chaque passage).
                if (!order.IsPaid && !(isB2B && config.B2B.ImportUnpaid))
                {
                    report.Skipped++;
                    continue;
                }

                // 3) Décision de l'administration pour une commande en attente de client : ignorée, ou client imposé.
                var decision = (await map.GetBySageIdAsync(platform, CustomerDecisionEntity, order.Number, ct))?.Hash;
                if (decision == IgnoreDecision)
                {
                    if (!dryRun) await ResolveRetryAsync(key, ct);
                    report.Skipped++;
                    continue;
                }

                // 4) Validation métier avant toute écriture.
                Validate(order);
                var (customerNumber, customerToCreate) = await ResolveCustomerAsync(order, isB2B, decision, ct);
                var payment = await ResolvePaymentAsync(order, ct);
                var documentType = isB2B ? config.B2B.DocumentType : null;

                if (dryRun)
                {
                    journal.Write(JournalLevel.Info, FlowName, key,
                        $"[simulation] créerait {documentType ?? config.DocumentType} {reference} pour le client {customerNumber}" +
                        (isB2B ? $" (professionnel, SIRET {buyer.Siret})" : "") +
                        (customerToCreate is null ? "" : " (client à créer)") +
                        $", {order.Lines.Count} ligne(s), total {order.TotalInclTax:0.00} TTC" +
                        (payment is null
                            ? (order.IsPaid ? "" : ", sans règlement (paiement à échéance)")
                            : $", règlement {payment.Amount:0.00} en « {payment.Mode.Label} »") + ".");
                    report.Skipped++;
                    continue;
                }

                // 4) Écriture dans le référentiel, puis correspondance immédiatement après.
                var result = await writer.CreateOrderAsync(
                    new OrderSinkRequest(order, reference, customerNumber, customerToCreate, payment, documentType,
                        UseWebNumber ? reference : null), ct);
                await SaveOrderMapAsync(order, result.DocumentNumber, ct);
                await ResolveRetryAsync(key, ct);

                // Client créé, ou rattaché à la main dans l'administration : les commandes suivantes de ce compte y vont directement.
                if ((customerToCreate is not null || (decision is not null && decision != CreateCustomerDecision)) && order.ExternalCustomerId is not null)
                {
                    await map.SaveAsync(new MapEntry(platform, "customer", customerNumber, order.ExternalCustomerId, null, DateTime.UtcNow), ct);
                }

                // Suivi ultérieur : règlement à constater dans la boutique, facture à envoyer. Écrit tout de suite après le
                // document : un plantage plus tard ne les fait pas perdre.
                if (!order.IsPaid && isB2B && config.B2B.TrackSettlement)
                    await map.SaveAsync(new MapEntry(platform, OpenSettlementEntity, reference, order.ExternalId, "open", DateTime.UtcNow), ct);
                if (trackInvoices)
                    await map.SaveAsync(new MapEntry(platform, InvoiceEntity, reference, order.ExternalId, "pending", DateTime.UtcNow), ct);

                // 5) Contrôle de cohérence des totaux (écarts d'arrondi de TVA tolérés).
                var warnings = new List<string>();
                if (result.PaymentWarning is not null)
                {
                    warnings.Add(result.PaymentWarning);
                    journal.Write(JournalLevel.Warning, FlowName, key, $"Pièce {result.DocumentNumber} : {result.PaymentWarning}.");
                }
                try
                {
                    var sageTotal = result.TotalInclTax ?? await lookup.GetDocumentTotalInclTaxAsync(result.DocumentNumber, ct);
                    if (sageTotal is { } total && Math.Abs(total - order.TotalInclTax) > config.TotalTolerance)
                    {
                        var text = $"total Sage {total:0.00} différent du total boutique {order.TotalInclTax:0.00}";
                        warnings.Add(text);
                        journal.Write(JournalLevel.Warning, FlowName, key, $"Pièce {result.DocumentNumber} : {text}.");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Le document est créé : un contrôle impossible ne doit pas faire échouer la commande.
                    journal.Write(JournalLevel.Warning, FlowName, key,
                        $"Pièce {result.DocumentNumber} : contrôle du total impossible ({Errors.Describe(ex)}).");
                }
                var warning = warnings.Count == 0 ? null : string.Join(" ; ", warnings);

                journal.Write(JournalLevel.Info, FlowName, key,
                    $"Importée : pièce {result.DocumentNumber}" + (result.PaymentRecorded ? " (règlement enregistré)." : "."));
                report.Created++;
                breaker.Success();
                foreach (var line in order.Lines)
                    if (!string.IsNullOrWhiteSpace(line.Sku)) ImportedSkus.Add(line.Sku.Trim());

                // 6) Marquage côté boutique. Un échec ici n'annule rien : la correspondance existe déjà,
                //    la commande sera simplement re-marquée au prochain passage.
                try
                {
                    await shop.MarkImportedAsync(order, result.DocumentNumber, warning, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    journal.Write(JournalLevel.Warning, FlowName, key,
                        $"Pièce {result.DocumentNumber} créée mais marquage de la commande en échec : {Errors.Describe(ex)}");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                report.Errors++;
                var reason = Errors.Describe(ex);
                journal.Write(JournalLevel.Error, FlowName, key, reason);
                if (!dryRun) await RecordFailureAsync(order, ex is RejectedException ? reason : "Erreur technique : " + reason, ct);
                if (ex is not RejectedException && breaker.Failure())
                {
                    journal.Write(JournalLevel.Error, FlowName, "", "Trop d'erreurs consécutives : arrêt du flux.");
                    stopped = true;
                    break;
                }
            }
        }

        // Une commande en file qui n'est plus renvoyée par la boutique (annulée, traitée à la main) quitte la file.
        // Seulement si la boutique a pu tout renvoyer : avec la limite par passage, une commande absente n'est pas forcément partie.
        if (!dryRun && !stopped && retries is not null && orders.Count < config.MaxOrdersPerRun)
        {
            var returned = orders.Select(o => o.Number).ToHashSet();
            foreach (var entry in await retries.ListAsync(platform, FlowName, ct))
            {
                if (returned.Contains(entry.Key)) continue;
                await retries.RemoveAsync(platform, FlowName, entry.Key, ct);
                journal.Write(JournalLevel.Info, FlowName, entry.Key, "Plus à importer (annulée ou traitée ailleurs) : retirée de la file de réessai.");
            }
        }

        return report;
    }

    private bool UseWebNumber => config.IdempotenceField == "DO_NoWeb";

    /// <summary>Enregistre l'échec : nombre d'essais, raison lisible, prochain essai (délais croissants), alerte « action requise ».</summary>
    private async Task RecordFailureAsync(Order order, string reason, CancellationToken ct)
    {
        if (retries is null) return;
        try
        {
            var now = _now();
            var previous = await retries.GetAsync(platform, FlowName, order.Number, ct);
            var attempts = (previous?.Attempts ?? 0) + 1;
            var delays = config.Retry.BackoffMinutes;
            var delay = delays[Math.Min(attempts - 1, delays.Count - 1)];
            var actionRequired = attempts >= config.Retry.ActionRequiredAfterAttempts;

            await retries.SaveAsync(new RetryEntry(platform, FlowName, order.Number, order.ExternalId, attempts, reason,
                previous?.FirstUtc ?? now, now, now.AddMinutes(delay), actionRequired), ct);

            if (actionRequired && previous?.ActionRequired != true)
                journal.Write(JournalLevel.Error, FlowName, order.Number,
                    $"ACTION REQUISE après {attempts} essais : {reason}. La commande reste en file et sera réessayée dès qu'elle sera corrigée.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // La file est une aide : son échec ne doit pas masquer l'erreur d'origine.
            journal.Write(JournalLevel.Warning, FlowName, order.Number, $"File de réessai non mise à jour : {Errors.Describe(ex)}");
        }
    }

    private async Task ResolveRetryAsync(string key, CancellationToken ct)
    {
        if (retries is null) return;
        var entry = await retries.GetAsync(platform, FlowName, key, ct);
        if (entry is null) return;
        await retries.RemoveAsync(platform, FlowName, key, ct);
        journal.Write(JournalLevel.Info, FlowName, key, $"Commande corrigée après {entry.Attempts} essai(s) : retirée de la file de réessai.");
    }

    private Task SaveOrderMapAsync(Order order, string documentNumber, CancellationToken ct) =>
        map.SaveAsync(new MapEntry(platform, OrderEntity, documentNumber, order.ExternalId, null, DateTime.UtcNow), ct);

    private string BuildReference(Order order)
    {
        var reference = config.DocumentRefPrefix + order.Number;
        if (reference.Length > MaxRefLength)
            throw new RejectedException($"référence {reference} trop longue pour DO_Ref ({MaxRefLength} caractères max)");
        return reference;
    }

    private void Validate(Order order)
    {
        if (order.Lines.Count == 0)
            throw new RejectedException("commande sans ligne");

        var noSku = order.Lines.FirstOrDefault(l => l.Kind == OrderLineKind.Product && l.Sku is null);
        if (noSku is not null)
            throw new RejectedException($"ligne sans SKU : « {noSku.Name} » (le SKU boutique doit être la référence article Sage)");

        if (order.Lines.Any(l => l.Kind == OrderLineKind.Fee) && string.IsNullOrWhiteSpace(config.FeeArticleRef))
            throw new RejectedException("la commande a des frais additionnels mais Orders.FeeArticleRef n'est pas configuré");

        if (order.ShippingExclTax != 0 && string.IsNullOrWhiteSpace(config.ShippingArticleRef))
            throw new RejectedException("la commande a des frais de port mais Orders.ShippingArticleRef n'est pas configuré");
    }

    /// <summary>
    /// Mode de règlement et montant du règlement à enregistrer, ou null (paiement non géré, commande non payée, ou
    /// enregistrement désactivé). Le moyen de paiement est contrôlé même si RecordPayment est désactivé.
    /// </summary>
    private async Task<PaymentRequest?> ResolvePaymentAsync(Order order, CancellationToken ct)
    {
        if (!config.Payments.Enabled || !order.IsPaid) return null;

        _sageModes ??= await (paymentModes ?? throw new InvalidOperationException("Orders.Payments est activé mais le référentiel ne fournit pas les modes de règlement."))
            .GetPaymentModesAsync(ct);
        var mode = PaymentMapper.Resolve(order, config.Payments, _sageModes);

        if (!config.Payments.RecordPayment) return null;

        var amount = order.AmountPaid ?? order.TotalInclTax;
        if (amount <= 0) return null;
        return new PaymentRequest(mode, amount, order.Date, order.TransactionReference);
    }

    /// <summary>Commande de professionnel selon la règle Orders.B2B.Detection (SIRET ; SIRET ou TVA ; ou aussi raison sociale).</summary>
    private bool IsBusiness(Order order)
    {
        var buyer = order.BuyerOrConsumer;
        var hasSiret = buyer.Siret is not null;
        var hasVat = !string.IsNullOrWhiteSpace(buyer.VatNumber);
        return config.B2B.Detection switch
        {
            "SiretOuTva" => hasSiret || hasVat,
            "SiretTvaOuSociete" => hasSiret || hasVat || !string.IsNullOrWhiteSpace(order.Billing.Company),
            _ => hasSiret
        };
    }

    private async Task<(string Number, Customer? ToCreate)> ResolveCustomerAsync(Order order, bool isB2B, string? decision, CancellationToken ct)
    {
        // Client imposé depuis l'administration pour cette commande (commande en attente de contrôle).
        if (decision is not null && decision != CreateCustomerDecision) return (decision, null);
        var forceCreate = decision == CreateCustomerDecision;

        // Professionnel : SIRET, puis n° de TVA, puis compte boutique déjà relié. Inconnu : en attente de contrôle, sauf si
        // la création est autorisée (B2B.CreateCustomerIfMissing ou décision de l'administration) : la fiche d'un client en
        // compte (conditions, encours, représentant) appartient à Sage.
        if (isB2B)
        {
            var buyer = order.BuyerOrConsumer;
            if (buyer.Siret is { } siret && await lookup.FindCustomerNumberBySiretAsync(siret, ct) is { } bySiret) return (bySiret, null);
            if (!string.IsNullOrWhiteSpace(buyer.VatNumber) && await lookup.FindCustomerNumberByVatAsync(buyer.VatNumber, ct) is { } byVat) return (byVat, null);
            if (await KnownAccountAsync(order, ct) is { } known) return (known, null);

            if (!config.B2B.CreateCustomerIfMissing && !forceCreate)
                throw new RejectedException("client professionnel inconnu de Sage (" + Identity(order) + ") : en attente de contrôle. " +
                                            "Dans l'administration : rattacher à un client existant, créer le client ou ignorer la commande.");
            var number = BuildCustomerNumber(order, config.B2B.CustomerNumberPrefix);
            return (number, BuildCustomer(order, number, order.CustomerEmail ?? "", business: true));
        }

        if (config.ClientMode == "Unique")
            return (config.WebCustomerNumber, null);

        // Mode « un client par compte boutique » : correspondance connue, puis e-mail dans Sage, puis invité ou création.
        if (await KnownAccountAsync(order, ct) is { } account) return (account, null);

        var email = order.CustomerEmail;
        if (!string.IsNullOrWhiteSpace(email) && await lookup.FindCustomerNumberByEmailAsync(email, ct) is { } byEmail)
            return (byEmail, null);

        if (order.ExternalCustomerId is null && config.GuestsOnWebCustomer)
            return (config.WebCustomerNumber, null);

        if (string.IsNullOrWhiteSpace(email))
            throw new RejectedException("commande sans e-mail acheteur (impossible de rapprocher le client Sage)");

        if (!config.CreateCustomerIfMissing && !forceCreate)
            throw new RejectedException($"client introuvable dans Sage pour {email} : en attente de contrôle. " +
                                        "Dans l'administration : rattacher à un client existant, créer le client ou ignorer la commande.");

        var created = BuildCustomerNumber(order, config.CustomerNumberPrefix);
        return (created, BuildCustomer(order, created, email, business: false));
    }

    private async Task<string?> KnownAccountAsync(Order order, CancellationToken ct) =>
        order.ExternalCustomerId is null ? null : (await map.GetByExternalIdAsync(platform, "customer", order.ExternalCustomerId, ct))?.SageId;

    private static string Identity(Order order)
    {
        var buyer = order.BuyerOrConsumer;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(order.Billing.Company)) parts.Add(order.Billing.Company!.Trim());
        if (buyer.Siret is not null) parts.Add("SIRET " + buyer.Siret);
        if (!string.IsNullOrWhiteSpace(buyer.VatNumber)) parts.Add("TVA " + buyer.VatNumber);
        if (!string.IsNullOrWhiteSpace(order.CustomerEmail)) parts.Add(order.CustomerEmail!);
        return parts.Count == 0 ? "sans identifiant" : string.Join(", ", parts);
    }

    /// <summary>CT_Num = préfixe + identifiant du compte boutique, ou G + numéro de commande pour un invité (17 caractères max).</summary>
    private static string BuildCustomerNumber(Order order, string prefix)
    {
        var suffix = order.ExternalCustomerId ?? ("G" + order.ExternalId);
        var raw = (prefix + suffix).ToUpperInvariant();
        var number = Regex.Replace(raw, "[^A-Z0-9]", "");
        return number.Length > 17 ? number[..17] : number;
    }

    private Customer BuildCustomer(Order order, string number, string email, bool business)
    {
        var billing = order.Billing with
        {
            CountryIso2 = order.Billing.CountryIso2 ?? config.DefaultCountryIso2,
            Email = email
        };
        var buyer = order.BuyerOrConsumer;
        return new Customer(number, email, billing.FirstName, billing.LastName, billing.Company,
            business ? buyer.VatNumber : null, billing, order.Shipping, business ? buyer.Siret : null, IsBusiness: business);
    }
}

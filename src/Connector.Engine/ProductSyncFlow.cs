using Connector.Core;

namespace Connector.Engine;

/// <summary>Articles Sage vers boutique : crée ou met à jour les produits qui ont changé depuis la dernière synchronisation.</summary>
public sealed class ProductSyncFlow(
    IProductSource source,
    IProductPublisher publisher,
    IIdMap map,
    IJournal journal,
    string platform,
    bool unpublishRemoved = false)
{
    public const string FlowName = "articles";
    private const string Entity = "product";

    /// <param name="onlySkus">Si renseigné, seuls ces articles sont traités (stock après l'import de commandes).</param>
    public async Task<FlowReport> RunAsync(bool dryRun, bool force, CancellationToken ct, IReadOnlySet<string>? onlySkus = null)
    {
        var report = new FlowReport(FlowName);
        var breaker = new CircuitBreaker();

        var products = await source.GetProductsAsync(ct);
        // Une commande porte la référence de la variante vendue (énuméré, conditionnement) : on relit le produit qui la contient.
        if (onlySkus is not null)
            products = products.Where(p => onlySkus.Contains(p.Sku) || (p.Variants?.Any(v => onlySkus.Contains(v.Sku)) ?? false)).ToList();
        journal.Write(JournalLevel.Info, FlowName, "", onlySkus is null
            ? $"{products.Count} article(s) lus dans Sage."
            : $"Stock après import des commandes : {products.Count} article(s) relus dans Sage.");

        foreach (var product in products)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var hash = Hasher.Compute(product);
                var entry = await map.GetBySageIdAsync(platform, Entity, product.Sku, ct);

                if (!force && entry?.Hash == hash)
                {
                    report.Unchanged++;
                    continue;
                }

                if (dryRun)
                {
                    journal.Write(JournalLevel.Info, FlowName, product.Sku,
                        entry is null ? "[simulation] serait créé ou rattaché" : "[simulation] serait mis à jour");
                    report.Skipped++;
                    continue;
                }

                var result = await publisher.UpsertAsync(product, entry?.ExternalId, ct);
                await map.SaveAsync(new MapEntry(platform, Entity, product.Sku, result.ExternalId, hash, DateTime.UtcNow), ct);

                if (entry?.Hash == RemovedHash)
                    journal.Write(JournalLevel.Info, FlowName, product.Sku, "de nouveau à publier dans Sage : fiche remise à jour, laissée en brouillon dans la boutique (à republier)");
                if (result.Created) report.Created++; else report.Updated++;
                breaker.Success();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                report.Errors++;
                journal.Write(JournalLevel.Error, FlowName, product.Sku, Errors.Describe(ex));
                if (ex is not RejectedException && breaker.Failure())
                {
                    journal.Write(JournalLevel.Error, FlowName, "", "Trop d'erreurs consécutives : arrêt du flux.");
                    break;
                }
            }
        }

        if (unpublishRemoved && onlySkus is null && !dryRun)
            await UnpublishRemovedAsync(products, report, ct);

        return report;
    }

    /// <summary>Marque des produits retirés de la boutique (le hash ne correspond à aucun état d'article).</summary>
    public const string RemovedHash = "retiré";

    /// <summary>
    /// Articles publiés auparavant et qui ne sont plus à publier (mis en sommeil, décochés « publié », exclus) :
    /// repassés en brouillon. Garde-fou : rien n'est retiré si Sage ne renvoie aucun article ou si plus d'un quart
    /// du catalogue disparaîtrait d'un coup (filtre mal réglé, base restaurée...).
    /// </summary>
    private async Task UnpublishRemovedAsync(IReadOnlyList<Product> products, FlowReport report, CancellationToken ct)
    {
        if (products.Count == 0) return;
        var current = new HashSet<string>(products.Select(p => p.Sku), StringComparer.OrdinalIgnoreCase);
        var known = await map.ListAsync(platform, Entity, null, 1_000_000, ct);
        var gone = known.Where(e => e.Hash != RemovedHash && !current.Contains(e.SageId)).ToList();
        if (gone.Count == 0) return;

        var published = known.Count(e => e.Hash != RemovedHash);
        if (gone.Count > Math.Max(5, published / 4))
        {
            journal.Write(JournalLevel.Warning, FlowName, "",
                $"{gone.Count} article(s) publiés ne sont plus renvoyés par Sage : trop pour les retirer automatiquement. " +
                "Vérifiez les filtres d'articles (publiés, sommeil, exclusions) ; rien n'a été retiré de la boutique.");
            return;
        }

        foreach (var entry in gone)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!await publisher.UnpublishAsync(entry.ExternalId, ct)) continue;
                await map.SaveAsync(entry with { Hash = RemovedHash, UpdatedUtc = DateTime.UtcNow }, ct);
                report.Updated++;
                journal.Write(JournalLevel.Info, FlowName, entry.SageId,
                    "n'est plus à publier (sommeil, non publié ou exclu dans Sage) : repassé en brouillon dans la boutique");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                report.Errors++;
                journal.Write(JournalLevel.Error, FlowName, entry.SageId, "retrait de la boutique impossible : " + Errors.Describe(ex));
            }
        }
    }
}

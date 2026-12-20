using Connector.Core;

namespace Connector.Engine;

/// <summary>Articles Sage vers boutique : crée ou met à jour les produits qui ont changé depuis la dernière synchronisation.</summary>
public sealed class ProductSyncFlow(
    IProductSource source,
    IProductPublisher publisher,
    IIdMap map,
    IJournal journal,
    string platform)
{
    public const string FlowName = "articles";
    private const string Entity = "product";

    /// <param name="onlySkus">Si renseigné, seuls ces articles sont traités (stock après l'import de commandes).</param>
    public async Task<FlowReport> RunAsync(bool dryRun, bool force, CancellationToken ct, IReadOnlySet<string>? onlySkus = null)
    {
        var report = new FlowReport(FlowName);
        var breaker = new CircuitBreaker();

        var products = await source.GetProductsAsync(ct);
        if (onlySkus is not null) products = products.Where(p => onlySkus.Contains(p.Sku)).ToList();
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

        return report;
    }
}

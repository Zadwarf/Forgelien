using Connector.Core;
using Connector.Core.Configuration;

namespace Connector.Engine;

/// <summary>
/// Suivi des règlements des commandes professionnelles importées sans paiement (paiement à échéance) : quand la facture
/// Sage est entièrement réglée, la commande est marquée payée dans la boutique. Lecture seule côté Sage.
/// </summary>
public sealed class SettlementFlow(
    ISettlementLookup settlements,
    IPaymentStatusSink shop,
    IIdMap map,
    IJournal journal,
    string platform,
    int maxPerRun = 100)
{
    public const string FlowName = "reglements";

    public async Task<FlowReport> RunAsync(bool dryRun, CancellationToken ct)
    {
        var report = new FlowReport(FlowName);
        var breaker = new CircuitBreaker(5);

        var open = await map.ListAsync(platform, OrderImportFlow.OpenSettlementEntity, "open", maxPerRun, ct);
        journal.Write(JournalLevel.Info, FlowName, "", $"{open.Count} commande(s) en attente de règlement.");

        foreach (var entry in open)
        {
            ct.ThrowIfCancellationRequested();
            var reference = entry.SageId;
            try
            {
                var settlement = await settlements.GetSettlementAsync(reference, ct);
                if (settlement.State != SettlementState.Settled)
                {
                    report.Unchanged++;
                    continue;
                }

                if (dryRun)
                {
                    journal.Write(JournalLevel.Info, FlowName, reference,
                        $"[simulation] marquerait la commande {entry.ExternalId} payée (facture {settlement.InvoiceNumber}).");
                    report.Skipped++;
                    continue;
                }

                await shop.MarkPaidAsync(entry.ExternalId, settlement.InvoiceNumber ?? "", ct);
                await map.SaveAsync(entry with { Hash = "paid", UpdatedUtc = DateTime.UtcNow }, ct);
                journal.Write(JournalLevel.Info, FlowName, reference, $"Commande {entry.ExternalId} marquée payée (facture {settlement.InvoiceNumber}).");
                report.Updated++;
                breaker.Success();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                report.Errors++;
                journal.Write(JournalLevel.Error, FlowName, reference, Errors.Describe(ex));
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

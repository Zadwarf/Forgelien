using Connector.Core;

namespace Connector.Engine;

/// <summary>
/// Envoi des factures : pour chaque commande importée dont la facture n'est pas partie, cherche la facture émise dans
/// Sage (par DO_Ref de la commande), récupère son PDF et l'envoie. Une facture non encore émise ou sans fichier est
/// simplement reprise au passage suivant. L'état « sent » n'est écrit qu'après un envoi réussi.
/// </summary>
public sealed class InvoiceFlow(
    IInvoiceSource source,
    IInvoiceSender sender,
    IIdMap map,
    IJournal journal,
    string platform,
    int maxPerRun = 50)
{
    public const string FlowName = "factures";

    public async Task<FlowReport> RunAsync(bool dryRun, CancellationToken ct)
    {
        var report = new FlowReport(FlowName);
        var breaker = new CircuitBreaker(5);

        var pending = await map.ListAsync(platform, OrderImportFlow.InvoiceEntity, "pending", maxPerRun, ct);
        journal.Write(JournalLevel.Info, FlowName, "", $"{pending.Count} commande(s) en attente de facture.");

        foreach (var entry in pending)
        {
            ct.ThrowIfCancellationRequested();
            var reference = entry.SageId;
            try
            {
                var invoice = await source.FindInvoiceAsync(reference, ct);
                if (invoice is null) { report.Unchanged++; continue; }

                if (string.IsNullOrWhiteSpace(invoice.RecipientEmail))
                    throw new RejectedException($"facture {invoice.Number} : le client {invoice.CustomerNumber} n'a pas d'e-mail dans Sage");

                var file = await source.GetInvoiceFileAsync(invoice, ct);
                if (file is null)
                {
                    journal.Write(JournalLevel.Info, FlowName, reference, $"Facture {invoice.Number} émise, fichier pas encore disponible.");
                    report.Unchanged++;
                    continue;
                }

                if (dryRun)
                {
                    journal.Write(JournalLevel.Info, FlowName, reference,
                        $"[simulation] enverrait {file.FileName} ({file.Content.Length} octets) à {invoice.RecipientEmail}.");
                    report.Skipped++;
                    continue;
                }

                await sender.SendAsync(invoice, file, ct);
                await map.SaveAsync(entry with { Hash = "sent:" + invoice.Number, UpdatedUtc = DateTime.UtcNow }, ct);
                journal.Write(JournalLevel.Info, FlowName, reference, $"Facture {invoice.Number} envoyée à {invoice.RecipientEmail}.");
                report.Created++;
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

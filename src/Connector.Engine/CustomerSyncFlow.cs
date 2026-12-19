using Connector.Core;

namespace Connector.Engine;

/// <summary>Clients Sage vers boutique. Sage est le référentiel : le flux ne remonte jamais de client de la boutique vers Sage.</summary>
public sealed class CustomerSyncFlow(
    ICustomerSource source,
    ICustomerPublisher publisher,
    IIdMap map,
    IJournal journal,
    string platform)
{
    public const string FlowName = "clients";
    public const string Entity = "customer";

    public async Task<FlowReport> RunAsync(bool dryRun, bool force, CancellationToken ct)
    {
        var report = new FlowReport(FlowName);
        var breaker = new CircuitBreaker();

        var batch = await source.GetCustomersAsync(ct);
        journal.Write(JournalLevel.Info, FlowName, "",
            $"{batch.Customers.Count} client(s) publiables, {batch.Rejections.Count} rejeté(s) à la lecture.");

        foreach (var r in batch.Rejections)
        {
            report.Skipped++;
            journal.Write(JournalLevel.Warning, FlowName, r.Key, "Client non publié : " + r.Reason);
        }

        // L'e-mail est unique dans la boutique : deux clients Sage avec le même e-mail se "voleraient" le compte.
        var firstByEmail = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var customers = new List<Customer>();
        foreach (var c in batch.Customers)
        {
            if (firstByEmail.TryGetValue(c.Email, out var owner))
            {
                report.Skipped++;
                journal.Write(JournalLevel.Warning, FlowName, c.SageNumber,
                    $"Client non publié : e-mail {c.Email} déjà utilisé par {owner}.");
                continue;
            }
            firstByEmail[c.Email] = c.SageNumber;
            customers.Add(c);
        }

        foreach (var customer in customers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var hash = Hasher.Compute(customer);
                var entry = await map.GetBySageIdAsync(platform, Entity, customer.SageNumber, ct);

                if (!force && entry?.Hash == hash)
                {
                    report.Unchanged++;
                    continue;
                }

                if (dryRun)
                {
                    journal.Write(JournalLevel.Info, FlowName, customer.SageNumber,
                        entry is null ? "[simulation] serait créé ou rattaché" : "[simulation] serait mis à jour");
                    report.Skipped++;
                    continue;
                }

                var result = await publisher.UpsertAsync(customer, entry?.ExternalId, ct);
                await map.SaveAsync(new MapEntry(platform, Entity, customer.SageNumber, result.ExternalId, hash, DateTime.UtcNow), ct);

                if (result.Created) report.Created++; else report.Updated++;
                breaker.Success();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                report.Errors++;
                journal.Write(JournalLevel.Error, FlowName, customer.SageNumber, Errors.Describe(ex));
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

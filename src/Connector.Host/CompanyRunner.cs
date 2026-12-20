using Connector.Core;
using Connector.Core.Configuration;
using Connector.Engine;
using Connector.Store.Sqlite;

namespace Connector.Host;

internal sealed record RunOptions(HashSet<string> Flows, bool DryRun, bool Force, string? Notice = null);

internal static class CompanyRunner
{
    /// <summary>Exécute les flux demandés pour une société. Renvoie les comptes rendus ; lève une exception si la société est déjà en cours de traitement.</summary>
    public static async Task<List<FlowReport>> RunAsync(string storeDirectory, CompanyConfig company, RunOptions options, CancellationToken ct)
    {
        var reports = new List<FlowReport>();
        Directory.CreateDirectory(storeDirectory);

        // Verrou : deux exécutions simultanées (tâche planifiée qui se chevauche) créeraient des doublons.
        var lockPath = StorePaths.Lock(storeDirectory, company.Name);
        FileStream lockFile;
        try
        {
            lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new InvalidOperationException($"{company.Name} : une autre exécution est déjà en cours ({lockPath}).");
        }

        using (lockFile)
        {
            var store = new SqliteStore(StorePaths.Database(storeDirectory, company.Name), company.Name);
            var journal = new CompositeJournal(store, company.Name);
            if (options.Notice is not null) journal.Write(JournalLevel.Warning, "licence", "", options.Notice);

            // La clé de plateforme des correspondances est le type de boutique : un même Sage peut être relié à plusieurs boutiques sans collision.
            var platform = company.Shop.Type.ToLowerInvariant();

            var referentialContext = new AdapterContext(company.Name, company.Referential.Settings, company.Articles, company.Customers, company.Orders, options.DryRun);
            var shopContext = new AdapterContext(company.Name, company.Shop.Settings, company.Articles, company.Customers, company.Orders, options.DryRun);

            using var referential = PluginRegistry.Referential(company.Referential.Type).Create(referentialContext);
            using var shop = PluginRegistry.Channel(company.Shop.Type).Create(shopContext);

            // Ordre : clients, puis articles, puis commandes (les commandes ont besoin des deux référentiels à jour).
            if (Selected(options, CustomerSyncFlow.FlowName, company.Customers.Enabled, journal))
            {
                var flow = new CustomerSyncFlow(
                    Need(referential.Customers, company, "Referential", "les clients"),
                    Need(shop.Customers, company, "Shop", "la publication des clients"),
                    store, journal, platform);
                reports.Add(await flow.RunAsync(options.DryRun, options.Force, ct));
            }

            if (Selected(options, ProductSyncFlow.FlowName, company.Articles.Enabled, journal))
            {
                var flow = new ProductSyncFlow(
                    Need(referential.Products, company, "Referential", "les articles"),
                    Need(shop.Products, company, "Shop", "la publication des articles"),
                    store, journal, platform, company.Articles.UnpublishRemoved);
                reports.Add(await flow.RunAsync(options.DryRun, options.Force, ct));
            }

            if (Selected(options, OrderImportFlow.FlowName, company.Orders.Enabled, journal))
            {
                var flow = new OrderImportFlow(
                    Need(shop.Orders, company, "Shop", "la lecture des commandes"),
                    Need(referential.Orders, company, "Referential", "l'écriture des commandes"),
                    Need(referential.Lookup, company, "Referential", "les contrôles de commandes"),
                    store, journal, company.Orders, platform,
                    company.Orders.Payments.Enabled ? Need(referential.PaymentModes, company, "Referential", "les modes de règlement") : null,
                    trackInvoices: company.Invoices.Enabled,
                    retries: store);
                reports.Add(await flow.RunAsync(options.DryRun, ct));

                // Stock des articles commandés renvoyé tout de suite : la commande vient de réserver ou de sortir du stock dans Sage.
                if (!options.DryRun && flow.ImportedSkus.Count > 0 && company.Articles.Enabled && referential.Products is { } source && shop.Products is { } publisher)
                {
                    var refresh = await new ProductSyncFlow(source, publisher, store, journal, platform)
                        .RunAsync(dryRun: false, force: false, ct, flow.ImportedSkus);
                    var articles = reports.FirstOrDefault(r => r.Flow == ProductSyncFlow.FlowName);
                    if (articles is null) reports.Add(refresh);
                    else { articles.Updated += refresh.Updated; articles.Created += refresh.Created; articles.Errors += refresh.Errors; }
                }
            }

            // Règlements B2B : les commandes importées sans paiement sont marquées payées dans la boutique quand Sage constate le règlement.
            if (Selected(options, SettlementFlow.FlowName, company.Orders.Enabled && company.Orders.B2B.Enabled && company.Orders.B2B.TrackSettlement, journal))
            {
                var flow = new SettlementFlow(
                    Need(referential.Settlements, company, "Referential", "le suivi des règlements"),
                    Need(shop.PaymentStatus, company, "Shop", "le report des règlements sur les commandes"),
                    store, journal, platform);
                reports.Add(await flow.RunAsync(options.DryRun, ct));
            }

            // Factures : envoi par e-mail du PDF des factures émises pour les commandes importées.
            if (Selected(options, InvoiceFlow.FlowName, company.Invoices.Enabled, journal))
            {
                var flow = new InvoiceFlow(
                    Need(referential.Invoices, company, "Referential", "les factures (Referential.Settings.InvoiceFile.Mode)"),
                    new SmtpInvoiceSender(company.Invoices.Mail),
                    store, journal, platform, company.Invoices.MaxPerRun);
                reports.Add(await flow.RunAsync(options.DryRun, ct));
            }
        }

        return reports;
    }

    /// <summary>Affiche, pour une société, les modes de règlement du référentiel, les moyens de paiement de la boutique et ce qui est mal relié. Lecture seule.</summary>
    public static async Task PaymentsReportAsync(CompanyConfig company, CancellationToken ct)
    {
        var referentialContext = new AdapterContext(company.Name, company.Referential.Settings, company.Articles, company.Customers, company.Orders, DryRun: true);
        var shopContext = new AdapterContext(company.Name, company.Shop.Settings, company.Articles, company.Customers, company.Orders, DryRun: true);
        using var referential = PluginRegistry.Referential(company.Referential.Type).Create(referentialContext);
        using var shop = PluginRegistry.Channel(company.Shop.Type).Create(shopContext);

        var sageModes = await Need(referential.PaymentModes, company, "Referential", "les modes de règlement").GetPaymentModesAsync(ct);
        var shopMethods = await Need(shop.PaymentMethods, company, "Shop", "la liste des moyens de paiement").GetPaymentMethodsAsync(ct);

        Console.WriteLine($"Modes de règlement du référentiel ({sageModes.Count}) : " + string.Join(", ", sageModes.Select(m => m.Label)));
        Console.WriteLine($"Moyens de paiement de la boutique ({shopMethods.Count}) :");
        var lines = PaymentMapper.Check(company.Orders.Payments, shopMethods, sageModes);
        foreach (var l in lines) Console.WriteLine(l);
        if (!company.Orders.Payments.Enabled)
            Console.WriteLine("Orders.Payments.Enabled est false : les correspondances ci-dessus ne sont pas encore utilisées.");
    }

    private static T Need<T>(T? port, CompanyConfig company, string side, string what) where T : class
    {
        if (port is not null) return port;
        var type = side == "Shop" ? company.Shop.Type : company.Referential.Type;
        throw new InvalidOperationException($"{company.Name} : le plugin {side} \"{type}\" ne prend pas en charge {what}. Désactivez ce flux (Enabled = false).");
    }

    private static bool Selected(RunOptions options, string flow, bool enabledInConfig, IJournal journal)
    {
        if (!options.Flows.Contains(flow)) return false;
        if (enabledInConfig) return true;
        journal.Write(JournalLevel.Info, flow, "", "Flux désactivé dans la configuration (Enabled = false), ignoré.");
        return false;
    }
}

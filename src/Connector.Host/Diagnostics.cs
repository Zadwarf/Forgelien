using System.Text.Json;
using System.Text.Json.Serialization;
using Connector.Core;
using Connector.Core.Configuration;
using Connector.Engine;
using Connector.Store.Sqlite;

namespace Connector.Host;

/// <summary>
/// Diagnostic d'une société (--diagnostic) : vérifie, sans rien écrire, que Sage et la boutique répondent et que les
/// liaisons sont cohérentes. Chaque contrôle dit ce qui marche ou ce qu'il faut corriger. Utilisé par l'interface
/// d'administration (qui lance l'exécutable avec --json) et en ligne de commande.
/// </summary>
internal static class Diagnostics
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static async Task<List<DiagnosticResult>> RunAsync(string storeDirectory, CompanyConfig company, CancellationToken ct)
    {
        var results = new List<DiagnosticResult>();
        void Add(string check, DiagnosticStatus status, string detail) => results.Add(new DiagnosticResult(check, status, detail));

        ReferentialAdapter? referential = null;
        ChannelAdapter? shop = null;
        try
        {
            // ---- Sage : lecture SQL
            try
            {
                var context = new AdapterContext(company.Name, company.Referential.Settings, company.Articles, company.Customers, company.Orders, DryRun: false);
                referential = PluginRegistry.Referential(company.Referential.Type).Create(context);
                if (referential.PaymentModes is { } modes)
                {
                    var list = await modes.GetPaymentModesAsync(ct);
                    Add("Sage : lecture SQL", DiagnosticStatus.Ok, $"base Sage lue ({list.Count} mode(s) de règlement)");
                }
                else if (referential.Lookup is { } lookup)
                {
                    await lookup.FindCustomerNumberByEmailAsync("diagnostic@invalid.invalid", ct);
                    Add("Sage : lecture SQL", DiagnosticStatus.Ok, "base Sage lue");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Add("Sage : lecture SQL", DiagnosticStatus.Error, Errors.Describe(ex));
            }

            // ---- Sage : Objets métiers (écriture des commandes)
            if (company.Orders.Enabled)
            {
                if (referential?.Probe is { } probe)
                {
                    try { Add("Sage : Objets métiers", DiagnosticStatus.Ok, await probe.ProbeAsync(ct)); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Add("Sage : Objets métiers", DiagnosticStatus.Error,
                            Errors.Describe(ex) + " Vérifiez les chemins .mae/.gcm, l'utilisateur API_WEB et que le service tourne sur la machine où Sage est installé.");
                    }
                }
                else if (referential is not null)
                    Add("Sage : Objets métiers", DiagnosticStatus.Warning, "le référentiel ne propose pas de test de la connexion d'écriture");
            }

            // ---- Boutique
            try
            {
                var context = new AdapterContext(company.Name, company.Shop.Settings, company.Articles, company.Customers, company.Orders, DryRun: false);
                shop = PluginRegistry.Channel(company.Shop.Type).Create(context);
                if (shop.Orders is { } source)
                {
                    var pending = await source.GetPendingOrdersAsync(Math.Max(1, company.Orders.MaxOrdersPerRun), ct);
                    Add("Boutique : API", DiagnosticStatus.Ok, $"boutique {company.Shop.Type} joignable ; {pending.Count} commande(s) en attente d'import");
                }
                else Add("Boutique : API", DiagnosticStatus.Ok, $"boutique {company.Shop.Type} configurée (lecture des commandes non prise en charge)");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Add("Boutique : API", DiagnosticStatus.Error, Errors.Describe(ex));
            }

            // ---- Mise en service : données et droits nécessaires, présents ou absents (Sage puis boutique)
            await SetupAsync("Sage : données nécessaires", referential?.SetupCheck);
            await SetupAsync("Boutique : droits et données", shop?.SetupCheck);

            async Task SetupAsync(string check, ISetupCheck? setup)
            {
                if (setup is null) return;
                try { results.AddRange(await setup.CheckSetupAsync(ct)); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Add(check, DiagnosticStatus.Error, Errors.Describe(ex));
                }
            }

            // ---- Règlements : moyens de paiement boutique ↔ modes de règlement Sage
            if (company.Orders.Enabled && company.Orders.Payments.Enabled)
            {
                try
                {
                    var sageModes = referential?.PaymentModes is { } m ? await m.GetPaymentModesAsync(ct) : null;
                    var methods = shop?.PaymentMethods is { } p ? await p.GetPaymentMethodsAsync(ct) : null;
                    if (sageModes is null || methods is null)
                        Add("Règlements : correspondances", DiagnosticStatus.Warning, "modes Sage ou moyens de paiement boutique indisponibles : correspondances non vérifiées");
                    else
                    {
                        var problems = PaymentMapper.Check(company.Orders.Payments, methods, sageModes)
                            .Where(l => l.Contains("NON MAPPÉ") || l.Contains("ABSENT DE SAGE") || l.Contains("ANOMALIE") || l.Contains("À VÉRIFIER"))
                            .Select(l => l.Trim()).ToList();
                        if (problems.Count == 0)
                            Add("Règlements : correspondances", DiagnosticStatus.Ok, $"{methods.Count} moyen(s) de paiement boutique reliés à un mode de règlement Sage");
                        foreach (var line in problems)
                            Add("Règlements : correspondances", line.Contains("À VÉRIFIER") ? DiagnosticStatus.Warning : DiagnosticStatus.Error, line);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Add("Règlements : correspondances", DiagnosticStatus.Error, Errors.Describe(ex));
                }
            }

            // ---- Arrondis : rappel de la règle d'installation
            if (company.Orders.Enabled)
                Add("Arrondis", DiagnosticStatus.Ok,
                    $"règle : la boutique arrondit comme Sage ; un écart de plus de {company.Orders.TotalTolerance:0.00} € entre les totaux est signalé en avertissement");

            // ---- File de réessai
            try
            {
                var db = StorePaths.Database(storeDirectory, company.Name);
                if (!File.Exists(db)) Add("File de réessai", DiagnosticStatus.Ok, "aucun passage encore effectué");
                else
                {
                    var store = new SqliteStore(db, company.Name);
                    var queue = await store.ListAllRetriesAsync(ct);
                    var action = queue.Count(e => e.ActionRequired);
                    Add("File de réessai",
                        action > 0 ? DiagnosticStatus.Warning : DiagnosticStatus.Ok,
                        queue.Count == 0 ? "aucune commande en attente de correction"
                            : $"{queue.Count} commande(s) en attente de correction dont {action} nécessitant une action");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Add("File de réessai", DiagnosticStatus.Error, Errors.Describe(ex));
            }
        }
        finally
        {
            referential?.Dispose();
            shop?.Dispose();
        }

        return results;
    }

    /// <summary>--create-prerequisites : crée les éléments indispensables manquants par l'API d'écriture du référentiel.</summary>
    public static async Task<List<DiagnosticResult>> CreatePrerequisitesAsync(CompanyConfig company, CancellationToken ct)
    {
        try
        {
            var context = new AdapterContext(company.Name, company.Referential.Settings, company.Articles, company.Customers, company.Orders, DryRun: false);
            using var referential = PluginRegistry.Referential(company.Referential.Type).Create(context);
            if (referential.Prerequisites is not { } writer)
                return new() { new DiagnosticResult("Sage : éléments manquants", DiagnosticStatus.Warning, "le référentiel ne propose pas la création automatique (flux commandes désactivé ?)") };
            return (await writer.CreateMissingAsync(ct)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new() { new DiagnosticResult("Sage : création des éléments manquants", DiagnosticStatus.Error, Errors.Describe(ex)) };
        }
    }

    public static void Print(string company, IReadOnlyList<DiagnosticResult> results)
    {
        foreach (var r in results)
        {
            var icon = r.Status switch { DiagnosticStatus.Ok => "OK     ", DiagnosticStatus.Warning => "ATTENTION", _ => "ERREUR " };
            Console.WriteLine($"  [{icon}] {r.Check} : {r.Detail}");
            if (DiagnosticHints.For(r) is { } hint)
                Console.WriteLine($"            → [{hint.Code}] {hint.Fix}");
        }
    }
}

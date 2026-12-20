using Connector.Core.Configuration;
using Connector.Engine;
using Connector.Host;

// Codes de sortie : 0 = tout s'est bien passé, 1 = au moins une erreur dans un flux, 2 = configuration ou arguments invalides,
// 3 = licence absente, invalide ou échue (aucun flux exécuté).

const string Usage = """
    Forgelien.exe - synchronisation référentiel (Sage 100c) / boutiques (WooCommerce, Shopify...)

    Utilisation :
      Forgelien [--config Config.json] [--company NOM] [--flow clients,articles,commandes,reglements,factures|all]
                    [--dry-run] [--force] [--license-info] [--payments] [--diagnostic [--json]]

      --config    Fichier de configuration (défaut : Config.json à côté de l'exécutable).
      --company   Ne traiter que cette société (défaut : toutes les sociétés actives).
      --flow      Flux à exécuter, séparés par des virgules (défaut : all).
      --dry-run   Simulation : lit Sage et la boutique, n'écrit nulle part.
      --force     Republier tous les articles et clients, même inchangés.
      --payments  Compare les modes de règlement du référentiel, les moyens de paiement de la boutique et les correspondances configurées, puis s'arrête.
      --diagnostic Vérifie Sage (SQL et Objets métiers), la boutique et les liaisons, sans rien écrire, puis s'arrête.
      --json      Avec --diagnostic : résultat en JSON sur la sortie standard (utilisé par l'interface d'administration).
      --license-info  Affiche l'état de la licence et s'arrête.
      --create-prerequisites  Crée dans Sage, par les Objets métiers, le client générique et les articles de port et de
                      frais configurés s'ils manquent (rien n'est modifié s'ils existent). Avec --json comme --diagnostic.
    """;

// Sortie en UTF-8 (sans BOM) : l'administration relit cette sortie, les accents doivent arriver intacts.
try { Console.OutputEncoding = new System.Text.UTF8Encoding(false); } catch (IOException) { /* pas de console (tâche planifiée) */ }

var allFlows = new[] { CustomerSyncFlow.FlowName, ProductSyncFlow.FlowName, OrderImportFlow.FlowName, SettlementFlow.FlowName, InvoiceFlow.FlowName };

string configPath = Path.Combine(AppContext.BaseDirectory, "Config.json");
string? onlyCompany = null;
var flows = new HashSet<string>(allFlows, StringComparer.OrdinalIgnoreCase);
bool dryRun = false, force = false, licenseInfo = false, paymentsReport = false, diagnostic = false, json = false, createPrerequisites = false;

try
{
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--help" or "-h" or "/?":
                Console.WriteLine(Usage);
                return 0;
            case "--config": configPath = Value(args, ref i); break;
            case "--company": onlyCompany = Value(args, ref i); break;
            case "--dry-run": dryRun = true; break;
            case "--force": force = true; break;
            case "--license-info": licenseInfo = true; break;
            case "--payments": paymentsReport = true; break;
            case "--diagnostic": diagnostic = true; break;
            case "--create-prerequisites": createPrerequisites = true; break;
            case "--json": json = true; break;
            case "--flow":
                var requested = Value(args, ref i).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (!requested.Contains("all", StringComparer.OrdinalIgnoreCase))
                {
                    var unknown = requested.FirstOrDefault(f => !allFlows.Contains(f, StringComparer.OrdinalIgnoreCase));
                    if (unknown is not null) throw new ArgumentException($"Flux inconnu : {unknown} (attendus : {string.Join(", ", allFlows)}, all).");
                    flows = new HashSet<string>(requested, StringComparer.OrdinalIgnoreCase);
                }
                break;
            default:
                throw new ArgumentException($"Argument inconnu : {args[i]}\n\n{Usage}");
        }
    }
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

ConnectorConfig config;
try
{
    // --license-info ne lit que la section License : une configuration encore incomplète (mise en service) suffit.
    config = licenseInfo && File.Exists(configPath)
        ? System.Text.Json.JsonSerializer.Deserialize<ConnectorConfig>(File.ReadAllText(configPath), ConnectorConfig.JsonOptions) ?? new ConnectorConfig()
        : ConnectorConfig.Load(configPath);
}
catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

// ---- Licence : contrôlée avant tout accès à Sage ou à une boutique -------------------------------------------
var licenseGate = await LicenseGate.LoadAsync(config.License, configPath, DateTime.UtcNow, CancellationToken.None);
// Avec --json, la sortie standard ne contient que le JSON : les messages d'information passent par la sortie d'erreur.
var info = json ? Console.Error : Console.Out;
foreach (var note in licenseGate.Notes) info.WriteLine("Licence : " + note);

if (licenseInfo)
{
    Console.WriteLine(licenseGate.Error is not null ? "Licence : " + licenseGate.Error : "Licence : " + licenseGate.Period!.Message);
    if (licenseGate.License is { } l)
        Console.WriteLine($"Contrat {l.LicenseId} ; sociétés : {string.Join(", ", l.Companies)} ; boutiques : {string.Join(", ", l.Plugins)}");
    return licenseGate.Allowed ? 0 : 3;
}

if (!licenseGate.Allowed)
{
    Console.Error.WriteLine("Licence : " + (licenseGate.Error ?? licenseGate.Period!.Message) + ". Aucun flux exécuté.");
    return 3;
}

string? licenseNotice = licenseGate.Period!.State == Connector.Licensing.LicenseState.Grace ? licenseGate.Period.Message : null;
if (licenseNotice is not null) Console.Error.WriteLine("ATTENTION : " + licenseNotice);

var companies = config.Companies
    .Where(c => c.Enabled && (onlyCompany is null || string.Equals(c.Name, onlyCompany, StringComparison.OrdinalIgnoreCase)))
    .ToList();

if (companies.Count == 0)
{
    Console.Error.WriteLine(onlyCompany is null ? "Aucune société active dans la configuration." : $"Société introuvable ou inactive : {onlyCompany}");
    return 2;
}

// Ctrl+C : arrêt propre entre deux éléments (jamais au milieu d'une écriture Sage).
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); Console.Error.WriteLine("Arrêt demandé, fin de l'élément en cours..."); };

var storeDir = config.ResolveStoreDirectory(configPath);

var options = new RunOptions(flows, dryRun, force, licenseNotice);
var exitCode = 0;

foreach (var company in companies)
{
    info.WriteLine($"=== {company.Name}{(dryRun ? " (simulation)" : "")} ===");

    var decision = licenseGate.ForCompany(company, DateTime.UtcNow);
    if (!decision.Allowed)
    {
        Console.Error.WriteLine($"{company.Name} : licence : {decision.Message}. Société ignorée.");
        exitCode = 3;
        continue;
    }

    if (createPrerequisites)
    {
        var results = await Diagnostics.CreatePrerequisitesAsync(company, cts.Token);
        if (json) Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(results, Diagnostics.JsonOptions));
        else Diagnostics.Print(company.Name, results);
        if (results.Any(r => r.Status == Connector.Core.DiagnosticStatus.Error)) exitCode = 1;
        continue;
    }

    if (diagnostic)
    {
        try
        {
            var results = await Diagnostics.RunAsync(storeDir, company, cts.Token);
            if (json) Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(results, Diagnostics.JsonOptions));
            else Diagnostics.Print(company.Name, results);
            if (results.Any(r => r.Status == Connector.Core.DiagnosticStatus.Error)) exitCode = 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"{company.Name} : {ex.GetType().Name} : {ex.Message}");
            exitCode = 1;
        }
        continue;
    }

    if (paymentsReport)
    {
        try { await CompanyRunner.PaymentsReportAsync(company, cts.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"{company.Name} : {ex.GetType().Name} : {ex.Message}");
            exitCode = 1;
        }
        continue;
    }

    try
    {
        var reports = await CompanyRunner.RunAsync(storeDir, company, options, cts.Token);
        foreach (var r in reports)
        {
            Console.WriteLine(r);
            if (r.Errors > 0) exitCode = 1;
        }
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Interrompu.");
        return 1;
    }
    catch (Exception ex)
    {
        // Une société en échec n'empêche pas les suivantes.
        Console.Error.WriteLine($"{company.Name} : {ex.GetType().Name} : {ex.Message}");
        exitCode = 1;
    }
}

return exitCode;

static string Value(string[] args, ref int i)
{
    if (i + 1 >= args.Length) throw new ArgumentException($"{args[i]} attend une valeur.");
    return args[++i];
}

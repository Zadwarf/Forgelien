using Connector.BackOffice;
using Connector.Core;
using Connector.Store.Sqlite;


/// <summary>Écran de contrôle : état de chaque commande et de chaque flux, exports CSV et HTML.</summary>
static class OrderCheckTests
{
    public static void Run(Action<bool, string> check)
    {
        var now = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        var journal = new List<JournalRow>
        {
            new(now.AddHours(-5), "commandes", JournalLevel.Error, "WC1001", "Client inconnu"),
            new(now.AddHours(-4), "commandes", JournalLevel.Info, "WC1001", "Importée : pièce BC00042 (règlement enregistré)."),
            new(now.AddHours(-3), "commandes", JournalLevel.Error, "WC1002", "Article ABC absent de Sage"),
            new(now.AddHours(-2), "articles", JournalLevel.Info, "ART1", "Publié"),
            new(now.AddDays(-30), "commandes", JournalLevel.Info, "WC0001", "Importée : pièce BC00001."),
        };
        var retries = new List<RetryEntry>
        {
            new("woocommerce", "commandes", "WC1003", "1003", 1, "en attente de contrôle : client inconnu", now.AddHours(-1), now.AddHours(-1), now.AddHours(1), false),
            new("woocommerce", "commandes", "WC1002", "1002", 6, "Article ABC absent de Sage", now.AddHours(-9), now.AddHours(-3), now.AddHours(1), true),
        };

        var report = OrderCheckService.Build("TEST", journal, retries, now.AddDays(-7), now);
        var byOrder = report.Orders.ToDictionary(o => o.Order);
        check(byOrder.Count == 3, "contrôle : seules les commandes de la période");
        check(byOrder["WC1001"].State == CheckState.Ok && byOrder["WC1001"].Document == "BC00042", "contrôle : commande corrigée puis importée = traitée, pièce BC00042");
        check(byOrder["WC1002"].State == CheckState.Error && byOrder["WC1002"].Attempts == 6, "contrôle : commande en erreur (action requise)");
        check(byOrder["WC1003"].State == CheckState.Pending, "contrôle : commande en attente de contrôle");
        check(report.Orders[0].State == CheckState.Error, "contrôle : erreurs en tête de liste");

        var orders = report.Flows.Single(f => f.Flow == "commandes");
        check(orders is { State: CheckState.Error, Ok: 1, Pending: 1, Errors: 1 }, "contrôle : bloc commandes rouge (1/1/1)");
        check(report.Flows.Single(f => f.Flow == "articles").State == CheckState.Ok, "contrôle : bloc articles vert");

        var csv = OrderCheckService.ToCsv(report);
        check(csv.StartsWith("Commande;État;Pièce Sage") && csv.Contains("WC1001;Traitée;BC00042"), "contrôle : export CSV");
        var html = OrderCheckService.ToHtml(report);
        check(html.Contains("block err") && html.Contains("block ok") && html.Contains("@keyframes blink"), "contrôle : récapitulatif HTML avec blocs de couleur");
        check(OrderCheckService.DocumentOf("Déjà dans le référentiel (pièce BC00007), marquage") == "BC00007", "contrôle : pièce lue dans le journal");
    }
}

/// <summary>Aides du diagnostic : chaque code du catalogue existe dans le guide, les erreurs connues reçoivent la bonne aide.</summary>
static class DiagnosticHintTests
{
    public static void Run(Action<bool, string> check)
    {
        var hint = DiagnosticHints.For(new DiagnosticResult("Sage : Objets métiers", DiagnosticStatus.Error, "COMException : Erreur inconnue [3706] !"));
        check(hint?.Code == "OM-3706", "aide : erreur 3706 reconnue");
        check(DiagnosticHints.For(new DiagnosticResult("Sage : client des commandes web", DiagnosticStatus.Error, "le client « WEB » n'existe pas"))?.Code == "SAGE-CLIENT-WEB", "aide : client WEB absent");
        check(DiagnosticHints.For(new DiagnosticResult("Sage : lecture SQL", DiagnosticStatus.Ok, "base lue")) is null, "aide : aucune aide sur un contrôle réussi");

        var dir = AppContext.BaseDirectory;
        string? guide = null;
        for (var d = new DirectoryInfo(dir); d is not null && guide is null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "docs", "Guide.html"))) guide = Path.Combine(d.FullName, "docs", "Guide.html");
        check(guide is not null, "guide : docs/Guide.html trouvé");
        if (guide is null) return;
        var html = File.ReadAllText(guide);
        var missing = DiagnosticHints.Catalogue().Select(c => c.Code).Where(c => !html.Contains($"id=\"err-{c}\"")).ToList();
        check(missing.Count == 0, "guide : chaque code d'aide a sa fiche dans le catalogue" + (missing.Count == 0 ? "" : " (manque " + string.Join(", ", missing) + ")"));

        var ctx = new Connector.BackOffice.DiagnosticExport.Context("TEST", new DateTime(2026, 12, 19, 10, 0, 0), "POSTE", "DOM\\user", "0.9.3");
        var results = new[] { new DiagnosticResult("Sage : Objets métiers", DiagnosticStatus.Error, "Erreur inconnue [3706]") };
        var text = Connector.BackOffice.DiagnosticExport.ToText(ctx, results);
        check(text.Contains("POSTE") && text.Contains("0.9.3") && text.Contains("OM-3706"), "export diagnostic : texte avec poste, version et aide");
        check(Connector.BackOffice.DiagnosticExport.ToHtml(ctx, results).Contains("Cause probable"), "export diagnostic : page HTML avec aide");
    }
}

static class ConfigEditorBoolTests
{
    public static void Run(Action<bool, string> check)
    {
        var path = Path.Combine(Path.GetTempPath(), "sc-bool-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Connector.BackOffice.ConfigEditor.CreateEmpty(path);
            var editor = Connector.BackOffice.ConfigEditor.Load(path);
            editor.AddCompany("T", "woocommerce");
            editor.SetSetting("T", Connector.BackOffice.ConfigEditor.Shop, "QueryStringAuth", "true");
            editor.SaveUnchecked();
            check(File.ReadAllText(path).Contains("\"QueryStringAuth\": true"), "config : QueryStringAuth enregistré en booléen");
        }
        finally { File.Delete(path); }
        check(DiagnosticHints.For(new DiagnosticResult("Sage : lecture SQL", DiagnosticStatus.Error, "SqlException : Nom d'objet 'P_REGLEMENT' non valide."))?.Code == "SQL-BASE", "aide : base SQL non renseignée");
    }
}

static class SecretTests
{
    public static void Run(Action<bool, string> check)
    {
        var protectedValue = Connector.Core.Configuration.Secret.Protect("cs_exemple_secret");
        check(protectedValue.StartsWith("dpapi:") && !protectedValue.Contains("cs_exemple"), "secrets : valeur chiffrée (dpapi:), plus rien en clair");
        check(Connector.Core.Configuration.Secret.Resolve(protectedValue) == "cs_exemple_secret", "secrets : déchiffrement sur le même poste");
        check(Connector.Core.Configuration.Secret.Protect(protectedValue) == protectedValue && Connector.Core.Configuration.Secret.Protect("env:X") == "env:X", "secrets : pas de double chiffrement, env: conservé");
        var bad = "dpapi:" + Convert.ToBase64String(new byte[] { 1, 2, 3 });
        check(Connector.Core.Configuration.Secret.TryReveal(bad) is null, "secrets : secret d'un autre poste signalé, pas d'exception");

        var path = Path.Combine(Path.GetTempPath(), "sc-secret-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Connector.BackOffice.ConfigEditor.CreateEmpty(path);
            var editor = Connector.BackOffice.ConfigEditor.Load(path);
            editor.AddCompany("T", "woocommerce");
            editor.SetSetting("T", Connector.BackOffice.ConfigEditor.Shop, "ConsumerSecret", "cs_exemple_secret");
            editor.SetSetting("T", Connector.BackOffice.ConfigEditor.Referential, "SqlConnectionString", "Server=S;Database=B;User Id=u;Password=p");
            editor.SetSetting("T", Connector.BackOffice.ConfigEditor.Referential, "MaePath", "C:\\x.mae");
            editor.SaveUnchecked();
            var json = File.ReadAllText(path);
            check(!json.Contains("cs_exemple_secret") && !json.Contains("Password=p"), "secrets : clé de boutique et chaîne SQL chiffrées dans Config.json");
            check(json.Contains("C:\\\\x.mae"), "secrets : réglage ordinaire laissé en clair");
            var shown = Connector.BackOffice.ConfigEditor.Load(path).GetSettings("T", Connector.BackOffice.ConfigEditor.Shop);
            check(shown.Any(s => s.Key == "ConsumerSecret" && s.Value == "cs_exemple_secret" && s.IsSecret), "secrets : relu en clair dans l'administration (masqué)");
        }
        finally { File.Delete(path); }
    }
}

static class SqlUnreachableHintTests
{
    public static void Run(Action<bool, string> check)
    {
        var sql = new Connector.Core.DiagnosticResult("Sage : lecture SQL", Connector.Core.DiagnosticStatus.Error,
            "SqlException : Le serveur est introuvable ou n'est pas accessible. (provider: Fournisseur de canaux nommés, error: 40 - Impossible d'ouvrir une connexion à SQL Server)");
        check(Connector.Core.DiagnosticHints.For(sql)?.Code == "SQL-RESEAU", "aides : SQL injoignable (erreur 40, message français) → SQL-RESEAU");
        var om = new Connector.Core.DiagnosticResult("Sage : Objets métiers", Connector.Core.DiagnosticStatus.Error,
            "COMException : Fournisseur de canaux nommés : Impossible d'ouvrir une connexion à SQL Server [2]. Le serveur est introuvable");
        check(Connector.Core.DiagnosticHints.For(om)?.Code == "OM-SQL", "aides : Objets métiers sans SQL → OM-SQL (et non OM-FICHIER)");
    }
}

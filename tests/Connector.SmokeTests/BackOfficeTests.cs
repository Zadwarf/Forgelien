using Connector.BackOffice;
using Connector.Core;

// Tests de la logique de l'interface d'administration (édition de configuration, lancement de l'exécutable) : aucun écran.
static class BackOfficeTests
{
    private const string Sample = """
        {
          // commentaire ignoré
          "StoreDirectory": "data",
          "Companies": [
            {
              "Name": "ACME",
              "Referential": { "Type": "sage100c", "Settings": { "SqlConnectionString": "Server=x", "User": "API_WEB", "Password": "secret", "InvoiceFile": { "Mode": "None" } } },
              "Shop": { "Type": "woocommerce", "Settings": { "BaseUrl": "https://shop.example", "ConsumerKey": "ck", "Timeout": 30 } },
              "Orders": { "Enabled": true, "WebCustomerNumber": "WEB", "Payments": { "Enabled": true, "Mappings": [ { "Shop": "stripe", "SageMode": "Carte" } ] } }
            }
          ]
        }
        """;

    public static void Run(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "bo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "Config.json");
        try
        {
            File.WriteAllText(path, Sample);
            var editor = ConfigEditor.Load(path);

            check(editor.CompanyNames.SequenceEqual(new[] { "ACME" }) && editor.GetPluginType("ACME", ConfigEditor.Shop) == "woocommerce", "interface : sociétés et type de boutique lus");
            check(editor.Validate().Count == 0, "interface : configuration d'exemple valide");

            var sage = editor.GetSettings("ACME", ConfigEditor.Referential);
            check(sage.Single(s => s.Key == "User").Value == "API_WEB" && sage.Single(s => s.Key == "InvoiceFile.Mode").Value == "None", "interface : réglages Sage à plat (objets imbriqués inclus)");
            check(sage.Single(s => s.Key == "Password").IsSecret && !sage.Single(s => s.Key == "User").IsSecret, "interface : mot de passe masqué, utilisateur affiché");
            check(editor.GetSettings("ACME", ConfigEditor.Shop).Single(s => s.Key == "ConsumerKey").IsSecret, "interface : clé d'API de la boutique masquée");

            var orders = editor.GetSettings("ACME", ConfigEditor.Orders);
            check(orders.Single(s => s.Key == "IdempotenceField").Value == "DO_NoWeb" && orders.Single(s => s.Key == "B2B.ImportUnpaid").Value is "true" or "false",
                  "interface : réglages de commandes avec valeurs par défaut");
            check(orders.All(s => s.Key != "Payments.Mappings"), "interface : les tableaux ne sont pas listés comme réglages");

            // modifications typées
            editor.SetSetting("ACME", ConfigEditor.Shop, "Timeout", "45");
            editor.SetSetting("ACME", ConfigEditor.Orders, "B2B.Enabled", "true");
            editor.SetSetting("ACME", ConfigEditor.Orders, "TotalTolerance", "0,10");
            editor.SetSetting("ACME", ConfigEditor.Orders, "ShippingArticleRef", "PORT");
            editor.SetSetting("ACME", ConfigEditor.Referential, "InvoiceFile.Mode", "Folder");
            var threw = false;
            try { editor.SetSetting("ACME", ConfigEditor.Orders, "B2B.ImportUnpaid", "peut-être"); } catch (FormatException) { threw = true; }
            check(threw, "interface : booléen invalide refusé");

            editor.SetPaymentLinks("ACME", new[] { new PaymentLink("stripe", "Carte bancaire"), new PaymentLink("bacs", "Virement"), new PaymentLink("", "") });
            check(editor.GetPaymentLinks("ACME").Count == 2, "interface : liaisons de paiement enregistrées (lignes vides ignorées)");

            var errors = editor.Save();
            check(errors.Count == 0 && File.Exists(path + ".bak"), "interface : enregistrement avec copie .bak du fichier précédent");

            var reloaded = ConfigEditor.Load(path);
            check(reloaded.GetSettings("ACME", ConfigEditor.Shop).Single(s => s.Key == "Timeout").Value == "45"
                  && reloaded.GetSettings("ACME", ConfigEditor.Shop).Single(s => s.Key == "ConsumerKey").Value == "ck"
                  && reloaded.GetSettings("ACME", ConfigEditor.Referential).Single(s => s.Key == "Password").Value == "secret",
                  "interface : réglages modifiés relus, réglages non touchés (plugin) conservés");
            var o2 = reloaded.GetSettings("ACME", ConfigEditor.Orders);
            check(o2.Single(s => s.Key == "B2B.Enabled").Value == "true" && o2.Single(s => s.Key == "TotalTolerance").Value == "0,10".Replace(',', '.') && o2.Single(s => s.Key == "ShippingArticleRef").Value == "PORT",
                  "interface : booléen, nombre et texte écrits avec le bon type");
            check(reloaded.GetPaymentLinks("ACME").Select(l => l.Shop + ">" + l.SageMode).SequenceEqual(new[] { "stripe>Carte bancaire", "bacs>Virement" }), "interface : liaisons de paiement relues");

            // une configuration invalide n'est jamais écrite
            var before = File.ReadAllText(path);
            reloaded.SetSetting("ACME", ConfigEditor.Orders, "IdempotenceField", "Autre");
            var bad = reloaded.Save();
            check(bad.Any(e => e.Contains("IdempotenceField")) && File.ReadAllText(path) == before, "interface : configuration invalide refusée, fichier intact");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }

        // ---- lancement de l'exécutable
        var args = HostProcess.BuildArguments("C:\\x\\Config.json", "ACME", new[] { "commandes", "factures" }, dryRun: true, diagnostic: false);
        check(args.SequenceEqual(new[] { "--config", "C:\\x\\Config.json", "--company", "ACME", "--flow", "commandes,factures", "--dry-run" }), "interface : arguments d'un passage en simulation");
        var dargs = HostProcess.BuildArguments("c.json", "ACME", null, false, diagnostic: true);
        check(dargs.Contains("--diagnostic") && dargs.Contains("--json") && !dargs.Contains("--flow"), "interface : arguments du diagnostic");

        var json = """[{"check":"Sage : lecture SQL","status":"ok","detail":"base Sage lue"},{"check":"Boutique : API","status":"error","detail":"401"}]""";
        var parsed = HostProcess.ParseDiagnostic(new HostRunResult(1, json, ""));
        check(parsed.Count == 2 && parsed[0].Status == DiagnosticStatus.Ok && parsed[1].Status == DiagnosticStatus.Error && parsed[1].Detail == "401", "interface : sortie JSON du diagnostic lue");
        var lic = HostProcess.ParseDiagnostic(new HostRunResult(3, "", "Licence : échue. Aucun flux exécuté.\n"));
        check(lic.Single().Status == DiagnosticStatus.Error && lic.Single().Detail.Contains("échue"), "interface : diagnostic impossible (licence) = message d'erreur lisible");
        check(new HostRunResult(3, "", "").Describe().Contains("Licence"), "interface : code de sortie 3 expliqué");
    }
}

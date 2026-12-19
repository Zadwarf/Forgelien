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

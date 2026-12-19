using Connector.Core;
using Connector.Core.Configuration;
using Dapper;
using Sage.Models;

namespace Sage.Sql;

/// <summary>
/// Contrôle de mise en service côté Sage (lecture SQL seule) : les fiches que la configuration désigne existent-elles
/// (client web, articles de port et de frais, compte collectif, dépôts), y a-t-il des articles publiés, des modes de règlement,
/// la zone de commande web existe-t-elle ? Chaque ligne dit ce qui est présent ou ce qu'il faut créer dans Sage.
/// </summary>
public sealed class SageSetupCheck(
    ISageConnectionFactory connections,
    SageConfig sage,
    ArticleFlowConfig articles,
    OrderFlowConfig orders) : ISetupCheck
{
    private sealed record ArticleRow(string AR_Ref, string? AR_Design, int AR_Sommeil);
    private sealed record CustomerRow(string CT_Num, string? CT_Intitule, int CT_Sommeil);

    public async Task<IReadOnlyList<DiagnosticResult>> CheckSetupAsync(CancellationToken ct)
    {
        var results = new List<DiagnosticResult>();
        void Add(string check, DiagnosticStatus status, string detail) => results.Add(new DiagnosticResult("Sage : " + check, status, detail));

        await using var cn = connections.Create();
        await cn.OpenAsync(ct);

        // ---- Articles publiés sur le site marchand
        if (articles.Enabled)
        {
            var where = new List<string>();
            if (articles.SimplesOnly) where.Add(ArticleReader.SimpleArticleFilter);
            if (articles.ExcludeSommeil) where.Add("AR_Sommeil = 0");
            var total = await Count(cn, "F_ARTICLE", where, ct);
            if (articles.PublieOnly) where.Add("AR_Publie = 1");
            var selected = articles.PublieOnly ? await Count(cn, "F_ARTICLE", where, ct) : total;

            if (selected == 0)
                Add("articles à publier", DiagnosticStatus.Error, articles.PublieOnly
                    ? $"aucun article coché « Publié sur le site marchand » ({total} article(s) actifs). Cochez l'option dans la fiche article (onglet Champs libres / Site marchand) ou désactivez Articles.PublieOnly."
                    : "aucun article actif dans la base.");
            else
                Add("articles à publier", DiagnosticStatus.Ok, articles.PublieOnly
                    ? $"{selected} article(s) publiés sur le site marchand, sur {total} article(s) actifs"
                    : $"{selected} article(s) actifs envoyés à la boutique");

            if (articles.DepotNumbers.Count > 0)
            {
                var existing = (await cn.QueryAsync<int>(new CommandDefinition(
                    "SELECT CAST(DE_No AS int) FROM F_DEPOT WHERE DE_No IN @depots", new { depots = articles.DepotNumbers }, cancellationToken: ct))).ToHashSet();
                var missing = articles.DepotNumbers.Where(d => !existing.Contains(d)).ToList();
                Add("dépôts de stock", missing.Count == 0 ? DiagnosticStatus.Ok : DiagnosticStatus.Error, missing.Count == 0
                    ? $"dépôt(s) {string.Join(", ", articles.DepotNumbers)} trouvés"
                    : $"dépôt(s) introuvable(s) : {string.Join(", ", missing)} (réglage Articles.DepotNumbers)");
            }
        }

        if (!orders.Enabled) return results;

        // ---- Client des commandes web
        var webMissing = false;
        if (orders.ClientMode == "Unique" || orders.GuestsOnWebCustomer)
        {
            var customer = await cn.QueryFirstOrDefaultAsync<CustomerRow>(new CommandDefinition(
                "SELECT TOP 1 CT_Num, CT_Intitule, CAST(CT_Sommeil AS int) AS CT_Sommeil FROM F_COMPTET WHERE CT_Type = 0 AND CT_Num = @num",
                new { num = orders.WebCustomerNumber.Trim() }, cancellationToken: ct));
            if (customer is null)
            {
                webMissing = true;
                var existing = (await cn.QueryAsync<string>(new CommandDefinition(
                    "SELECT TOP 5 CT_Num FROM F_COMPTET WHERE CT_Type = 0 AND CT_Sommeil = 0 AND CT_Num LIKE '%WEB%' ORDER BY CT_Num", cancellationToken: ct)))
                    .Select(n => n.Trim()).ToList();
                Add("client des commandes web", DiagnosticStatus.Error,
                    $"le client « {orders.WebCustomerNumber} » n'existe pas : créez-le (« Créer les éléments manquants ») ou indiquez un client existant dans « Mise en service »."
                    + (existing.Count > 0 ? $" Clients web déjà présents dans Sage : {string.Join(", ", existing)}." : ""));
            }
            else if (customer.CT_Sommeil != 0)
                Add("client des commandes web", DiagnosticStatus.Error, $"le client « {customer.CT_Num} » est mis en sommeil : réactivez-le dans Sage.");
            else
                Add("client des commandes web", DiagnosticStatus.Ok, $"{customer.CT_Num} – {customer.CT_Intitule?.Trim()}");
        }
        if (orders.ClientMode == "ParAcheteur" && !orders.CreateCustomerIfMissing)
            Add("clients particuliers", DiagnosticStatus.Ok, "un client Sage par compte boutique, retrouvé par son e-mail ; un inconnu est mis en attente de contrôle");

        // Le compte collectif sert aussi à créer le client des commandes web manquant.
        if (webMissing || (orders.ClientMode == "ParAcheteur" && orders.CreateCustomerIfMissing) || (orders.B2B.Enabled && orders.B2B.CreateCustomerIfMissing))
        {
            var account = await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
                "SELECT TOP 1 CG_Num FROM F_COMPTEG WHERE CG_Num = @num", new { num = orders.CompteCollectif.Trim() }, cancellationToken: ct));
            var collectifs = account is not null ? new List<string>() : (await cn.QueryAsync<string>(new CommandDefinition(
                "SELECT TOP 5 CG_Num FROM F_COMPTEG WHERE CG_Num LIKE '411%' AND CG_Type = 0 ORDER BY CG_Num", cancellationToken: ct)))
                .Select(n => n.Trim()).ToList();
            Add("compte collectif des nouveaux clients", account is null ? DiagnosticStatus.Error : DiagnosticStatus.Ok, account is null
                ? $"le compte général « {orders.CompteCollectif} » n'existe pas : indiquez le compte collectif clients dans « Mise en service »."
                  + (collectifs.Count > 0 ? $" Comptes 411 de Sage : {string.Join(", ", collectifs)}." : "")
                : $"compte {account.Trim()} trouvé ; nouveaux particuliers {orders.CustomerNumberPrefix}…, professionnels {orders.B2B.CustomerNumberPrefix}…");
        }

        // ---- Souche des pièces web
        if (!string.IsNullOrWhiteSpace(orders.Souche))
        {
            var souche = await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
                "SELECT TOP 1 S_Intitule FROM P_SOUCHEVENTE WHERE LTRIM(RTRIM(S_Intitule)) = @name", new { name = orders.Souche.Trim() }, cancellationToken: ct));
            Add("souche des pièces web", souche is null ? DiagnosticStatus.Error : DiagnosticStatus.Ok, souche is null
                ? $"la souche « {orders.Souche} » n'existe pas (Sage : Paramètres société > Gestion commerciale > Souches)."
                : $"souche « {souche.Trim()} » trouvée");
        }

        // ---- Articles de port et de frais
        await CheckArticle(cn, "article des frais de port", orders.ShippingArticleRef, "Orders.ShippingArticleRef",
            "les commandes avec des frais de port seront rejetées tant qu'il n'est pas renseigné", Add, ct);
        await CheckArticle(cn, "article des frais additionnels", orders.FeeArticleRef, "Orders.FeeArticleRef",
            "les commandes avec des frais additionnels seront rejetées tant qu'il n'est pas renseigné", Add, ct);

        // ---- Zone de commande web (idempotence)
        if (string.Equals(orders.IdempotenceField, "DO_NoWeb", StringComparison.OrdinalIgnoreCase))
        {
            var exists = await cn.QueryFirstOrDefaultAsync<int?>(new CommandDefinition(
                "SELECT TOP 1 1 FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'F_DOCENTETE' AND COLUMN_NAME = 'DO_NoWeb'", cancellationToken: ct));
            Add("zone « N° de commande web »", exists is null ? DiagnosticStatus.Error : DiagnosticStatus.Ok, exists is null
                ? "la colonne DO_NoWeb est absente de F_DOCENTETE : version de Sage trop ancienne, utilisez Orders.IdempotenceField = DO_Ref."
                : "présente : une commande déjà importée ne sera jamais créée deux fois");
        }

        // ---- Modes de règlement
        if (orders.Payments.Enabled)
        {
            var modes = await new SagePaymentModeSource(connections, sage).GetPaymentModesAsync(ct);
            Add("modes de règlement", modes.Count == 0 ? DiagnosticStatus.Error : DiagnosticStatus.Ok, modes.Count == 0
                ? "aucun mode de règlement lu : vérifiez P_REGLEMENT ou le réglage PaymentModesQuery."
                : $"{modes.Count} mode(s) : {string.Join(", ", modes.Take(8).Select(m => m.Label))}{(modes.Count > 8 ? "…" : "")}");
        }

        return results;
    }

    private static async Task<int> Count(System.Data.Common.DbConnection cn, string table, List<string> where, CancellationToken ct)
    {
        var sql = $"SELECT COUNT(*) FROM {table}" + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "");
        return await cn.ExecuteScalarAsync<int>(new CommandDefinition(sql, cancellationToken: ct));
    }

    private static async Task CheckArticle(System.Data.Common.DbConnection cn, string label, string reference, string setting, string whenEmpty,
        Action<string, DiagnosticStatus, string> add, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            add(label, DiagnosticStatus.Warning, $"non renseigné ({setting}) : {whenEmpty}.");
            return;
        }
        var article = await cn.QueryFirstOrDefaultAsync<ArticleRow>(new CommandDefinition(
            "SELECT TOP 1 AR_Ref, AR_Design, CAST(AR_Sommeil AS int) AS AR_Sommeil FROM F_ARTICLE WHERE AR_Ref = @reference", new { reference = reference.Trim() }, cancellationToken: ct));
        if (article is null)
            add(label, DiagnosticStatus.Error, $"l'article « {reference} » n'existe pas. Créez-le dans Sage (article non suivi en stock) ou changez {setting}.");
        else if (article.AR_Sommeil != 0)
            add(label, DiagnosticStatus.Error, $"l'article « {article.AR_Ref.Trim()} » est mis en sommeil : réactivez-le dans Sage.");
        else
            add(label, DiagnosticStatus.Ok, $"{article.AR_Ref.Trim()} – {article.AR_Design?.Trim()}");
    }
}

using Dapper;
using Sage.Mapping;

namespace Sage.Sql;

/// <summary>
/// Données d'articles au-delà de F_ARTICLE : TVA, prix par catégorie tarifaire, nomenclatures, gammes, conditionnements.
/// Lecture seule. Chaque requête porte sur l'ensemble des articles (un appel par passage, pas un par article).
/// </summary>
public sealed class ArticleDetailsReader(ISageConnectionFactory connections)
{
    /// <summary>Taux de TVA (taxe 1, de type taux) en vente pour la catégorie comptable : compte de l'article, sinon de sa famille.</summary>
    public async Task<Dictionary<string, decimal>> GetVatRatesAsync(int catCompta, CancellationToken ct)
    {
        const string sql = """
            SELECT a.AR_Ref AS Ref, t.TA_Taux AS Value
            FROM F_ARTICLE a
            LEFT JOIN F_ARTCOMPTA ac ON ac.AR_Ref = a.AR_Ref AND ac.ACP_Type = 0 AND ac.ACP_Champ = @cat
            LEFT JOIN F_FAMCOMPTA fc ON fc.FA_CodeFamille = a.FA_CodeFamille AND fc.FCP_Type = 0 AND fc.FCP_Champ = @cat
            JOIN F_TAXE t ON t.TA_Code = COALESCE(NULLIF(ac.ACP_ComptaCPT_Taxe1, ''), NULLIF(fc.FCP_ComptaCPT_Taxe1, ''))
            WHERE t.TA_Type = 0
            """;
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = await cn.QueryAsync<RefValue>(new CommandDefinition(sql, new { cat = catCompta }, cancellationToken: ct));
        return ToDictionary(rows, r => r.Value);
    }

    // Taxes 2 et 3 non TVA (TA_Type 2 = sur HT, 3 = sur TTC, 4 = au poids) de la fiche comptable de l'article, sinon de sa famille.
    // TA_TTaux : 0 = taux en %, 2 = montant à l'unité (au poids : par unité de poids net).
    private const string LevySql = """
        SELECT a.AR_Ref AS Ref,
               SUM(CASE WHEN t.TA_TTaux = 0 THEN t.TA_Taux ELSE 0 END) AS Value,
               SUM(CASE WHEN t.TA_TTaux = 2 THEN t.TA_Taux * (CASE WHEN t.TA_Type = 4 THEN a.AR_PoidsNet ELSE 1 END) ELSE 0 END) AS Value2
        FROM F_ARTICLE a
        LEFT JOIN F_ARTCOMPTA ac ON ac.AR_Ref = a.AR_Ref AND ac.ACP_Type = 0 AND ac.ACP_Champ = @cat
        LEFT JOIN F_FAMCOMPTA fc ON fc.FA_CodeFamille = a.FA_CodeFamille AND fc.FCP_Type = 0 AND fc.FCP_Champ = @cat
        CROSS APPLY (VALUES (CASE WHEN ac.AR_Ref IS NOT NULL THEN ac.ACP_ComptaCPT_Taxe2 ELSE fc.FCP_ComptaCPT_Taxe2 END),
                            (CASE WHEN ac.AR_Ref IS NOT NULL THEN ac.ACP_ComptaCPT_Taxe3 ELSE fc.FCP_ComptaCPT_Taxe3 END)) x(Code)
        JOIN F_TAXE t ON t.TA_Code = x.Code AND t.TA_Type IN (2, 3, 4)
        {WHERE}
        GROUP BY a.AR_Ref
        """;

    /// <summary>Taxes annexes (éco-contribution, taxes parafiscales) des articles qui en ont, pour la catégorie comptable.</summary>
    public async Task<Dictionary<string, ArticleLevy>> GetLeviesAsync(int catCompta, CancellationToken ct)
    {
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = await cn.QueryAsync<RefValue>(new CommandDefinition(LevySql.Replace("{WHERE}", ""), new { cat = catCompta }, cancellationToken: ct));
        return ToDictionary(rows.Where(r => r.Value != 0 || r.Value2 != 0), r => new ArticleLevy(r.Value, r.Value2));
    }

    /// <summary>Taxes annexes d'un article (lecture à l'import d'une commande), ou null s'il n'en a pas.</summary>
    public ArticleLevy? GetLevy(string arRef, int catCompta)
    {
        using var cn = connections.Create();
        cn.Open();
        var r = cn.QueryFirstOrDefault<RefValue>(LevySql.Replace("{WHERE}", "WHERE a.AR_Ref = @r"), new { cat = catCompta, r = arRef.Trim() });
        return r is null || (r.Value == 0 && r.Value2 == 0) ? null : new ArticleLevy(r.Value, r.Value2);
    }

    /// <summary>Prix de vente définis pour la catégorie tarifaire (F_ARTCLIENT, AC_PrixVen non nul), HT ou TTC.</summary>
    public async Task<Dictionary<string, (decimal Price, bool IncludesTax)>> GetCategoryPricesAsync(int catTarif, CancellationToken ct)
    {
        if (catTarif <= 0) return new(StringComparer.OrdinalIgnoreCase);
        const string sql = """
            SELECT AR_Ref AS Ref, AC_PrixVen AS Value, CAST(CASE WHEN AC_PrixTTC = 1 THEN 1 ELSE 0 END AS bit) AS Flag
            FROM F_ARTCLIENT WHERE AC_Categorie = @cat AND AC_PrixVen > 0
            """;
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = await cn.QueryAsync<RefValue>(new CommandDefinition(sql, new { cat = catTarif }, cancellationToken: ct));
        return ToDictionary(rows, r => (r.Value, r.Flag));
    }

    /// <summary>
    /// Stock des articles composés (nomenclature commerciale « composé », AR_Nomencl = 2) : nombre d'exemplaires
    /// réalisables avec le stock de leurs composants suivis en stock (minimum de stock composant / quantité).
    /// </summary>
    public async Task<Dictionary<string, decimal>> GetComposedStockAsync(IReadOnlyCollection<int> depots, bool real, CancellationToken ct)
    {
        var sql = $"""
            SELECT n.AR_Ref AS Ref,
                   MIN(FLOOR(ISNULL(s.Qte, 0) / n.NO_Qte)) AS Value
            FROM F_NOMENCLAT n
            JOIN F_ARTICLE a ON a.AR_Ref = n.AR_Ref
            JOIN F_ARTICLE c ON c.AR_Ref = n.NO_RefDet
            LEFT JOIN (SELECT AR_Ref, SUM(AS_QteSto{(real ? "" : " - AS_QteRes")}) AS Qte FROM F_ARTSTOCK
                       {(depots.Count > 0 ? "WHERE DE_No IN @depots" : "")} GROUP BY AR_Ref) s ON s.AR_Ref = n.NO_RefDet
            WHERE a.AR_Nomencl = 2 AND n.NO_Qte > 0 AND c.AR_SuiviStock <> 0
            GROUP BY n.AR_Ref
            """;
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = await cn.QueryAsync<RefValue>(new CommandDefinition(sql, new { depots = depots.ToArray() }, cancellationToken: ct));
        return ToDictionary(rows, r => Math.Max(0, r.Value));
    }

    /// <summary>
    /// Énumérés de gamme des articles à gamme : libellés des axes (P_GAMME) et des valeurs (F_ARTGAMME), référence énumérée,
    /// prix de la catégorie tarifaire (F_TARIFGAM) et stock (F_GAMSTOCK) sur les dépôts retenus.
    /// </summary>
    public async Task<Dictionary<string, List<GammeVariant>>> GetGammeVariantsAsync(int catTarif, IReadOnlyCollection<int> depots, CancellationToken ct)
    {
        var depotFilter = depots.Count > 0 ? "AND gs.DE_No IN @depots" : "";
        var sql = $"""
            SELECT e.AR_Ref AS Ref, e.AG_No1 AS No1, e.AG_No2 AS No2, e.AE_Ref AS Reference, e.AE_CodeBarre AS Barcode,
                   CAST(CASE WHEN e.AE_Sommeil = 1 THEN 1 ELSE 0 END AS bit) AS Sommeil,
                   g1n.G_Intitule AS Axis1, g1.EG_Enumere AS Value1, g2n.G_Intitule AS Axis2, g2.EG_Enumere AS Value2,
                   (SELECT TOP 1 NULLIF(tg.TG_Prix, 0) FROM F_TARIFGAM tg
                     WHERE tg.AR_Ref = e.AR_Ref AND tg.AG_No1 = e.AG_No1 AND tg.AG_No2 = e.AG_No2 AND tg.TG_RefCF = @cf) AS Price,
                   ISNULL((SELECT SUM(gs.GS_QteSto) FROM F_GAMSTOCK gs WHERE gs.AR_Ref = e.AR_Ref AND gs.AG_No1 = e.AG_No1 AND gs.AG_No2 = e.AG_No2 {depotFilter}), 0) AS QteSto,
                   ISNULL((SELECT SUM(gs.GS_QteRes) FROM F_GAMSTOCK gs WHERE gs.AR_Ref = e.AR_Ref AND gs.AG_No1 = e.AG_No1 AND gs.AG_No2 = e.AG_No2 {depotFilter}), 0) AS QteRes
            FROM F_ARTENUMREF e
            JOIN F_ARTICLE a ON a.AR_Ref = e.AR_Ref
            LEFT JOIN F_ARTGAMME g1 ON g1.AR_Ref = e.AR_Ref AND g1.AG_No = e.AG_No1
            LEFT JOIN F_ARTGAMME g2 ON g2.AR_Ref = e.AR_Ref AND g2.AG_No = e.AG_No2 AND e.AG_No2 <> 0
            LEFT JOIN P_GAMME g1n ON g1n.cbIndice = a.AR_Gamme1
            LEFT JOIN P_GAMME g2n ON g2n.cbIndice = a.AR_Gamme2 AND a.AR_Gamme2 <> 0
            WHERE a.AR_Gamme1 <> 0
            ORDER BY e.AR_Ref, e.AG_No1, e.AG_No2
            """;
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = await cn.QueryAsync<GammeRow>(new CommandDefinition(sql,
            new { cf = TarifKey(catTarif), depots = depots.ToArray() }, cancellationToken: ct));
        return rows.GroupBy(r => r.Ref.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(r =>
            new GammeVariant(r.No1, r.No2, Clean(r.Reference), Clean(r.Barcode), r.Sommeil,
                Clean(r.Axis1) ?? "Gamme", Clean(r.Value1) ?? r.No1.ToString(), r.No2 == 0 ? null : Clean(r.Axis2) ?? "Gamme 2",
                r.No2 == 0 ? null : Clean(r.Value2) ?? r.No2.ToString(), r.Price, r.QteSto, r.QteRes)).ToList(),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Conditionnements (F_CONDITION) et leur prix de catégorie tarifaire (F_TARIFCOND) s'il existe.</summary>
    public async Task<Dictionary<string, List<ConditionVariant>>> GetConditionsAsync(int catTarif, CancellationToken ct)
    {
        const string sql = """
            SELECT c.AR_Ref AS Ref, c.CO_No AS No, c.EC_Enumere AS Label, c.EC_Quantite AS Quantity, c.CO_Ref AS Reference, c.CO_CodeBarre AS Barcode,
                   (SELECT TOP 1 NULLIF(tc.TC_Prix, 0) FROM F_TARIFCOND tc WHERE tc.AR_Ref = c.AR_Ref AND tc.CO_No = c.CO_No AND tc.TC_RefCF = @cf) AS Price
            FROM F_CONDITION c JOIN F_ARTICLE a ON a.AR_Ref = c.AR_Ref
            WHERE a.AR_Condition <> 0 AND c.EC_Quantite > 0
            ORDER BY c.AR_Ref, c.EC_Quantite
            """;
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = await cn.QueryAsync<ConditionRow>(new CommandDefinition(sql, new { cf = TarifKey(catTarif) }, cancellationToken: ct));
        return rows.GroupBy(r => r.Ref.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(r =>
            new ConditionVariant(r.No, r.Label.Trim(), r.Quantity, Clean(r.Reference), Clean(r.Barcode), r.Price)).ToList(),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ce que désigne une référence vendue sur la boutique qui n'est pas une référence d'article : référence énumérée
    /// de gamme (AE_Ref), référence de conditionnement (CO_Ref) ou référence de variante construite par Forgelien
    /// (<see cref="VariantSku"/>). Null : inconnue.
    /// </summary>
    public SageLineArticle? ResolveSku(string sku)
    {
        sku = sku.Trim();
        using var cn = connections.Create();
        cn.Open();

        const string gammeSql = """
            SELECT TOP 1 e.AR_Ref AS Ref, g1.EG_Enumere AS Value1, g2.EG_Enumere AS Value2
            FROM F_ARTENUMREF e
            LEFT JOIN F_ARTGAMME g1 ON g1.AR_Ref = e.AR_Ref AND g1.AG_No = e.AG_No1
            LEFT JOIN F_ARTGAMME g2 ON g2.AR_Ref = e.AR_Ref AND g2.AG_No = e.AG_No2 AND e.AG_No2 <> 0
            WHERE {WHERE}
            """;
        const string condSql = "SELECT TOP 1 AR_Ref AS Ref, EC_Enumere AS Value1 FROM F_CONDITION WHERE {WHERE}";

        static SageLineArticle? Gamme(LineRow? r) => r is null ? null : new SageLineArticle(r.Ref.Trim(), Clean(r.Value1), Clean(r.Value2));
        static SageLineArticle? Cond(LineRow? r) => r is null ? null : new SageLineArticle(r.Ref.Trim(), Condition: Clean(r.Value1));

        var found = Gamme(cn.QueryFirstOrDefault<LineRow>(gammeSql.Replace("{WHERE}", "e.AE_Ref = @sku"), new { sku }))
                    ?? Cond(cn.QueryFirstOrDefault<LineRow>(condSql.Replace("{WHERE}", "CO_Ref = @sku"), new { sku }));
        if (found is not null || !VariantSku.TryParse(sku, out var p)) return found;

        return p.Kind switch
        {
            VariantSku.Kind.Unit => cn.ExecuteScalar<int>("SELECT COUNT(*) FROM F_ARTICLE WHERE AR_Ref = @r", new { r = p.ArticleRef }) > 0
                ? new SageLineArticle(p.ArticleRef) : null,
            VariantSku.Kind.Condition => Cond(cn.QueryFirstOrDefault<LineRow>(condSql.Replace("{WHERE}", "AR_Ref = @r AND CO_No = @n"),
                new { r = p.ArticleRef, n = p.No1 })),
            _ => Gamme(cn.QueryFirstOrDefault<LineRow>(gammeSql.Replace("{WHERE}", "e.AR_Ref = @r AND e.AG_No1 = @n1 AND e.AG_No2 = @n2"),
                new { r = p.ArticleRef, n1 = p.No1, n2 = p.No2 }))
        };
    }

    /// <summary>Clé des grilles F_TARIFGAM / F_TARIFCOND pour une catégorie tarifaire (« a01 »...). Catégorie 0 : aucune grille.</summary>
    private static string TarifKey(int catTarif) => catTarif > 0 ? $"a{catTarif:00}" : "";

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static Dictionary<string, T> ToDictionary<T>(IEnumerable<RefValue> rows, Func<RefValue, T> value)
    {
        var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows) result.TryAdd(row.Ref.Trim(), value(row));
        return result;
    }

    // Lignes de lecture (propriétés plutôt que constructeur : Dapper convertit les types SQL sans exiger une correspondance exacte).
    private sealed class RefValue { public string Ref { get; set; } = ""; public decimal Value { get; set; } public decimal Value2 { get; set; } public bool Flag { get; set; } }

    private sealed class LineRow { public string Ref { get; set; } = ""; public string? Value1 { get; set; } public string? Value2 { get; set; } }

    private sealed class GammeRow
    {
        public string Ref { get; set; } = "";
        public int No1 { get; set; }
        public int No2 { get; set; }
        public string? Reference { get; set; }
        public string? Barcode { get; set; }
        public bool Sommeil { get; set; }
        public string? Axis1 { get; set; }
        public string? Value1 { get; set; }
        public string? Axis2 { get; set; }
        public string? Value2 { get; set; }
        public decimal? Price { get; set; }
        public decimal QteSto { get; set; }
        public decimal QteRes { get; set; }
    }

    private sealed class ConditionRow
    {
        public string Ref { get; set; } = "";
        public int No { get; set; }
        public string Label { get; set; } = "";
        public decimal Quantity { get; set; }
        public string? Reference { get; set; }
        public string? Barcode { get; set; }
        public decimal? Price { get; set; }
    }
}

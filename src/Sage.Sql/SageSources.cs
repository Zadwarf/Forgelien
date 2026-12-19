using Connector.Core;
using Connector.Core.Configuration;
using Dapper;
using Sage.Mapping;

namespace Sage.Sql;

/// <summary>Articles Sage (lecture SQL + stock agrégé) vers produits canoniques.</summary>
public sealed class SageProductSource(ArticleReader articles, StockReader stocks, ArticleFlowConfig config) : IProductSource
{
    public async Task<IReadOnlyList<Product>> GetProductsAsync(CancellationToken ct)
    {
        var query = new ArticleQuery(
            Text: null,
            SimplesOnly: config.SimplesOnly,
            ExcludeSommeil: config.ExcludeSommeil,
            PublieOnly: config.PublieOnly,
            MaxRows: config.MaxArticles);

        var rows = await articles.SearchAsync(query, ct);
        var stock = await stocks.GetByArticleAsync(config.DepotNumbers, ct);

        return rows
            .Select(a => ArticleMapper.ToProduct(a, stock.GetValueOrDefault(a.AR_Ref.Trim()), config))
            .ToList();
    }
}

/// <summary>Clients Sage vers clients canoniques. Les clients non publiables sont renvoyés comme rejets motivés.</summary>
public sealed class SageCustomerSource(CustomerReader reader, CustomerFlowConfig config) : ICustomerSource
{
    public async Task<CustomerBatch> GetCustomersAsync(CancellationToken ct)
    {
        var rows = await reader.GetClientsAsync(config.SqlFilter, ct);

        var customers = new List<Customer>();
        var rejections = new List<Rejection>();
        foreach (var row in rows)
        {
            var result = CustomerMapper.ToCustomer(row, config);
            if (result.Customer is not null)
            {
                // Typologie : professionnel = SIRET valide dans Sage. Les autres clients ne sont pas des rejets, simplement hors périmètre.
                var wanted = config.Kind.Trim().ToUpperInvariant() switch
                {
                    "B2B" => result.Customer.Kind == BuyerKind.Business,
                    "B2C" => result.Customer.Kind == BuyerKind.Consumer,
                    _ => true
                };
                if (wanted) customers.Add(result.Customer);
            }
            else rejections.Add(new Rejection(row.CT_Num.Trim(), result.RejectReason ?? "raison inconnue"));
        }
        return new CustomerBatch(customers, rejections);
    }
}

/// <summary>Recherches SQL en lecture utilisées par le flux commandes (idempotence, rapprochement client, contrôle de total).</summary>
public sealed class SageLookup(ISageConnectionFactory connections) : IReferentialLookup
{
    public async Task<string?> FindDocumentNumberByReferenceAsync(string reference, CancellationToken ct)
    {
        // DO_Domaine = 0 : ventes. Quel que soit le type : après transformation en BL ou facture, DO_Ref est conservé.
        const string sql = "SELECT TOP 1 DO_Piece FROM F_DOCENTETE WHERE DO_Domaine = 0 AND DO_Ref = @reference ORDER BY cbMarq DESC";
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        return await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(sql, new { reference }, cancellationToken: ct));
    }

    public async Task<string?> FindDocumentNumberByWebNumberAsync(string webNumber, CancellationToken ct)
    {
        // DO_NoWeb : numéro de commande web (à valider : nom et longueur de la colonne sur la version 12 réelle).
        const string sql = "SELECT TOP 1 DO_Piece FROM F_DOCENTETE WHERE DO_Domaine = 0 AND DO_NoWeb = @webNumber ORDER BY cbMarq DESC";
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        return await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(sql, new { webNumber }, cancellationToken: ct));
    }

    public Task<string?> FindCustomerNumberBySiretAsync(string siret, CancellationToken ct) =>
        SageSiretLookup.FindAsync(connections, siret, ct);

    public async Task<string?> FindCustomerNumberByVatAsync(string vatNumber, CancellationToken ct)
    {
        // CT_Identifiant : n° de TVA intracommunautaire de la fiche client. Comparaison sans espaces ni points.
        const string sql = "SELECT TOP 2 CT_Num FROM F_COMPTET WHERE CT_Type = 0 AND CT_Sommeil = 0 " +
                           "AND UPPER(REPLACE(REPLACE(CT_Identifiant, ' ', ''), '.', '')) = @vat ORDER BY CT_Num";
        var vat = new string(vatNumber.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (vat.Length < 4) return null;
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var found = (await cn.QueryAsync<string>(new CommandDefinition(sql, new { vat }, cancellationToken: ct))).ToList();
        if (found.Count > 1) throw new RejectedException($"plusieurs clients Sage ont le n° de TVA {vat} : {string.Join(", ", found)}");
        return found.FirstOrDefault();
    }

    public async Task<string?> FindCustomerNumberByEmailAsync(string email, CancellationToken ct)
    {
        // Égalité stricte : un client dont la zone e-mail contient plusieurs adresses ne sera pas retrouvé.
        const string sql = "SELECT TOP 1 CT_Num FROM F_COMPTET WHERE CT_Type = 0 AND CT_Sommeil = 0 AND LTRIM(RTRIM(CT_EMail)) = @email ORDER BY CT_Num";
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        return await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(sql, new { email = email.Trim() }, cancellationToken: ct));
    }

    public async Task<decimal?> GetDocumentTotalInclTaxAsync(string documentNumber, CancellationToken ct)
    {
        const string sql = "SELECT TOP 1 DO_TotalTTC FROM F_DOCENTETE WHERE DO_Domaine = 0 AND DO_Piece = @documentNumber ORDER BY cbMarq DESC";
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        return await cn.QueryFirstOrDefaultAsync<decimal?>(new CommandDefinition(sql, new { documentNumber }, cancellationToken: ct));
    }
}

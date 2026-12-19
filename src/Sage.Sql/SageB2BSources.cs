using Connector.Core;
using Dapper;
using Sage.Mapping;
using Sage.Models;

namespace Sage.Sql;

/// <summary>Modes de règlement Sage (lecture SQL, requête configurable : à valider sur la base).</summary>
public sealed class SagePaymentModeSource(ISageConnectionFactory connections, SageConfig config) : IPaymentModeSource
{
    private sealed record Row(string Id, string Label);

    public async Task<IReadOnlyList<PaymentMode>> GetPaymentModesAsync(CancellationToken ct)
    {
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = await cn.QueryAsync<Row>(new CommandDefinition(config.PaymentModesQuery, cancellationToken: ct));
        return rows.Select(r => new PaymentMode(r.Id.Trim(), r.Label.Trim())).ToList();
    }
}

/// <summary>Recherche du client professionnel par SIRET (F_COMPTET.CT_Siret).</summary>
public static class SageSiretLookup
{
    public static async Task<string?> FindAsync(ISageConnectionFactory connections, string siret, CancellationToken ct)
    {
        var normalized = Buyer.NormalizeSiret(siret)
                         ?? throw new RejectedException($"SIRET invalide : {siret}");

        // Le SIRET est saisi avec ou sans espaces dans Sage : comparaison sur la valeur sans espaces ni points.
        const string sql = """
            SELECT CT_Num FROM F_COMPTET
            WHERE CT_Type = 0 AND CT_Sommeil = 0
              AND REPLACE(REPLACE(REPLACE(ISNULL(CT_Siret, ''), ' ', ''), '.', ''), '-', '') = @siret
            ORDER BY CT_Num
            """;
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var numbers = (await cn.QueryAsync<string>(new CommandDefinition(sql, new { siret = normalized }, cancellationToken: ct)))
            .Select(n => n.Trim()).ToList();

        if (numbers.Count > 1)
            throw new RejectedException($"SIRET {normalized} porté par plusieurs clients Sage ({string.Join(", ", numbers)}) : rapprochement impossible");
        return numbers.Count == 1 ? numbers[0] : null;
    }
}

/// <summary>
/// Suivi du règlement des factures d'une commande, à partir des échéances (F_DOCREGL.DR_Regle).
/// À VALIDER : colonnes et sémantique selon la version et le paramétrage de la base.
/// </summary>
public sealed class SageSettlementLookup(ISageConnectionFactory connections, SageConfig config) : ISettlementLookup
{
    private sealed record Row(string DO_Piece, int Total, int Unpaid);

    public async Task<Settlement> GetSettlementAsync(string documentReference, CancellationToken ct)
    {
        const string sql = """
            SELECT d.DO_Piece AS DO_Piece, COUNT(r.cbMarq) AS Total, SUM(CASE WHEN r.DR_Regle = 0 THEN 1 ELSE 0 END) AS Unpaid
            FROM F_DOCENTETE d
            LEFT JOIN F_DOCREGL r ON r.DO_Domaine = d.DO_Domaine AND r.DO_Type = d.DO_Type AND r.DO_Piece = d.DO_Piece
            WHERE d.DO_Domaine = 0 AND d.DO_Type IN @types AND d.DO_Ref = @reference
            GROUP BY d.DO_Piece
            """;
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var rows = (await cn.QueryAsync<Row>(new CommandDefinition(sql,
            new { types = config.InvoiceDocumentTypes, reference = documentReference }, cancellationToken: ct))).ToList();

        if (rows.Count == 0) return new Settlement(SettlementState.NotInvoiced, null);
        // Plusieurs factures pour une commande (facturation partielle) : soldée seulement si toutes le sont.
        var open = rows.FirstOrDefault(r => r.Total == 0 || r.Unpaid > 0);
        return open is not null
            ? new Settlement(SettlementState.Open, open.DO_Piece.Trim())
            : new Settlement(SettlementState.Settled, string.Join(",", rows.Select(r => r.DO_Piece.Trim())));
    }
}

/// <summary>Factures émises (F_DOCENTETE) et leur PDF (colonne binaire SQL ou dossier), selon Referential.Settings.InvoiceFile.</summary>
public sealed class SageInvoiceSource(ISageConnectionFactory connections, SageConfig config) : IInvoiceSource
{
    private sealed record Row(string DO_Piece, DateTime DO_Date, string DO_Tiers, string? CT_Intitule, string? CT_EMail, decimal? DO_TotalTTC);
    private sealed record Blob(byte[]? Content, string? FileName);

    public async Task<InvoiceInfo?> FindInvoiceAsync(string documentReference, CancellationToken ct)
    {
        const string sql = """
            SELECT TOP 1 d.DO_Piece, d.DO_Date, d.DO_Tiers, c.CT_Intitule, c.CT_EMail, d.DO_TotalTTC
            FROM F_DOCENTETE d
            LEFT JOIN F_COMPTET c ON c.CT_Num = d.DO_Tiers
            WHERE d.DO_Domaine = 0 AND d.DO_Type IN @types AND d.DO_Ref = @reference
            ORDER BY d.cbMarq DESC
            """;
        await using var cn = connections.Create();
        await cn.OpenAsync(ct);
        var row = await cn.QueryFirstOrDefaultAsync<Row>(new CommandDefinition(sql,
            new { types = config.InvoiceDocumentTypes, reference = documentReference }, cancellationToken: ct));
        if (row is null) return null;

        return new InvoiceInfo(row.DO_Piece.Trim(), row.DO_Date, row.DO_Tiers.Trim(), row.CT_Intitule?.Trim(),
            CustomerMapper.FirstValidEmail(row.CT_EMail), row.DO_TotalTTC);
    }

    public async Task<InvoiceFile?> GetInvoiceFileAsync(InvoiceInfo invoice, CancellationToken ct)
    {
        var file = config.InvoiceFile;
        switch (file.Mode.Trim().ToLowerInvariant())
        {
            case "sql":
            {
                await using var cn = connections.Create();
                await cn.OpenAsync(ct);
                var blob = await cn.QueryFirstOrDefaultAsync<Blob>(new CommandDefinition(file.Query,
                    new { invoice = invoice.Number }, cancellationToken: ct));
                if (blob?.Content is not { Length: > 0 } content) return null;
                return new InvoiceFile(SafeName(blob.FileName) ?? $"{SafeName(invoice.Number)}.pdf", content);
            }
            case "folder":
            {
                var name = file.FileNamePattern.Replace("{invoice}", SafeName(invoice.Number));
                var path = Path.Combine(file.Folder, name);
                if (!File.Exists(path)) return null;
                try { return new InvoiceFile(name, await File.ReadAllBytesAsync(path, ct)); }
                catch (IOException) { return null; }   // fichier encore en cours d'écriture : repris au passage suivant
            }
            default:
                throw new InvalidOperationException("Referential.Settings.InvoiceFile.Mode doit être Sql ou Folder pour envoyer les factures.");
        }
    }

    private static string? SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var clean = string.Concat(Path.GetFileName(name.Trim()).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        return clean.Length == 0 ? null : clean;
    }
}

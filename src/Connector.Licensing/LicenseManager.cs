using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Connector.Licensing;

/// <summary>Résultat d'une demande de renouvellement auprès du serveur de licences.</summary>
public enum RenewalOutcome { Renewed, Refused, Unreachable }

public sealed record RenewalResult(RenewalOutcome Outcome, string? LicenseJson, string Message);

public interface ILicenseRenewer
{
    Task<RenewalResult> RenewAsync(LicensePayload current, CancellationToken ct);
}

/// <summary>
/// Renouvellement en ligne : POST {licenseId, customer, validUntil} vers l'URL du serveur de licences.
///   200 + corps = nouveau fichier de licence signé (le serveur a vérifié que le client est à jour de son paiement) ;
///   402 / 403   = refus (impayé, contrat résilié) : le corps éventuel est le motif ;
///   autre / réseau coupé = injoignable : la licence actuelle continue, jusqu'à sa fin de tolérance.
/// Le serveur ne fait que signer : la décision « payé ou non » lui appartient, pas au connecteur.
/// </summary>
public sealed class HttpLicenseRenewer(string url, HttpMessageHandler? handler = null) : ILicenseRenewer, IDisposable
{
    private readonly HttpClient _http = new(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(15) };

    public async Task<RenewalResult> RenewAsync(LicensePayload current, CancellationToken ct)
    {
        try
        {
            using var response = await _http.PostAsJsonAsync(url,
                new { licenseId = current.LicenseId, customer = current.Customer, validUntil = current.ValidUntilUtc }, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (response.StatusCode == HttpStatusCode.OK) return new RenewalResult(RenewalOutcome.Renewed, body, "renouvelée");
            if (response.StatusCode is HttpStatusCode.PaymentRequired or HttpStatusCode.Forbidden)
                return new RenewalResult(RenewalOutcome.Refused, null, string.IsNullOrWhiteSpace(body) ? "renouvellement refusé par le serveur de licences" : body.Trim());
            return new RenewalResult(RenewalOutcome.Unreachable, null, $"serveur de licences : réponse {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new RenewalResult(RenewalOutcome.Unreachable, null, "serveur de licences injoignable");
        }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Charge la licence, la renouvelle en ligne à l'approche de l'échéance, mémorise la date la plus avancée vue.</summary>
public sealed class LicenseManager(string licensePath, string publicKeyPem, ILicenseRenewer? renewer, int renewWindowDays = 10)
{
    public sealed record Loaded(LicensePayload? License, string? Error, IReadOnlyList<string> Notes);

    public async Task<Loaded> LoadAsync(DateTime nowUtc, CancellationToken ct)
    {
        var notes = new List<string>();

        if (!File.Exists(licensePath))
            return new Loaded(null, $"aucun fichier de licence ({licensePath})", notes);

        LicensePayload license;
        try
        {
            license = LicenseCrypto.Verify(LicenseFile.Parse(File.ReadAllText(licensePath)), publicKeyPem);
        }
        catch (InvalidDataException ex)
        {
            return new Loaded(null, ex.Message, notes);
        }

        // Horloge remise en arrière pour gagner du temps : on se souvient de la date la plus avancée déjà vue.
        var clockFile = licensePath + ".clock";
        var lastSeen = ReadClock(clockFile);
        if (lastSeen is { } seen && nowUtc < seen.AddDays(-2))
            return new Loaded(null, "l'horloge de cet ordinateur a été reculée", notes);
        WriteClock(clockFile, lastSeen is { } s && s > nowUtc ? s : nowUtc);

        // Renouvellement : à l'approche de l'échéance (ou après), jamais plus tôt, pour ne pas solliciter le serveur à chaque passage.
        if (renewer is not null && nowUtc >= license.ValidUntilUtc.AddDays(-renewWindowDays))
        {
            var result = await renewer.RenewAsync(license, ct);
            switch (result.Outcome)
            {
                case RenewalOutcome.Renewed:
                    try
                    {
                        var renewed = LicenseCrypto.Verify(LicenseFile.Parse(result.LicenseJson!), publicKeyPem);
                        if (renewed.LicenseId != license.LicenseId)
                            notes.Add("renouvellement ignoré : la licence reçue appartient à un autre contrat");
                        else if (renewed.ValidUntilUtc > license.ValidUntilUtc)
                        {
                            WriteAtomic(licensePath, result.LicenseJson!);
                            license = renewed;
                            notes.Add($"licence renouvelée en ligne jusqu'au {renewed.ValidUntilUtc:dd/MM/yyyy}");
                        }
                    }
                    catch (InvalidDataException ex)
                    {
                        notes.Add("renouvellement ignoré : " + ex.Message);
                    }
                    break;
                case RenewalOutcome.Refused:
                    notes.Add("renouvellement refusé : " + result.Message);
                    break;
                default:
                    notes.Add("renouvellement impossible pour l'instant : " + result.Message);
                    break;
            }
        }

        return new Loaded(license, null, notes);
    }

    private static DateTime? ReadClock(string path)
    {
        try
        {
            return File.Exists(path) && DateTime.TryParse(File.ReadAllText(path).Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d)
                ? d.ToUniversalTime() : null;
        }
        catch (IOException) { return null; }
    }

    private static void WriteClock(string path, DateTime utc)
    {
        try { File.WriteAllText(path, utc.ToString("O")); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }
}

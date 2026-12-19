using System.Reflection;
using Connector.Core.Configuration;
using Connector.Licensing;

namespace Connector.Host;

/// <summary>Contrôle de licence au démarrage : lecture, renouvellement éventuel, décision par société.</summary>
internal sealed class LicenseGate
{
    public LicensePayload? License { get; private init; }
    public LicenseDecision? Period { get; private init; }
    public string? Error { get; private init; }
    public IReadOnlyList<string> Notes { get; private init; } = Array.Empty<string>();

    public bool Allowed => Error is null && Period is { Allowed: true };

    public static async Task<LicenseGate> LoadAsync(LicenseConfig config, string configPath, DateTime nowUtc, CancellationToken ct)
    {
        var publicKey = ReadEmbeddedPublicKey();
        if (!publicKey.Contains("BEGIN PUBLIC KEY"))
            return new LicenseGate { Error = "clé publique de licence non initialisée dans cette version du connecteur (voir README, section Licence)" };

        var path = Path.IsPathRooted(config.Path) ? config.Path : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, config.Path);

        using var renewer = string.IsNullOrWhiteSpace(config.RenewUrl) ? null : new HttpLicenseRenewer(config.RenewUrl);
        var loaded = await new LicenseManager(path, publicKey, renewer, config.RenewWindowDays).LoadAsync(nowUtc, ct);

        if (loaded.License is null) return new LicenseGate { Error = loaded.Error, Notes = loaded.Notes };
        return new LicenseGate { License = loaded.License, Period = LicenseChecker.CheckPeriod(loaded.License, nowUtc), Notes = loaded.Notes };
    }

    public LicenseDecision ForCompany(CompanyConfig company, DateTime nowUtc) =>
        License is null
            ? new LicenseDecision(LicenseState.Invalid, Error ?? "licence absente", 0)
            : LicenseChecker.Check(License, nowUtc, company.Name, company.Shop.Type);

    private static string ReadEmbeddedPublicKey()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("license-public.pem");
        return stream is null ? "" : new StreamReader(stream).ReadToEnd();
    }
}

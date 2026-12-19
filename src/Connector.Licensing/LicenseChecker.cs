namespace Connector.Licensing;

public enum LicenseState
{
    /// <summary>Période payée en cours.</summary>
    Valid,
    /// <summary>Période terminée, tolérance en cours : le connecteur fonctionne mais avertit.</summary>
    Grace,
    /// <summary>Période et tolérance terminées : le connecteur n'exécute plus de flux.</summary>
    Expired,
    /// <summary>Licence absente, falsifiée, ou ne couvrant pas cette société/boutique.</summary>
    Invalid
}

public sealed record LicenseDecision(LicenseState State, string Message, int DaysLeft)
{
    public bool Allowed => State is LicenseState.Valid or LicenseState.Grace;
}

public static class LicenseChecker
{
    /// <summary>Décision globale (sans société) : période de validité, horloge.</summary>
    public static LicenseDecision CheckPeriod(LicensePayload license, DateTime nowUtc)
    {
        if (nowUtc < license.IssuedUtc.AddDays(-2))
            return new LicenseDecision(LicenseState.Invalid, "l'horloge de cet ordinateur est antérieure à la date d'émission de la licence", 0);

        if (nowUtc <= license.ValidUntilUtc)
        {
            var left = (int)Math.Ceiling((license.ValidUntilUtc - nowUtc).TotalDays);
            return new LicenseDecision(LicenseState.Valid, $"licence valide jusqu'au {license.ValidUntilUtc:dd/MM/yyyy} ({license.Customer})", left);
        }

        var graceEnd = license.ValidUntilUtc.AddDays(license.GraceDays);
        if (nowUtc <= graceEnd)
        {
            var left = (int)Math.Ceiling((graceEnd - nowUtc).TotalDays);
            return new LicenseDecision(LicenseState.Grace,
                $"licence échue le {license.ValidUntilUtc:dd/MM/yyyy} : tolérance de {left} jour(s) restant(s), renouvelez-la", left);
        }

        return new LicenseDecision(LicenseState.Expired,
            $"licence échue le {license.ValidUntilUtc:dd/MM/yyyy}, tolérance terminée : renouvelez la licence", 0);
    }

    /// <summary>Décision pour une société et un type de boutique précis.</summary>
    public static LicenseDecision Check(LicensePayload license, DateTime nowUtc, string company, string shopType)
    {
        var period = CheckPeriod(license, nowUtc);
        if (!period.Allowed) return period;

        if (!Covers(license.Companies, company))
            return new LicenseDecision(LicenseState.Invalid, $"la société « {company} » n'est pas couverte par la licence", 0);
        if (!Covers(license.Plugins, shopType))
            return new LicenseDecision(LicenseState.Invalid, $"la boutique « {shopType} » n'est pas couverte par la licence", 0);

        return period;
    }

    private static bool Covers(string[] allowed, string value) =>
        allowed.Any(a => a == "*" || string.Equals(a, value, StringComparison.OrdinalIgnoreCase));
}

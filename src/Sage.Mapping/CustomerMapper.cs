using System.Net.Mail;
using Connector.Core;
using Connector.Core.Configuration;
using Sage.Models;

namespace Sage.Mapping;

public sealed record CustomerMapResult(Customer? Customer, string? RejectReason);

/// <summary>F_COMPTET vers Customer canonique. Les clients non publiables sont rejetés avec un motif (jamais corrigés en silence).</summary>
public static class CustomerMapper
{
    public static CustomerMapResult ToCustomer(F_COMPTET c, CustomerFlowConfig cfg)
    {
        var number = c.CT_Num.Trim();

        var email = FirstValidEmail(c.CT_EMail);
        if (email is null)
            return Reject($"e-mail absent ou invalide ({Truncate(c.CT_EMail, 60)})");

        if (!CountryCodes.TryGetIso2(c.CT_Pays, cfg.DefaultCountryIso2, out var country))
            return Reject($"pays inconnu : {c.CT_Pays}");

        var (first, last) = SplitContact(c.CT_Contact);
        var company = Clean(c.CT_Intitule);

        var billing = new Address(
            first, last, company,
            Clean(c.CT_Adresse), Clean(c.CT_Complement),
            Clean(c.CT_CodePostal), Clean(c.CT_Ville),
            country, Clean(c.CT_Telephone), email);

        return new CustomerMapResult(
            new Customer(number, email, first, last, company, Clean(c.CT_Identifiant), billing, null, Clean(c.CT_Siret)), null);

        CustomerMapResult Reject(string reason) => new(null, reason);
    }

    /// <summary>Premier e-mail valide d'une zone pouvant en contenir plusieurs (séparés par ; , ou espace).</summary>
    public static string? FirstValidEmail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        foreach (var part in raw.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = part.Trim();
            if (MailAddress.TryCreate(candidate, out var addr) && addr.Address == candidate && candidate.Contains('.'))
                return candidate;
        }
        return null;
    }

    /// <summary>"Jean DUPONT" donne (Jean, DUPONT). Un seul mot est pris comme nom.</summary>
    public static (string? First, string? Last) SplitContact(string? contact)
    {
        var value = Clean(contact);
        if (value is null) return (null, null);
        var idx = value.IndexOf(' ');
        return idx < 0 ? (null, value) : (value[..idx], value[(idx + 1)..].Trim());
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static string Truncate(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max];
}

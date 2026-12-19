using System.Globalization;
using System.Text;

namespace Sage.Mapping;

/// <summary>Pays Sage (texte libre : "France", "FRANCE", "Allemagne"...) vers code ISO 3166-1 alpha-2.</summary>
public static class CountryCodes
{
    // L'ordre compte : DisplayByIso doit exister avant que Build() ne le remplisse.
    private static readonly Dictionary<string, string> DisplayByIso = new();
    private static readonly Dictionary<string, string> ByName = Build();

    /// <summary>Nom français d'un code ISO (pour renseigner le pays d'un client Sage), ou le code lui-même si inconnu.</summary>
    public static string NameOf(string? iso2)
    {
        if (string.IsNullOrWhiteSpace(iso2)) return "";
        var code = iso2.Trim().ToUpperInvariant();
        return DisplayByIso.TryGetValue(code, out var name) ? name : code;
    }

    /// <summary>Vide : code par défaut. Deux lettres : pris tel quel. Sinon recherche par nom (sans accents ni casse).</summary>
    public static bool TryGetIso2(string? sageCountry, string defaultIso2, out string iso2)
    {
        var value = sageCountry?.Trim();
        if (string.IsNullOrEmpty(value)) { iso2 = defaultIso2; return true; }

        if (value.Length == 2 && value.All(char.IsLetter)) { iso2 = value.ToUpperInvariant(); return true; }

        return ByName.TryGetValue(Normalize(value), out iso2!);
    }

    public static string Normalize(string s)
    {
        var decomposed = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToUpperInvariant(ch) : ' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static Dictionary<string, string> Build()
    {
        var d = new Dictionary<string, string>();
        void Add(string iso, params string[] names)
        {
            // Le premier nom de la liste est le nom d'affichage (français).
            DisplayByIso[iso] = names[0];
            foreach (var n in names) d[Normalize(n)] = iso;
        }

        Add("FR", "France", "Francais", "Republique Francaise");
        Add("BE", "Belgique", "Belgium");
        Add("CH", "Suisse", "Switzerland");
        Add("LU", "Luxembourg");
        Add("DE", "Allemagne", "Germany", "Deutschland");
        Add("ES", "Espagne", "Spain");
        Add("IT", "Italie", "Italy");
        Add("PT", "Portugal");
        Add("GB", "Royaume Uni", "Royaume-Uni", "United Kingdom", "Angleterre", "Grande Bretagne", "UK");
        Add("IE", "Irlande", "Ireland");
        Add("NL", "Pays Bas", "Pays-Bas", "Netherlands", "Hollande");
        Add("AT", "Autriche", "Austria");
        Add("DK", "Danemark", "Denmark");
        Add("SE", "Suede", "Sweden");
        Add("NO", "Norvege", "Norway");
        Add("FI", "Finlande", "Finland");
        Add("PL", "Pologne", "Poland");
        Add("CZ", "Republique Tcheque", "Tchequie", "Czech Republic");
        Add("GR", "Grece", "Greece");
        Add("RO", "Roumanie", "Romania");
        Add("HU", "Hongrie", "Hungary");
        Add("MC", "Monaco");
        Add("AD", "Andorre", "Andorra");
        Add("US", "Etats Unis", "Etats-Unis", "Etats Unis d Amerique", "USA", "United States");
        Add("CA", "Canada");
        Add("MA", "Maroc", "Morocco");
        Add("TN", "Tunisie", "Tunisia");
        Add("DZ", "Algerie", "Algeria");
        Add("RE", "Reunion", "La Reunion");
        Add("GP", "Guadeloupe");
        Add("MQ", "Martinique");
        Add("GF", "Guyane", "Guyane Francaise");
        Add("NC", "Nouvelle Caledonie");
        Add("PF", "Polynesie Francaise");
        Add("CN", "Chine", "China");
        Add("JP", "Japon", "Japan");
        Add("AU", "Australie", "Australia");
        return d;
    }
}

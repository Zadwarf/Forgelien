using System.Text.RegularExpressions;

namespace Sage.Mapping;

/// <summary>
/// Ce qu'une référence de la boutique désigne dans Sage : l'article, et le cas échéant l'énuméré de gamme
/// (libellés F_ARTGAMME) ou le conditionnement (libellé F_CONDITION) à reprendre sur la ligne de document.
/// </summary>
public sealed record SageLineArticle(string ArticleRef, string? Gamme1 = null, string? Gamme2 = null, string? Condition = null);

/// <summary>
/// Références des variantes publiées quand Sage n'en fournit pas (référence énumérée AE_Ref ou CO_Ref vides) :
/// « REF-G1 », « REF-G4x7 » (énumérés de gamme), « REF-C2 » (conditionnement n° 2), « REF-U » (à l'unité).
/// </summary>
public static partial class VariantSku
{
    public static string Gamme(string arRef, int no1, int no2) => no2 == 0 ? $"{arRef}-G{no1}" : $"{arRef}-G{no1}x{no2}";
    public static string Condition(string arRef, int coNo) => $"{arRef}-C{coNo}";
    public static string Unit(string arRef) => $"{arRef}-U";

    public enum Kind { Gamme, Condition, Unit }

    public readonly record struct Parsed(string ArticleRef, Kind Kind, int No1, int No2);

    public static bool TryParse(string sku, out Parsed parsed)
    {
        parsed = default;
        var m = Pattern().Match(sku.Trim());
        if (!m.Success) return false;
        var arRef = m.Groups["ref"].Value;
        if (m.Groups["u"].Success) parsed = new Parsed(arRef, Kind.Unit, 0, 0);
        else if (m.Groups["c"].Success) parsed = new Parsed(arRef, Kind.Condition, int.Parse(m.Groups["c"].Value), 0);
        else parsed = new Parsed(arRef, Kind.Gamme, int.Parse(m.Groups["g1"].Value),
            m.Groups["g2"].Success ? int.Parse(m.Groups["g2"].Value) : 0);
        return true;
    }

    [GeneratedRegex(@"^(?<ref>.+)-(?:G(?<g1>\d+)(?:x(?<g2>\d+))?|C(?<c>\d+)|(?<u>U))$")]
    private static partial Regex Pattern();
}

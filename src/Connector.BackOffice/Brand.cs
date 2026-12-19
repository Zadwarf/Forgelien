namespace Connector.BackOffice;

/// <summary>Marque affichée (Forgelien, Nain Dépendant) et icône en SVG pour les pages HTML générées (copie de assets/brand/forgelien-icon.svg).</summary>
public static class Brand
{
    public const string Name = "Forgelien";
    public const string Publisher = "Nain Dépendant";

    public static string IconSvg(int size) =>
        $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 256 256\" width=\"{size}\" height=\"{size}\" style=\"vertical-align:middle\">" +
        " <defs> <linearGradient id=\"bg\" x1=\"0\" y1=\"0\" x2=\"0\" y2=\"1\"> <stop offset=\"0\" stop-color=\"#343A44\"/><stop offset=\"1\" stop-color=\"#1C1F25\"/> </linearGradient> <linearGradient id=\"metal\" x1=\"0\" y1=\"0\" x2=\"0\" y2=\"1\"> <stop offset=\"0\" stop-color=\"#FFB547\"/><stop offset=\"1\" stop-color=\"#E2591E\"/> </linearGradient> </defs> <rect x=\"8\" y=\"8\" width=\"240\" height=\"240\" rx=\"54\" fill=\"url(#bg)\"/> <g fill=\"none\" stroke=\"#FFF1DC\" stroke-width=\"15\" stroke-linecap=\"round\"> <rect x=\"58\" y=\"44\" width=\"84\" height=\"54\" rx=\"27\"/> <rect x=\"114\" y=\"44\" width=\"84\" height=\"54\" rx=\"27\"/> </g> <path fill=\"url(#metal)\" d=\"M30 118 H198 Q224 118 226 136 V146 H182 Q164 152 162 170 V180 H184 Q196 180 196 192 V210 H60 V192 Q60 180 72 180 H94 V170 Q92 152 74 146 H68 Q40 144 30 118 Z\"/> <g fill=\"#FFB547\"> <circle cx=\"214\" cy=\"56\" r=\"7\"/><circle cx=\"226\" cy=\"86\" r=\"5\"/><circle cx=\"198\" cy=\"30\" r=\"4\"/> </g></svg>";

    /// <summary>En-tête de page : icône et nom.</summary>
    public static string HtmlHeader() =>
        "<div style=\"display:flex;align-items:center;gap:10px;margin-bottom:14px\">" + IconSvg(40) +
        "<span style=\"font-size:20px;font-weight:700;color:#23272E\">Forge<span style=\"color:#E2591E\">lien</span></span>" +
        "<span style=\"color:#5B6470;font-size:13px\">pour Sage 100</span></div>";
}

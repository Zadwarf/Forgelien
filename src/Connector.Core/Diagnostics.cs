namespace Connector.Core;

public enum DiagnosticStatus { Ok, Warning, Error }

/// <summary>Résultat d'un contrôle de diagnostic, écrit pour être lu par le client (ce qui marche, ce qu'il faut corriger).</summary>
public sealed record DiagnosticResult(string Check, DiagnosticStatus Status, string Detail);

/// <summary>Port optionnel d'un référentiel : ouvre réellement la connexion d'écriture (sans rien écrire) pour valider identifiants et chemins.</summary>
public interface IConnectionProbe
{
    Task<string> ProbeAsync(CancellationToken ct);
}

/// <summary>
/// Port optionnel d'un plugin : vérifie, sans rien modifier, que les données et droits nécessaires à la configuration de la
/// société sont présents (client web, article de port, articles publiés, droits de la clé d'API...). Chaque résultat dit ce
/// qui est présent ou ce qui manque, et comment le corriger.
/// </summary>
public interface ISetupCheck
{
    Task<IReadOnlyList<DiagnosticResult>> CheckSetupAsync(CancellationToken ct);
}

/// <summary>
/// Port optionnel d'un référentiel : crée les éléments indispensables qui manquent (client générique des commandes web,
/// articles de port et de frais), par l'API officielle d'écriture du référentiel. Un élément déjà présent n'est pas modifié.
/// </summary>
public interface IPrerequisiteWriter
{
    Task<IReadOnlyList<DiagnosticResult>> CreateMissingAsync(CancellationToken ct);
}

namespace Connector.Core;

public enum DiagnosticStatus { Ok, Warning, Error }

/// <summary>Résultat d'un contrôle de diagnostic, écrit pour être lu par le client (ce qui marche, ce qu'il faut corriger).</summary>
public sealed record DiagnosticResult(string Check, DiagnosticStatus Status, string Detail);

/// <summary>Port optionnel d'un référentiel : ouvre réellement la connexion d'écriture (sans rien écrire) pour valider identifiants et chemins.</summary>
public interface IConnectionProbe
{
    Task<string> ProbeAsync(CancellationToken ct);
}

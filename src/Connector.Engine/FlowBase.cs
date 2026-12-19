using Connector.Core;

namespace Connector.Engine;

/// <summary>Garde-fou commun : après trop d'erreurs d'affilée (boutique ou Sage indisponible), le flux s'arrête.</summary>
internal sealed class CircuitBreaker(int threshold = 10)
{
    private int _consecutive;

    public void Success() => _consecutive = 0;
    public bool Failure() => ++_consecutive >= threshold;
}

public static class Errors
{
    /// <summary>Message lisible pour le journal : les rejets métiers sont exposés tels quels.</summary>
    public static string Describe(Exception ex) =>
        ex is RejectedException ? ex.Message : $"{ex.GetType().Name} : {ex.Message}";
}

using System.Security.Cryptography;
using System.Text.Json;

namespace Connector.Core;

/// <summary>Correspondance SageId ↔ identifiant boutique, par plateforme et par type d'entité.</summary>
public sealed record MapEntry(string Platform, string Entity, string SageId, string ExternalId, string? Hash, DateTime UpdatedUtc);

public interface IIdMap
{
    Task<MapEntry?> GetBySageIdAsync(string platform, string entity, string sageId, CancellationToken ct);
    Task<MapEntry?> GetByExternalIdAsync(string platform, string entity, string externalId, CancellationToken ct);
    Task SaveAsync(MapEntry entry, CancellationToken ct);

    /// <summary>Entrées d'une entité, éventuellement limitées à un état (champ Hash), de la plus ancienne à la plus récente.</summary>
    Task<IReadOnlyList<MapEntry>> ListAsync(string platform, string entity, string? hash, int max, CancellationToken ct);
}

public enum JournalLevel { Info, Warning, Error }

public interface IJournal
{
    void Write(JournalLevel level, string flow, string key, string message);
}

/// <summary>
/// Un élément en échec qui sera réessayé : la raison est écrite pour être lue par le client (ce qu'il doit corriger).
/// ActionRequired passe à vrai quand le nombre d'essais dépasse le seuil : l'élément n'est pas abandonné, il est mis en avant.
/// </summary>
public sealed record RetryEntry(
    string Platform, string Flow, string Key, string ExternalId, int Attempts, string Reason,
    DateTime FirstUtc, DateTime LastUtc, DateTime NextUtc, bool ActionRequired);

/// <summary>File de réessai persistante : survit aux redémarrages et aux exécutions.</summary>
public interface IRetryStore
{
    Task<RetryEntry?> GetAsync(string platform, string flow, string key, CancellationToken ct);
    Task SaveAsync(RetryEntry entry, CancellationToken ct);
    Task RemoveAsync(string platform, string flow, string key, CancellationToken ct);
    Task<IReadOnlyList<RetryEntry>> ListAsync(string platform, string flow, CancellationToken ct);
}

/// <summary>Empreinte d'un objet canonique, pour ne republier que ce qui a changé.</summary>
public static class Hasher
{
    public static string Compute<T>(T value) where T : notnull
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}

public sealed class FlowReport(string flow)
{
    public string Flow { get; } = flow;
    public int Created { get; set; }
    public int Updated { get; set; }
    public int Unchanged { get; set; }
    public int Skipped { get; set; }
    public int Errors { get; set; }

    public override string ToString() =>
        $"{Flow} : {Created} créé(s), {Updated} mis à jour, {Unchanged} inchangé(s), {Skipped} ignoré(s), {Errors} erreur(s)";
}

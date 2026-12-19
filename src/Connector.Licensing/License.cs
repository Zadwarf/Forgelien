using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Connector.Licensing;

/// <summary>Contenu d'une licence : ce que le client a payé, et jusqu'à quand.</summary>
/// <param name="LicenseId">Identifiant stable du client/contrat (ne change pas d'un renouvellement à l'autre).</param>
/// <param name="Customer">Nom du client, pour les messages.</param>
/// <param name="Companies">Sociétés couvertes (noms de Config.json) ; "*" = toutes.</param>
/// <param name="Plugins">Types de boutique couverts (woocommerce, shopify...) ; "*" = tous.</param>
/// <param name="IssuedUtc">Date d'émission (sert à détecter une horloge très en retard).</param>
/// <param name="ValidUntilUtc">Fin de la période payée.</param>
/// <param name="GraceDays">Jours de tolérance après la fin de période : le connecteur continue, en avertissant, le temps que le paiement ou le renouvellement arrive.</param>
public sealed record LicensePayload(
    string LicenseId,
    string Customer,
    string[] Companies,
    string[] Plugins,
    DateTime IssuedUtc,
    DateTime ValidUntilUtc,
    int GraceDays);

/// <summary>Fichier de licence : le contenu (octets exacts signés) et sa signature ECDSA P-256 / SHA-256.</summary>
public sealed record LicenseFile(string Payload, string Signature)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static LicenseFile Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<LicenseFile>(json, Json)
                   ?? throw new InvalidDataException("licence vide");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("fichier de licence illisible : " + ex.Message);
        }
    }
}

/// <summary>Signature (outil d'émission, clé privée) et vérification (connecteur, clé publique intégrée).</summary>
public static class LicenseCrypto
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Génère une paire de clés : (privée PKCS#8 PEM, publique SPKI PEM). La privée ne quitte jamais le poste de l'émetteur.</summary>
    public static (string PrivatePem, string PublicPem) GenerateKeyPair()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportPkcs8PrivateKeyPem(), key.ExportSubjectPublicKeyInfoPem());
    }

    public static LicenseFile Sign(LicensePayload payload, string privatePem)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(privatePem);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        var signature = key.SignData(bytes, HashAlgorithmName.SHA256);
        return new LicenseFile(Convert.ToBase64String(bytes), Convert.ToBase64String(signature));
    }

    /// <summary>Vérifie la signature puis lit le contenu. Lève InvalidDataException si la licence est falsifiée ou illisible.</summary>
    public static LicensePayload Verify(LicenseFile file, string publicPem)
    {
        byte[] bytes, signature;
        try
        {
            bytes = Convert.FromBase64String(file.Payload);
            signature = Convert.FromBase64String(file.Signature);
        }
        catch (FormatException)
        {
            throw new InvalidDataException("licence corrompue");
        }

        using var key = ECDsa.Create();
        try { key.ImportFromPem(publicPem); }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new InvalidDataException("clé publique de licence absente ou invalide dans cette version du connecteur");
        }

        if (!key.VerifyData(bytes, signature, HashAlgorithmName.SHA256))
            throw new InvalidDataException("signature invalide (licence modifiée ou émise pour un autre produit)");

        return JsonSerializer.Deserialize<LicensePayload>(Encoding.UTF8.GetString(bytes), Json)
               ?? throw new InvalidDataException("licence vide");
    }
}

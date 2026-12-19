namespace Connector.Store.Sqlite;

/// <summary>Noms des fichiers d'une société dans le dossier de données : partagés par l'exécutable et l'interface.</summary>
public static class StorePaths
{
    public static string SafeName(string company) =>
        string.Concat(company.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    public static string Database(string storeDirectory, string company) => Path.Combine(storeDirectory, SafeName(company) + ".db");

    public static string Lock(string storeDirectory, string company) => Path.Combine(storeDirectory, SafeName(company) + ".lock");
}

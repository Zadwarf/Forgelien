using Connector.Core;

namespace Connector.Host;

/// <summary>Écrit chaque entrée dans la console (pour la tâche planifiée) et dans la base SQLite (historique consultable).</summary>
internal sealed class CompositeJournal(IJournal persistent, string company) : IJournal
{
    private readonly object _lock = new();

    public void Write(JournalLevel level, string flow, string key, string message)
    {
        lock (_lock)
        {
            var color = level switch
            {
                JournalLevel.Error => ConsoleColor.Red,
                JournalLevel.Warning => ConsoleColor.Yellow,
                _ => Console.ForegroundColor
            };

            var previous = Console.ForegroundColor;
            Console.ForegroundColor = color;
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} [{company}] [{flow}] {(string.IsNullOrEmpty(key) ? "" : key + " : ")}{message}");
            Console.ForegroundColor = previous;

            try
            {
                persistent.Write(level, flow, key, message);
            }
            catch (Exception ex)
            {
                // Le journal ne doit jamais faire échouer un flux : on le dit sur la console et on continue.
                Console.Error.WriteLine($"Journal SQLite indisponible : {ex.Message}");
            }
        }
    }
}

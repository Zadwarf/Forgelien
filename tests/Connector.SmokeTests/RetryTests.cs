using Connector.Core;
using Connector.Core.Configuration;
using Connector.Engine;

// Tests de l'idempotence par DO_NoWeb et de la file de réessai : faux Sage, fausse boutique, horloge pilotée.
static class RetryTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        var cfg = new OrderFlowConfig { ClientMode = "Unique", WebCustomerNumber = "WEB" };
        var t0 = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);
        var clock = t0;

        // ---- DO_NoWeb écrit dans la pièce
        var sage = new RetrySage();
        var map = new MemoryMap();
        var retries = new MemoryRetries();
        var journal = new ListJournal();
        var shop = new B2BShop(MakeOrder("1"));
        var flow = new OrderImportFlow(shop, sage, sage, map, journal, cfg, "t", retries: retries, utcNow: () => clock);

        sage.FailWith = new RejectedException("article ABC123 introuvable dans Sage");
        var r1 = await flow.RunAsync(false, ct);
        var e1 = await retries.GetAsync("t", OrderImportFlow.FlowName, "1", ct);
        check(r1.Errors == 1 && e1 is { Attempts: 1, ActionRequired: false } && e1.Reason.Contains("ABC123"), "réessai : échec enregistré avec raison lisible");
        check(e1 is not null && e1.NextUtc == t0.AddMinutes(5), "réessai : premier délai de 5 minutes");

        // ---- pas de nouvel essai avant l'échéance
        sage.Calls = 0;
        clock = t0.AddMinutes(3);
        var r2 = await flow.RunAsync(false, ct);
        check(sage.Calls == 0 && r2.Skipped == 1 && r2.Errors == 0, "réessai : aucune tentative avant l'échéance");

        // ---- délais croissants puis « action requise » (sans abandon)
        var expected = new[] { 15, 30, 60, 60 };
        for (var i = 0; i < expected.Length; i++)
        {
            clock = (await retries.GetAsync("t", OrderImportFlow.FlowName, "1", ct))!.NextUtc.AddSeconds(1);
            await flow.RunAsync(false, ct);
            var e = (await retries.GetAsync("t", OrderImportFlow.FlowName, "1", ct))!;
            check(e.Attempts == i + 2 && e.NextUtc - e.LastUtc == TimeSpan.FromMinutes(expected[i]), $"réessai : essai {i + 2}, délai {expected[i]} min");
        }
        var e5 = (await retries.GetAsync("t", OrderImportFlow.FlowName, "1", ct))!;
        check(e5.ActionRequired && journal.Entries.Any(x => x.Level == JournalLevel.Error && x.Message.Contains("ACTION REQUISE")), "réessai : « action requise » après 5 essais, signalée au journal");

        // ---- le client corrige : la commande passe et sort de la file
        sage.FailWith = null;
        clock = e5.NextUtc.AddSeconds(1);
        var r3 = await flow.RunAsync(false, ct);
        check(r3.Created == 1 && await retries.GetAsync("t", OrderImportFlow.FlowName, "1", ct) is null, "réessai : commande corrigée, créée et retirée de la file");
        check(sage.Created.Single().WebNumber == "WC1", "DO_NoWeb : numéro de commande web transmis au writer");

        // ---- commande annulée : sort de la file
        var cancelShop = new B2BShop();
        await retries.SaveAsync(new RetryEntry("t", OrderImportFlow.FlowName, "9", "9", 2, "x", t0, t0, t0, false), ct);
        await new OrderImportFlow(cancelShop, sage, sage, map, journal, cfg, "t", retries: retries, utcNow: () => clock).RunAsync(false, ct);
        check(await retries.GetAsync("t", OrderImportFlow.FlowName, "9", ct) is null, "réessai : commande annulée retirée de la file");

        // ---- simulation : ni file ni création
        var dry = new RetrySage { FailWith = new RejectedException("x") };
        var dryRetries = new MemoryRetries();
        await new OrderImportFlow(new B2BShop(MakeOrder("2")), dry, dry, new MemoryMap(), journal, cfg, "t", retries: dryRetries, utcNow: () => clock).RunAsync(true, ct);
        check(dry.Created.Count == 0 && (await dryRetries.ListAsync("t", OrderImportFlow.FlowName, ct)).Count == 0, "réessai : la simulation n'écrit rien");

        // ---- idempotence : pièce retrouvée par DO_NoWeb alors que DO_Ref a été modifié dans Sage
        var edited = new RetrySage();
        edited.WebNumbers["WC7"] = "BC042";   // pièce BC042 : DO_NoWeb = WC7, DO_Ref réécrit à la main (absent de la recherche par DO_Ref)
        var m7 = new MemoryMap();
        var rep7 = await new OrderImportFlow(new B2BShop(MakeOrder("7")), edited, edited, m7, journal, cfg, "t").RunAsync(false, ct);
        check(rep7.Created == 0 && rep7.Skipped == 1 && edited.Created.Count == 0, "DO_NoWeb : pièce au DO_Ref modifié non dupliquée");
        check((await m7.GetByExternalIdAsync("t", OrderImportFlow.OrderEntity, "7", ct))?.SageId == "BC042", "DO_NoWeb : correspondance reconstituée");

        // ---- idempotence : mode DO_Ref seul (ancien comportement), pas d'écriture de DO_NoWeb
        var legacy = new RetrySage();
        legacy.WebNumbers["WC8"] = "BC043";
        var cfgRef = new OrderFlowConfig { ClientMode = "Unique", WebCustomerNumber = "WEB", IdempotenceField = "DO_Ref" };
        await new OrderImportFlow(new B2BShop(MakeOrder("8")), legacy, legacy, new MemoryMap(), journal, cfgRef, "t").RunAsync(false, ct);
        check(legacy.Created.Single().WebNumber is null, "DO_Ref : DO_NoWeb non écrit en mode DO_Ref");

        // ---- validation de configuration
        var bad = new ConnectorConfig();
        bad.Companies.Add(new CompanyConfig { Name = "X", Referential = { Type = "a" }, Shop = { Type = "b" },
            Orders = { Enabled = true, WebCustomerNumber = "W", IdempotenceField = "Autre", Retry = { BackoffMinutes = new() } } });
        var errs = bad.Validate();
        check(errs.Any(x => x.Contains("IdempotenceField")) && errs.Any(x => x.Contains("BackoffMinutes")), "config : IdempotenceField et BackoffMinutes validés");
    }

    private static Order MakeOrder(string number)
    {
        var a = new Address("Jean", "Dupont", null, "1 rue A", null, "75001", "Paris", "FR", null, "jean@exemple.fr");
        var lines = new List<OrderLine> { new("A1", "Café", 1, 10m, OrderLineKind.Product) };
        return new Order(number, number, new DateTime(2026, 11, 20), "EUR", null, "jean@exemple.fr", a, a, lines, 0, 10m, "Carte", null,
            Buyer.From(null, null), "stripe", true);
    }
}

sealed class MemoryRetries : IRetryStore
{
    private readonly Dictionary<(string, string, string), RetryEntry> _items = new();
    public Task<RetryEntry?> GetAsync(string platform, string flow, string key, CancellationToken ct) =>
        Task.FromResult(_items.TryGetValue((platform, flow, key), out var e) ? e : null);
    public Task SaveAsync(RetryEntry entry, CancellationToken ct) { _items[(entry.Platform, entry.Flow, entry.Key)] = entry; return Task.CompletedTask; }
    public Task RemoveAsync(string platform, string flow, string key, CancellationToken ct) { _items.Remove((platform, flow, key)); return Task.CompletedTask; }
    public Task<IReadOnlyList<RetryEntry>> ListAsync(string platform, string flow, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RetryEntry>>(_items.Values.Where(e => e.Platform == platform && e.Flow == flow).ToList());
}

sealed class RetrySage : IOrderSink, IReferentialLookup
{
    public List<OrderSinkRequest> Created { get; } = new();
    public Dictionary<string, string> WebNumbers { get; } = new();
    public Exception? FailWith { get; set; }
    public int Calls { get; set; }
    private int _seq = 1;

    public Task<OrderSinkResult> CreateOrderAsync(OrderSinkRequest request, CancellationToken ct)
    {
        Calls++;
        if (FailWith is not null) throw FailWith;
        Created.Add(request);
        return Task.FromResult(new OrderSinkResult($"BC{_seq++:000}", request.Order.TotalInclTax));
    }

    public Task<string?> FindDocumentNumberByReferenceAsync(string reference, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<string?> FindDocumentNumberByWebNumberAsync(string webNumber, CancellationToken ct) =>
        Task.FromResult(WebNumbers.TryGetValue(webNumber, out var n) ? n : null);
    public Task<string?> FindCustomerNumberByEmailAsync(string email, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<string?> FindCustomerNumberBySiretAsync(string siret, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<decimal?> GetDocumentTotalInclTaxAsync(string documentNumber, CancellationToken ct) => Task.FromResult<decimal?>(null);
}

// Base SQLite réelle : la file de réessai survit à une réouverture (redémarrage du service) et alimente l'interface.
static class SqliteRetryTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        var path = Path.Combine(Path.GetTempPath(), "retry-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var t = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);
            var store = new Connector.Store.Sqlite.SqliteStore(path, "ACME");
            await store.SaveAsync(new RetryEntry("woo", "commandes", "55", "55", 2, "client introuvable", t, t, t.AddMinutes(15), false), ct);
            store.Write(JournalLevel.Error, "commandes", "55", "client introuvable");
            store.Write(JournalLevel.Info, "commandes", "", "1 commande(s) à traiter.");

            var reopened = new Connector.Store.Sqlite.SqliteStore(path, "ACME");
            var e = await reopened.GetAsync("woo", "commandes", "55", ct);
            check(e is { Attempts: 2, Reason: "client introuvable" } && e.NextUtc == t.AddMinutes(15), "sqlite : file de réessai conservée après réouverture");

            await reopened.SaveAsync(e! with { Attempts = 3, ActionRequired = true }, ct);
            check((await reopened.ListAllRetriesAsync(ct)).Single() is { Attempts: 3, ActionRequired: true, FirstUtc: var f } && f == t, "sqlite : mise à jour d'une entrée (date de premier échec conservée)");

            await reopened.RetryNowAsync("woo", "commandes", "55", ct);
            check((await reopened.GetAsync("woo", "commandes", "55", ct))!.NextUtc <= DateTime.UtcNow, "sqlite : « réessayer maintenant »");

            var errors = await reopened.ListJournalAsync(null, JournalLevel.Error, 10, ct);
            var all = await reopened.ListJournalAsync("commandes", null, 10, ct);
            check(errors.Count == 1 && all.Count == 2 && all[0].Level == JournalLevel.Info, "sqlite : lecture du journal filtrée par niveau, plus récent d'abord");

            await reopened.RemoveAsync("woo", "commandes", "55", ct);
            check((await reopened.ListAllRetriesAsync(ct)).Count == 0, "sqlite : entrée retirée de la file");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch (IOException) { }
        }
    }
}

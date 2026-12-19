using System.Net;
using System.Text;
using Connector.Licensing;

// Tests de la licence : signature, périodes, couverture, renouvellement, horloge. Clés générées à la volée.
static class LicensingTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        var (priv, pub) = LicenseCrypto.GenerateKeyPair();
        var (otherPriv, _) = LicenseCrypto.GenerateKeyPair();
        var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        LicensePayload Make(DateTime until, string id = "C-1", string[]? companies = null, string[]? plugins = null, int grace = 15) =>
            new(id, "Société X", companies ?? new[] { "*" }, plugins ?? new[] { "*" }, until.AddMonths(-1), until, grace);

        // ------------------------------------------------------------ signature
        var payload = Make(now.AddDays(20));
        var file = LicenseCrypto.Sign(payload, priv);
        check(Same(LicenseCrypto.Verify(LicenseFile.Parse(file.ToJson()), pub), payload), "licence : signature puis vérification, contenu identique");
        check(Throws(() => LicenseCrypto.Verify(LicenseCrypto.Sign(payload, otherPriv), pub)), "licence : signée avec une autre clé privée = refusée");

        var tampered = Make(now.AddYears(5));
        var forged = file with { Payload = Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(tampered)) };
        check(Throws(() => LicenseCrypto.Verify(forged, pub)), "licence : date d'échéance modifiée à la main = signature invalide");
        check(Throws(() => LicenseCrypto.Verify(file, "# non initialisée")), "licence : clé publique non initialisée = refusée avec message");
        check(Throws(() => LicenseFile.Parse("pas du json")), "licence : fichier illisible = refusé");

        // ------------------------------------------------------------ périodes
        check(LicenseChecker.CheckPeriod(payload, now) is { State: LicenseState.Valid, DaysLeft: 20 }, "licence : période payée en cours");
        check(LicenseChecker.CheckPeriod(payload, payload.ValidUntilUtc) is { State: LicenseState.Valid }, "licence : valide jusqu'à l'instant d'échéance");
        var grace = LicenseChecker.CheckPeriod(payload, payload.ValidUntilUtc.AddDays(3));
        check(grace.State == LicenseState.Grace && grace.Allowed && grace.DaysLeft == 12, "licence : tolérance après l'échéance (fonctionne, avertit)");
        check(LicenseChecker.CheckPeriod(payload, payload.ValidUntilUtc.AddDays(16)) is { State: LicenseState.Expired, Allowed: false }, "licence : tolérance terminée = bloquée");
        check(LicenseChecker.CheckPeriod(payload, payload.IssuedUtc.AddDays(-10)) is { State: LicenseState.Invalid }, "licence : horloge très antérieure à l'émission = refusée");

        // ------------------------------------------------------------ couverture
        var scoped = Make(now.AddDays(20), companies: new[] { "ACME" }, plugins: new[] { "shopify" });
        check(LicenseChecker.Check(scoped, now, "acme", "Shopify").Allowed, "licence : société et boutique couvertes (casse ignorée)");
        check(LicenseChecker.Check(scoped, now, "AUTRE", "shopify") is { State: LicenseState.Invalid }, "licence : société non couverte refusée");
        check(LicenseChecker.Check(scoped, now, "ACME", "woocommerce") is { State: LicenseState.Invalid }, "licence : boutique non couverte refusée");
        check(LicenseChecker.Check(payload, now, "N'IMPORTE", "autreboutique").Allowed, "licence : \"*\" couvre tout");

        // ------------------------------------------------------------ registre des licences émises et tableau de suivi
        {
            var reg = Path.Combine(Path.GetTempPath(), "reg-" + Guid.NewGuid().ToString("N"), "licences-emises.jsonl");
            LicenseIssue Issue(string id, string customer, DateTime from, int months, decimal? price, string plugin = "woocommerce") =>
                new(id, customer, new[] { "*" }, new[] { plugin }, from, from, from.AddMonths(months).AddDays(-1).AddHours(23).AddMinutes(59), 15, price);

            check(LicenseRegistry.Load(reg).Count == 0, "registre : absent = vide, pas d'erreur");
            LicenseRegistry.Append(reg, Issue("A", "Bijou SARL", new DateTime(2026, 10, 1), 1, 49m));
            LicenseRegistry.Append(reg, Issue("A", "Bijou SARL", new DateTime(2026, 11, 1), 1, 49m));            // renouvellement
            LicenseRegistry.Append(reg, Issue("B", "Déco & Cie", new DateTime(2026, 9, 1), 1, 79m, "shopify"));   // échue le 30/09, tolérance finie
            LicenseRegistry.Append(reg, Issue("C", "Thé <Vert>", new DateTime(2026, 10, 15), 1, 39m));          // échue le 14/11 : en tolérance le 20/11
            LicenseRegistry.Append(reg, Issue("D", "Annuel SA", new DateTime(2025, 12, 15), 12, 40m, "*"));      // jusqu'au 14/12 : échéance sous 30 j
            var issues = LicenseRegistry.Load(reg);
            check(issues.Count == 5 && issues[1].MonthlyPriceExclTax == 49m && issues[2].Customer == "Déco & Cie", "registre : émissions ajoutées puis relues");

            var s = LicenseRegistry.Summarize(issues, now);
            var a = s.Contracts.Single(c => c.Latest.LicenseId == "A");
            check(s.Contracts.Count == 4 && a.IssueCount == 2 && a.Latest.ValidFromUtc == new DateTime(2026, 11, 1) && a.State == LicenseState.Valid,
                  "registre : un contrat = sa dernière émission (renouvellements comptés)");
            check(s.Active == 2 && s.InGrace == 1 && s.Expired == 1 && s.ExpiringWithin30Days == 2,
                  "registre : actives, en tolérance, échues, échéances sous 30 jours");
            check(s.MonthlyRecurringRevenue == 49m + 39m + 40m, "registre : revenu mensuel = contrats actifs ou en tolérance");
            check(s.ActiveByPlugin["woocommerce"] == 2 && s.ActiveByPlugin["toutes"] == 1 && !s.ActiveByPlugin.ContainsKey("shopify"),
                  "registre : licences actives par boutique");
            check(s.ByMonth.Single(m => m.Month == "2025-12").Revenue == 480m && LicenseRegistry.Months(issues[4]) == 12,
                  "registre : montant facturé par mois d'émission (12 mois x 40 €)");
            var html = LicenseRegistry.ToHtml(s);
            check(html.Contains("Thé &lt;Vert&gt;") && html.Contains("Déco &amp; Cie") && html.Contains("tolérance") && !html.Contains("<Vert>"),
                  "tableau de suivi : HTML autonome, noms de clients échappés");
            File.AppendAllText(reg, "pas du json\n");
            check(Throws(() => LicenseRegistry.Load(reg)), "registre : ligne illisible = erreur avec numéro de ligne");
            Directory.Delete(Path.GetDirectoryName(reg)!, true);
        }

        // ------------------------------------------------------------ gestionnaire de fichier
        var dir = Path.Combine(Path.GetTempPath(), "lic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "License.lic");
            var absent = await new LicenseManager(path, pub, null).LoadAsync(now, ct);
            check(absent.License is null && absent.Error!.Contains("aucun fichier"), "gestionnaire : fichier absent signalé");

            File.WriteAllText(path, file.ToJson());
            var spy = new SpyRenewer(RenewalOutcome.Unreachable);
            var far = await new LicenseManager(path, pub, spy, renewWindowDays: 10).LoadAsync(now, ct);
            check(Same(far.License, payload) && spy.Calls == 0, "gestionnaire : loin de l'échéance, le serveur de licences n'est pas sollicité");

            var near = await new LicenseManager(path, pub, spy, 30).LoadAsync(now, ct);
            check(spy.Calls == 1 && Same(near.License, payload) && near.Notes.Any(n => n.Contains("impossible")), "gestionnaire : serveur injoignable = licence actuelle conservée, note");

            // renouvellement accepté
            var next = LicenseCrypto.Sign(payload with { ValidUntilUtc = payload.ValidUntilUtc.AddMonths(1), IssuedUtc = now }, priv).ToJson();
            var ok = await new LicenseManager(path, pub, new SpyRenewer(RenewalOutcome.Renewed, next), 30).LoadAsync(now, ct);
            check(ok.License!.ValidUntilUtc == payload.ValidUntilUtc.AddMonths(1) && File.ReadAllText(path) == next && !File.Exists(path + ".tmp"),
                  "gestionnaire : renouvellement en ligne écrit dans le fichier (atomique) et appliqué");

            // renouvellement d'un autre contrat, falsifié, ou sans gain : ignorés
            File.WriteAllText(path, file.ToJson());
            var otherContract = LicenseCrypto.Sign(Make(now.AddYears(1), id: "AUTRE"), priv).ToJson();
            var r1 = await new LicenseManager(path, pub, new SpyRenewer(RenewalOutcome.Renewed, otherContract), 30).LoadAsync(now, ct);
            check(Same(r1.License, payload) && File.ReadAllText(path) == file.ToJson(), "gestionnaire : licence d'un autre contrat reçue = ignorée");
            var wrongKey = LicenseCrypto.Sign(Make(now.AddYears(1)), otherPriv).ToJson();
            var r2 = await new LicenseManager(path, pub, new SpyRenewer(RenewalOutcome.Renewed, wrongKey), 30).LoadAsync(now, ct);
            check(Same(r2.License, payload) && r2.Notes.Any(n => n.Contains("ignoré")), "gestionnaire : licence reçue mal signée = ignorée");
            var older = LicenseCrypto.Sign(payload with { ValidUntilUtc = payload.ValidUntilUtc.AddDays(-5) }, priv).ToJson();
            var r3 = await new LicenseManager(path, pub, new SpyRenewer(RenewalOutcome.Renewed, older), 30).LoadAsync(now, ct);
            check(Same(r3.License, payload), "gestionnaire : licence reçue plus ancienne = ignorée (pas de retour en arrière)");

            var refused = await new LicenseManager(path, pub, new SpyRenewer(RenewalOutcome.Refused, null, "impayé"), 30).LoadAsync(now, ct);
            check(Same(refused.License, payload) && refused.Notes.Any(n => n.Contains("impayé")), "gestionnaire : renouvellement refusé (impayé) = licence inchangée, motif affiché");

            // licence falsifiée sur disque
            File.WriteAllText(path, (file with { Payload = forged.Payload }).ToJson());
            var bad = await new LicenseManager(path, pub, null).LoadAsync(now, ct);
            check(bad.License is null && bad.Error!.Contains("signature"), "gestionnaire : fichier falsifié sur disque = refusé");

            // horloge reculée
            File.WriteAllText(path, file.ToJson());
            await new LicenseManager(path, pub, null).LoadAsync(now.AddDays(10), ct);
            var rolled = await new LicenseManager(path, pub, null).LoadAsync(now, ct);
            check(rolled.License is null && rolled.Error!.Contains("horloge"), "gestionnaire : horloge reculée de 10 jours détectée");
            var small = await new LicenseManager(path, pub, null).LoadAsync(now.AddDays(10).AddHours(-1), ct);
            check(small.License is not null, "gestionnaire : petit décalage d'horloge toléré");
        }
        finally
        {
            Directory.Delete(dir, true);
        }

        // ------------------------------------------------------------ protocole de renouvellement HTTP
        async Task<RenewalResult> Http(HttpStatusCode code, string body)
        {
            using var r = new HttpLicenseRenewer("https://lic.test/renew", new Stub(code, body));
            return await r.RenewAsync(payload, ct);
        }
        check((await Http(HttpStatusCode.OK, "{}")).Outcome == RenewalOutcome.Renewed, "renouvellement HTTP : 200 = nouvelle licence");
        var pay = await Http(HttpStatusCode.PaymentRequired, "Facture de novembre impayée");
        check(pay.Outcome == RenewalOutcome.Refused && pay.Message.Contains("impayée"), "renouvellement HTTP : 402 = refus avec motif");
        check((await Http(HttpStatusCode.Forbidden, "")).Outcome == RenewalOutcome.Refused, "renouvellement HTTP : 403 = refus");
        check((await Http(HttpStatusCode.InternalServerError, "")).Outcome == RenewalOutcome.Unreachable, "renouvellement HTTP : 500 = serveur injoignable, pas un refus");
        using (var down = new HttpLicenseRenewer("https://lic.test/renew", new Stub(null, "")))
            check((await down.RenewAsync(payload, ct)).Outcome == RenewalOutcome.Unreachable, "renouvellement HTTP : réseau coupé = injoignable");

        // Les enregistrements contenant des tableaux se comparent par référence : comparaison champ à champ.
        static bool Same(LicensePayload? a, LicensePayload b) =>
            a is not null && a.LicenseId == b.LicenseId && a.Customer == b.Customer && a.Companies.SequenceEqual(b.Companies)
            && a.Plugins.SequenceEqual(b.Plugins) && a.IssuedUtc == b.IssuedUtc && a.ValidUntilUtc == b.ValidUntilUtc && a.GraceDays == b.GraceDays;

        static bool Throws(Action a)
        {
            try { a(); return false; } catch (InvalidDataException) { return true; }
        }
    }

    private sealed class SpyRenewer(RenewalOutcome outcome, string? json = null, string message = "indisponible") : ILicenseRenewer
    {
        public int Calls { get; private set; }

        public Task<RenewalResult> RenewAsync(LicensePayload current, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new RenewalResult(outcome, json, message));
        }
    }

    private sealed class Stub(HttpStatusCode? code, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            code is null
                ? throw new HttpRequestException("réseau coupé")
                : Task.FromResult(new HttpResponseMessage(code.Value) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}

using Connector.Licensing;

// Outil de l'émetteur de licences. La clé privée reste sur votre poste (ou dans un coffre) : sans elle, personne ne peut émettre de licence.
const string Usage = """
    LicenseTool keygen  --private private.pem --public public.pem
    LicenseTool issue   --key private.pem --id CLIENT-001 --customer "Société X" [--companies A,B | *] [--plugins woocommerce,shopify | *]
                        [--months 1] [--from AAAA-MM-JJ] [--grace 15] [--price 49] [--note "..."] [--registry fichier.jsonl] --out CLIENT-001.lic
    LicenseTool inspect --file CLIENT-001.lic --public public.pem
    LicenseTool report  [--registry fichier.jsonl] [--out suivi-licences.html]

      issue  : la période commence à --from (défaut : aujourd'hui) et dure --months mois ; --grace = jours de tolérance après l'échéance ;
               --price = prix mensuel HT du contrat. Chaque émission est ajoutée au registre (défaut : licences-emises.jsonl,
               dans le dossier de la clé privée).
      report : résumé en console et tableau de suivi HTML (licences actives, en tolérance, échéances, revenu mensuel).
    """;

try
{
    if (args.Length == 0) { Console.WriteLine(Usage); return 2; }
    var opt = Parse(args.Skip(1).ToArray());

    switch (args[0])
    {
        case "keygen":
        {
            var (priv, pub) = LicenseCrypto.GenerateKeyPair();
            var privPath = Need(opt, "private");
            if (File.Exists(privPath)) throw new InvalidOperationException($"{privPath} existe déjà : refus d'écraser une clé privée.");
            File.WriteAllText(privPath, priv);
            File.WriteAllText(Need(opt, "public"), pub);
            Console.WriteLine("Clés générées. Sauvegardez la clé PRIVÉE hors ligne (coffre) : perdue, plus aucune licence ne peut être émise ;");
            Console.WriteLine("copiée chez un client, il peut s'émettre des licences. La clé publique se compile dans le connecteur");
            Console.WriteLine("(src/Connector.Host/license-public.pem), puis recompilez et redistribuez.");
            return 0;
        }
        case "issue":
        {
            var from = opt.TryGetValue("from", out var f) ? DateTime.Parse(f, null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal) : DateTime.UtcNow.Date;
            var months = int.Parse(opt.GetValueOrDefault("months", "1"));
            if (months < 1 || months > 24) throw new ArgumentException("--months doit être entre 1 et 24.");
            var payload = new LicensePayload(
                Need(opt, "id"), Need(opt, "customer"),
                opt.GetValueOrDefault("companies", "*").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                opt.GetValueOrDefault("plugins", "*").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                DateTime.UtcNow, from.AddMonths(months).AddDays(-1).AddHours(23).AddMinutes(59),
                int.Parse(opt.GetValueOrDefault("grace", "15")));
            decimal? price = opt.TryGetValue("price", out var pr)
                ? decimal.Parse(pr.Replace(',', '.'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture)
                : null;
            if (price < 0) throw new ArgumentException("--price ne peut pas être négatif.");
            var keyPath = Need(opt, "key");
            File.WriteAllText(Need(opt, "out"), LicenseCrypto.Sign(payload, File.ReadAllText(keyPath)).ToJson());

            var registry = RegistryPath(opt, keyPath);
            LicenseRegistry.Append(registry, new LicenseIssue(payload.LicenseId, payload.Customer, payload.Companies, payload.Plugins,
                payload.IssuedUtc, from, payload.ValidUntilUtc, payload.GraceDays, price, opt.GetValueOrDefault("note")));
            Console.WriteLine($"Licence émise : {payload.Customer}, valable jusqu'au {payload.ValidUntilUtc:dd/MM/yyyy} (+{payload.GraceDays} j de tolérance).");
            Console.WriteLine($"Enregistrée dans le registre : {Path.GetFullPath(registry)}");
            return 0;
        }
        case "report":
        {
            var registry = RegistryPath(opt, null);
            var issues = LicenseRegistry.Load(registry);
            if (issues.Count == 0) throw new InvalidOperationException($"registre vide ou absent : {Path.GetFullPath(registry)}");
            var s = LicenseRegistry.Summarize(issues, DateTime.UtcNow);
            Console.WriteLine($"Clients : {s.Contracts.Count} | actives : {s.Active} | en tolérance : {s.InGrace} | échéance sous 30 j : {s.ExpiringWithin30Days} | échues : {s.Expired}");
            Console.WriteLine($"Revenu mensuel HT (actives + tolérance) : {s.MonthlyRecurringRevenue:0.00} €");
            foreach (var c in s.Contracts.Where(c => c.State == LicenseState.Grace))
                Console.WriteLine($"  À relancer : {c.Latest.Customer} ({c.Latest.LicenseId}), échue le {c.Latest.ValidUntilUtc:dd/MM/yyyy}");
            var outPath = opt.GetValueOrDefault("out", "suivi-licences.html");
            File.WriteAllText(outPath, LicenseRegistry.ToHtml(s), new System.Text.UTF8Encoding(false));
            Console.WriteLine($"Tableau de suivi : {Path.GetFullPath(outPath)}");
            return 0;
        }
        case "inspect":
        {
            var p = LicenseCrypto.Verify(LicenseFile.Parse(File.ReadAllText(Need(opt, "file"))), File.ReadAllText(Need(opt, "public")));
            Console.WriteLine($"Signature valide.\nContrat      : {p.LicenseId}\nClient       : {p.Customer}\nSociétés     : {string.Join(", ", p.Companies)}\nBoutiques    : {string.Join(", ", p.Plugins)}\nÉmise le     : {p.IssuedUtc:dd/MM/yyyy}\nValable jusqu'au : {p.ValidUntilUtc:dd/MM/yyyy} (+{p.GraceDays} j)\nÉtat         : {LicenseChecker.CheckPeriod(p, DateTime.UtcNow).Message}");
            return 0;
        }
        default:
            Console.WriteLine(Usage);
            return 2;
    }
}
catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException or FormatException or KeyNotFoundException)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

static Dictionary<string, string> Parse(string[] a)
{
    var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < a.Length; i++)
    {
        if (!a[i].StartsWith("--") || i + 1 >= a.Length) throw new ArgumentException($"Argument invalide : {a[i]}");
        d[a[i][2..]] = a[++i];
    }
    return d;
}

static string RegistryPath(Dictionary<string, string> d, string? keyPath) =>
    d.TryGetValue("registry", out var r) && !string.IsNullOrWhiteSpace(r)
        ? r
        : Path.Combine(keyPath is null ? "." : Path.GetDirectoryName(Path.GetFullPath(keyPath))!, "licences-emises.jsonl");

static string Need(Dictionary<string, string> d, string key) =>
    d.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : throw new ArgumentException($"--{key} est obligatoire.");

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;

namespace Connectors.PrestaShop;

public sealed class PrestaShopApiException(HttpStatusCode status, string message)
    : Exception($"PrestaShop {(int)status} : {message}")
{
    public HttpStatusCode StatusCode { get; } = status;
}

/// <summary>
/// Client du Webservice PrestaShop (/api). Tout passe en XML, y compris la lecture : le format JSON du Webservice
/// est signalé comme instable sur certaines versions, et l'écriture exige de toute façon du XML.
/// </summary>
public sealed class PrestaShopClient : IDisposable
{
    private const int MaxAttempts = 3;

    private readonly HttpClient _http;
    private readonly PrestaShopConfig _config;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public PrestaShopClient(PrestaShopConfig config, HttpMessageHandler? handler = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _config = config;
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = new Uri(config.BaseUrl.TrimEnd('/') + "/api/");
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(5, config.TimeoutSeconds));
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(config.ApiKey + ":")));
    }

    public void Dispose() => _http.Dispose();

    // ---- Opérations ---------------------------------------------------------------------------

    /// <summary>GET. « query » est déjà encodée (voir Filter).</summary>
    public Task<XDocument> GetAsync(string resource, string? query, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, resource, query, null, retryServerErrors: true, ct);

    /// <summary>POST (création). Jamais rejoué après une erreur serveur : la création a pu aboutir.</summary>
    public Task<XDocument> PostAsync(string resource, XDocument body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, resource, null, body, retryServerErrors: false, ct);

    /// <summary>PUT (remplacement complet : rejouable sans risque).</summary>
    public Task<XDocument> PutAsync(string resource, XDocument body, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, resource, null, body, retryServerErrors: true, ct);

    /// <summary>Identifiants d'une liste (display=[id]), qu'ils soient en attribut ou en élément.</summary>
    public async Task<List<long>> ListIdsAsync(string resource, string filters, CancellationToken ct)
    {
        var doc = await GetAsync(resource, filters + "&display=[id]", ct);
        return PrestaShopXml.ListItems(doc).Select(PrestaShopXml.IdOf).Where(i => i > 0).ToList();
    }

    /// <summary>Filtre d'égalité exacte : filter[champ]=[valeur]. Refuse les caractères qui changent le sens du filtre.</summary>
    public static string Filter(string field, string value)
    {
        if (value.IndexOfAny(new[] { '|', ',', '[', ']', '%', '&', '\\' }) >= 0)
            throw new Connector.Core.RejectedException($"« {value} » contient un caractère non pris en charge par les filtres PrestaShop (| , [ ] % & \\)");
        return $"filter[{field}]=[{Uri.EscapeDataString(value)}]";
    }

    // ---- Transport ----------------------------------------------------------------------------

    private async Task<XDocument> SendAsync(HttpMethod method, string resource, string? query, XDocument? body, bool retryServerErrors, CancellationToken ct)
    {
        var url = resource;
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(query)) parts.Add(query);
        if (_config.ShopId > 0) parts.Add("id_shop=" + _config.ShopId);
        if (parts.Count > 0) url += "?" + string.Join("&", parts);

        var payload = body?.Declaration is null && body is not null
            ? new XDocument(new XDeclaration("1.0", "UTF-8", null), body.Root).ToString()
            : body?.ToString();

        for (var attempt = 1; ; attempt++)
        {
            var last = attempt >= MaxAttempts;
            HttpResponseMessage response;
            string text;
            try
            {
                using var request = new HttpRequestMessage(method, url);
                if (payload is not null) request.Content = new StringContent(payload, Encoding.UTF8, "application/xml");
                response = await _http.SendAsync(request, ct);
                text = await response.Content.ReadAsStringAsync(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (!retryServerErrors || last) throw new PrestaShopApiException(HttpStatusCode.ServiceUnavailable, $"boutique injoignable : {ex.Message}");
                await _delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
                continue;
            }

            using (response)
            {
                var code = (int)response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    try { return XDocument.Parse(text); }
                    catch (System.Xml.XmlException) { throw new PrestaShopApiException(response.StatusCode, $"réponse illisible : {Truncate(text)}"); }
                }

                // 429 : refusée avant exécution, rejouable pour toutes les méthodes.
                var retry = !last && (code == 429 || (code >= 500 && retryServerErrors));
                if (retry)
                {
                    await _delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
                    continue;
                }

                throw new PrestaShopApiException(response.StatusCode, Describe(text));
            }
        }
    }

    /// <summary>Extrait les messages d'erreur du XML de PrestaShop (&lt;errors&gt;&lt;error&gt;&lt;message&gt;).</summary>
    private static string Describe(string body)
    {
        try
        {
            var messages = XDocument.Parse(body).Descendants("error").Select(e => (string?)e.Element("message")?.Value ?? e.Value).ToList();
            if (messages.Count > 0) return string.Join(" ; ", messages);
        }
        catch (System.Xml.XmlException) { }
        return string.IsNullOrWhiteSpace(body) ? "réponse vide (clé du Webservice refusée ou droits insuffisants ?)" : Truncate(body);
    }

    private static string Truncate(string s) => s.Length <= 400 ? s : s[..400] + "…";
}

/// <summary>Lecture et écriture des nœuds XML de PrestaShop.</summary>
public static class PrestaShopXml
{
    /// <summary>Éléments d'une liste : enfants du nœud pluriel (products, orders...).</summary>
    public static IEnumerable<XElement> ListItems(XDocument doc) =>
        doc.Root?.Elements().FirstOrDefault()?.Elements() ?? Enumerable.Empty<XElement>();

    /// <summary>Identifiant d'un élément de liste : attribut id, sinon sous-élément id.</summary>
    public static long IdOf(XElement item) =>
        long.TryParse((string?)item.Attribute("id") ?? item.Element("id")?.Value, out var id) ? id : 0;

    public static string? Text(XElement parent, string name)
    {
        var el = parent.Element(name);
        if (el is null) return null;
        var lang = el.Element("language");
        var value = (lang ?? el).Value.Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>Écrit un champ simple (créé s'il manque).</summary>
    public static void Set(XElement parent, string name, string? value)
    {
        var el = parent.Element(name);
        if (el is null) parent.Add(el = new XElement(name));
        el.RemoveNodes();
        el.Add(new XCData(value ?? ""));
    }

    /// <summary>Écrit un champ multilingue : la même valeur dans chaque langue présente dans le schéma.</summary>
    public static void SetLang(XElement parent, string name, string value, int fallbackLanguageId)
    {
        var el = parent.Element(name);
        if (el is null) parent.Add(el = new XElement(name));
        var languages = el.Elements("language").ToList();
        if (languages.Count == 0)
        {
            el.Add(new XElement("language", new XAttribute("id", fallbackLanguageId), new XCData(value)));
            return;
        }
        foreach (var l in languages)
        {
            l.RemoveNodes();
            l.Add(new XCData(value));
        }
    }

    public static void Remove(XElement parent, params string[] names)
    {
        foreach (var n in names) parent.Elements(n).Remove();
    }

    /// <summary>Premier enfant de la racine (le nœud de la ressource : product, customer...).</summary>
    public static XElement Resource(XDocument doc, string name) =>
        doc.Root?.Element(name) ?? throw new InvalidDataException($"Réponse PrestaShop sans nœud <{name}>.");

    public static string Decimal(decimal value, int digits = 6) =>
        value.ToString("F" + digits, System.Globalization.CultureInfo.InvariantCulture);

    public static decimal Dec(XElement parent, string name) =>
        decimal.TryParse(Text(parent, name), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0m;
}

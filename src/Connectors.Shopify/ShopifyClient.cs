using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Connectors.Shopify;

public sealed class ShopifyApiException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? StatusCode { get; } = status;
}

/// <summary>Une erreur métier renvoyée par une mutation (champ userErrors).</summary>
public sealed class ShopifyUserErrorException(string operation, IReadOnlyList<string> messages)
    : Exception($"Shopify {operation} : {string.Join(" ; ", messages)}")
{
    public IReadOnlyList<string> Messages { get; } = messages;
}

/// <summary>
/// Client de l'API Admin GraphQL de Shopify (REST est abandonné par Shopify pour les nouvelles applications).
/// Gère le jeton (statique, ou « client credentials » renouvelé avant expiration), la limitation de débit
/// (HTTP 429 et erreur THROTTLED) et les userErrors des mutations.
/// </summary>
public sealed class ShopifyClient : IDisposable
{
    private const int MaxAttempts = 4;

    private readonly ShopifyConfig _config;
    private readonly HttpClient _http;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private string? _token;
    private DateTime _tokenExpiresUtc = DateTime.MaxValue;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    /// <param name="delay">Attente entre deux tentatives (remplaçable dans les tests).</param>
    public ShopifyClient(ShopifyConfig config, HttpMessageHandler? handler = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _config = config;
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(5, config.TimeoutSeconds));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(config.AccessToken)) _token = config.AccessToken;
    }

    public void Dispose()
    {
        _http.Dispose();
        _tokenLock.Dispose();
    }

    private string GraphQlUrl => $"https://{_config.ShopDomain}/admin/api/{_config.ApiVersion}/graphql.json";

    // ---- API publique -------------------------------------------------------------------------

    /// <summary>Exécute une requête ou une mutation et renvoie le nœud « data ».</summary>
    /// <param name="retryOnServerError">À ne passer à true que si l'opération est idempotente (directive @idempotent) : un échec réseau ou 5xx peut avoir été appliqué.</param>
    public async Task<JsonNode> QueryAsync(string query, JsonObject? variables, CancellationToken ct, bool retryOnServerError = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            var last = attempt >= MaxAttempts;
            HttpResponseMessage response;
            string body;
            try
            {
                response = await SendAsync(query, variables, ct);
                body = await response.Content.ReadAsStringAsync(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (!retryOnServerError || last) throw new ShopifyApiException($"Shopify injoignable : {ex.Message}");
                await _delay(Backoff(attempt, null), ct);
                continue;
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && _config.AccessToken == "" && attempt == 1)
                {
                    // Jeton révoqué ou expiré plus tôt que prévu : un renouvellement, puis on rejoue.
                    await RefreshTokenAsync(force: true, ct);
                    continue;
                }

                if ((int)response.StatusCode == 429)
                {
                    // Requête refusée avant exécution : rejouable sans risque, même pour une mutation.
                    if (last) throw new ShopifyApiException("Shopify : limite de débit dépassée (429).", response.StatusCode);
                    await _delay(Backoff(attempt, response.Headers.RetryAfter?.Delta), ct);
                    continue;
                }

                if ((int)response.StatusCode >= 500)
                {
                    if (!retryOnServerError || last) throw new ShopifyApiException($"Shopify {(int)response.StatusCode} : {Truncate(body)}", response.StatusCode);
                    await _delay(Backoff(attempt, null), ct);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    throw new ShopifyApiException($"Shopify {(int)response.StatusCode} : {Truncate(body)}", response.StatusCode);

                JsonNode? root;
                try { root = JsonNode.Parse(body); }
                catch (JsonException) { throw new ShopifyApiException($"Réponse Shopify illisible : {Truncate(body)}", response.StatusCode); }

                if (root?["errors"] is JsonArray errors && errors.Count > 0)
                {
                    if (errors.Any(IsThrottled))
                    {
                        if (last) throw new ShopifyApiException("Shopify : limite de coût GraphQL dépassée (THROTTLED).");
                        await _delay(Backoff(attempt, null), ct);
                        continue;
                    }
                    throw new ShopifyApiException("Shopify GraphQL : " + string.Join(" ; ", errors.Select(e => e?["message"]?.GetValue<string>() ?? e?.ToJsonString())));
                }

                return root?["data"] ?? throw new ShopifyApiException("Réponse Shopify sans données.");
            }
        }
    }

    /// <summary>Exécute une mutation, lève ShopifyUserErrorException si userErrors n'est pas vide, et renvoie le nœud de la mutation.</summary>
    public async Task<JsonNode> MutateAsync(string operation, string query, JsonObject variables, CancellationToken ct, bool idempotent = false)
    {
        var data = await QueryAsync(query, variables, ct, retryOnServerError: idempotent);
        var node = data[operation] ?? throw new ShopifyApiException($"Réponse Shopify : {operation} absent.");
        if (node["userErrors"] is JsonArray ue && ue.Count > 0)
        {
            var messages = ue.Select(e =>
            {
                var field = e?["field"] is JsonArray f ? string.Join(".", f.Select(x => x?.ToString())) : null;
                var msg = e?["message"]?.GetValue<string>() ?? "erreur";
                return field is null ? msg : $"{msg} ({field})";
            }).ToList();
            throw new ShopifyUserErrorException(operation, messages);
        }
        return node;
    }

    // ---- Transport et jeton -------------------------------------------------------------------

    private async Task<HttpResponseMessage> SendAsync(string query, JsonObject? variables, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        var payload = new JsonObject { ["query"] = query };
        if (variables is not null) payload["variables"] = variables.DeepClone();

        using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlUrl)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Shopify-Access-Token", token);
        return await _http.SendAsync(request, ct);
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_token is not null && DateTime.UtcNow < _tokenExpiresUtc) return _token;
        await RefreshTokenAsync(force: false, ct);
        return _token!;
    }

    private async Task RefreshTokenAsync(bool force, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (!force && _token is not null && DateTime.UtcNow < _tokenExpiresUtc) return;

            if (string.IsNullOrWhiteSpace(_config.ClientId) || string.IsNullOrWhiteSpace(_config.ClientSecret))
                throw new ShopifyApiException("Shopify : AccessToken ou ClientId/ClientSecret sont obligatoires.");

            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{_config.ShopDomain}/admin/oauth/access_token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = _config.ClientId,
                    ["client_secret"] = _config.ClientSecret
                })
            };
            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new ShopifyApiException(
                    $"Shopify : obtention du jeton refusée ({(int)response.StatusCode}). Les « client credentials » ne fonctionnent que pour une boutique de la même organisation que l'application. {Truncate(body)}",
                    response.StatusCode);

            var json = JsonNode.Parse(body);
            _token = json?["access_token"]?.GetValue<string>()
                     ?? throw new ShopifyApiException("Shopify : réponse sans access_token.");
            var seconds = json?["expires_in"]?.GetValue<int>() ?? 3600;
            // Marge de 10 minutes pour ne jamais partir avec un jeton qui expire en cours de passage.
            _tokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, seconds - 600));
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    // ---- Utilitaires --------------------------------------------------------------------------

    private static bool IsThrottled(JsonNode? error) =>
        string.Equals(error?["extensions"]?["code"]?.ToString(), "THROTTLED", StringComparison.OrdinalIgnoreCase);

    private static TimeSpan Backoff(int attempt, TimeSpan? retryAfter) =>
        retryAfter is { } r && r > TimeSpan.Zero ? r : TimeSpan.FromSeconds(Math.Min(10, Math.Pow(2, attempt)));

    private static string Truncate(string s) => s.Length <= 500 ? s : s[..500] + "…";

    /// <summary>Échappe une valeur pour la syntaxe de recherche Shopify (guillemets et antislash).</summary>
    public static string QuoteSearchValue(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Normalise un identifiant numérique ou gid en gid complet.</summary>
    public static string ToGid(string type, string idOrGid) =>
        idOrGid.StartsWith("gid://", StringComparison.Ordinal) ? idOrGid : $"gid://shopify/{type}/{idOrGid}";
}

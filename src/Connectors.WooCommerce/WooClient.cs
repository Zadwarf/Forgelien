using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Connectors.WooCommerce;

public sealed class WooApiException(HttpStatusCode statusCode, string? code, string message, string body)
    : Exception($"WooCommerce {(int)statusCode} {code} : {message}")
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string? Code { get; } = code;
    public string Body { get; } = body;
}

/// <summary>Client WooCommerce REST v3 (authentification par clés consumer key/secret, HTTPS obligatoire).</summary>
public sealed class WooClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        // Woo renvoie souvent les nombres sous forme de chaînes ("10.00").
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
        PropertyNameCaseInsensitive = true
    };

    private const int MaxAttempts = 3;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly WooConfig _config;

    public WooClient(WooConfig config, HttpMessageHandler? handler = null)
    {
        _config = config;
        _ownsHttp = true;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = new Uri(config.BaseUrl.TrimEnd('/') + "/wp-json/wc/v3/");
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(5, config.TimeoutSeconds));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!config.QueryStringAuth)
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{config.ConsumerKey}:{config.ConsumerSecret}"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    // ---- Produits ----------------------------------------------------------------------------

    public async Task<WooProduct?> FindProductBySkuAsync(string sku, CancellationToken ct)
    {
        var list = await GetAsync<List<WooProduct>>($"products?sku={Uri.EscapeDataString(sku)}&per_page=1", ct);
        return list?.FirstOrDefault(p => string.Equals(p.Sku, sku, StringComparison.OrdinalIgnoreCase));
    }

    public Task<WooProduct> CreateProductAsync(WooProductWrite body, CancellationToken ct) =>
        SendAsync<WooProduct>(HttpMethod.Post, "products", body, ct);

    public Task<WooProduct> UpdateProductAsync(long id, WooProductWrite body, CancellationToken ct) =>
        SendAsync<WooProduct>(HttpMethod.Put, $"products/{id}", body, ct);

    /// <summary>Variantes d'un produit variable (100 au plus par page).</summary>
    public async Task<List<WooVariation>> GetVariationsAsync(long productId, CancellationToken ct)
    {
        var all = new List<WooVariation>();
        for (var page = 1; ; page++)
        {
            var list = await GetAsync<List<WooVariation>>($"products/{productId}/variations?per_page=100&page={page}", ct) ?? new();
            all.AddRange(list);
            if (list.Count < 100) return all;
        }
    }

    /// <summary>Création, mise à jour et suppression de variantes en un appel. Les erreurs par variante sont renvoyées dans la réponse.</summary>
    public Task<WooVariationBatchResult> BatchVariationsAsync(long productId, WooVariationBatch body, CancellationToken ct) =>
        SendAsync<WooVariationBatchResult>(HttpMethod.Post, $"products/{productId}/variations/batch", body, ct);

    // ---- Clients -----------------------------------------------------------------------------

    public async Task<WooCustomer?> FindCustomerByEmailAsync(string email, CancellationToken ct)
    {
        var list = await GetAsync<List<WooCustomer>>($"customers?email={Uri.EscapeDataString(email)}&role=all&per_page=1", ct);
        return list?.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase));
    }

    public Task<WooCustomer> CreateCustomerAsync(WooCustomerWrite body, CancellationToken ct) =>
        SendAsync<WooCustomer>(HttpMethod.Post, "customers", body, ct);

    public Task<WooCustomer> UpdateCustomerAsync(long id, WooCustomerWrite body, CancellationToken ct) =>
        SendAsync<WooCustomer>(HttpMethod.Put, $"customers/{id}", body, ct);

    // ---- Commandes ---------------------------------------------------------------------------

    public const int OrdersPerPage = 50;

    /// <summary>Une page de commandes dans les statuts demandés, de la plus ancienne à la plus récente (page à partir de 1).</summary>
    public async Task<List<WooOrder>> GetOrdersPageAsync(IEnumerable<string> statuses, int page, CancellationToken ct)
    {
        var status = string.Join(",", statuses);
        return await GetAsync<List<WooOrder>>(
            $"orders?status={Uri.EscapeDataString(status)}&orderby=date&order=asc&per_page={OrdersPerPage}&page={page}", ct)
            ?? new List<WooOrder>();
    }

    public async Task<List<WooPaymentGateway>> GetPaymentGatewaysAsync(CancellationToken ct) =>
        await GetAsync<List<WooPaymentGateway>>("payment_gateways", ct) ?? new List<WooPaymentGateway>();

    public Task UpdateOrderAsync(long id, WooOrderUpdate body, CancellationToken ct) =>
        SendAsync<WooOrder>(HttpMethod.Put, $"orders/{id}", body, ct);

    public Task AddOrderNoteAsync(long orderId, string note, CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"orders/{orderId}/notes", new WooOrderNote { Note = note }, ct);

    // ---- Mise en service ---------------------------------------------------------------------

    /// <summary>Lecture brute d'une ressource (rapports de totaux, utilisés par le contrôle de mise en service).</summary>
    public async Task<JsonElement> GetJsonAsync(string path, CancellationToken ct) => await GetAsync<JsonElement>(path, ct);

    /// <summary>
    /// Vérifie que la clé a le droit d'écriture : un lot vide (aucune création, modification ni suppression) est refusé avec
    /// une erreur 401 si la clé est en lecture seule, et ne modifie rien sinon.
    /// </summary>
    public Task CheckWriteAccessAsync(CancellationToken ct) =>
        SendAsync<JsonElement>(HttpMethod.Post, "products/batch", new { }, ct);

    // ---- Transport ---------------------------------------------------------------------------

    private Task<T?> GetAsync<T>(string path, CancellationToken ct) => SendAsync<T?>(HttpMethod.Get, path, null, ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, WithAuth(path));
            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), Json), Encoding.UTF8, "application/json");

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, ct);
            }
            catch (HttpRequestException) when (attempt < MaxAttempts && method != HttpMethod.Post)
            {
                await Task.Delay(Backoff(attempt), ct);
                continue;
            }

            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(ct);

                if (response.IsSuccessStatusCode)
                    return JsonSerializer.Deserialize<T>(text, Json)!;

                // Un POST n'est rejoué que sur 429 (rien n'a été traité) : un 5xx a pu créer la ressource.
                var retryable = response.StatusCode == (HttpStatusCode)429
                    || (method != HttpMethod.Post && (int)response.StatusCode is 502 or 503 or 504);

                if (retryable && attempt < MaxAttempts)
                {
                    await Task.Delay(Backoff(attempt), ct);
                    continue;
                }

                throw ToException(response.StatusCode, text);
            }
        }
    }

    private string WithAuth(string path)
    {
        if (!_config.QueryStringAuth) return path;
        var sep = path.Contains('?') ? '&' : '?';
        return $"{path}{sep}consumer_key={Uri.EscapeDataString(_config.ConsumerKey)}&consumer_secret={Uri.EscapeDataString(_config.ConsumerSecret)}";
    }

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Pow(2, attempt));

    private static WooApiException ToException(HttpStatusCode status, string body)
    {
        string? code = null;
        var message = body.Length > 300 ? body[..300] : body;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("code", out var c)) code = c.GetString();
            if (doc.RootElement.TryGetProperty("message", out var m)) message = m.GetString() ?? message;
        }
        catch (JsonException) { /* corps non JSON : on garde le texte brut */ }
        return new WooApiException(status, code, message, body);
    }
}

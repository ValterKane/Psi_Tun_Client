using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace PsiTun.Services;

/// <summary>REST-клиент контроллера mihomo; не-2xx — исключение с телом ответа.</summary>
public sealed class MihomoApiClient : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly string _base;
    private readonly string? _secret;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public MihomoApiClient(int controllerPort, string secret, HttpClient? http = null)
    {
        _base = $"http://127.0.0.1:{controllerPort}";
        _secret = string.IsNullOrEmpty(secret) ? null : secret;
        _ownsHttp = http is null;
        _http = http ?? new HttpClient();
        // Таймаут задаётся на запрос: ProxyDelayAsync ждёт до timeoutMs + 2 с.
        if (_ownsHttp) _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    /// <summary><c>GET /version</c>; сетевая ошибка — false.</summary>
    public async Task<bool> ReadyAsync(CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, "/version", null, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary><c>PUT /providers/proxies/{name}</c>: перечитать файл провайдера.</summary>
    public async Task RefreshProxyProviderAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Put, $"/providers/proxies/{Uri.EscapeDataString(name)}", null, ct).ConfigureAwait(false);
    }

    /// <summary><c>PUT /providers/rules/{name}</c>: перечитать файл правил.</summary>
    public async Task RefreshRuleProviderAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Put, $"/providers/rules/{Uri.EscapeDataString(name)}", null, ct).ConfigureAwait(false);
    }

    /// <summary><c>PUT /proxies/{group}</c> — выбор прокси в группе.</summary>
    public async Task SelectProxyAsync(string group, string proxyName, CancellationToken ct)
    {
        var body = new StringContent(
            $"{{\"name\":{System.Text.Json.JsonSerializer.Serialize(proxyName)}}}", Encoding.UTF8, "application/json");
        using var response = await SendAsync(HttpMethod.Put, $"/proxies/{Uri.EscapeDataString(group)}", body, ct).ConfigureAwait(false);
    }

    public async Task<string> GetRulesAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "/rules", null, ct).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Задержка через прокси или группу (<c>GET /proxies/{name}/delay</c>); 0 — запрос не прошёл.</summary>
    public async Task<int> ProxyDelayAsync(string group, string url, int timeoutMs, CancellationToken ct)
    {
        var path = $"/proxies/{Uri.EscapeDataString(group)}/delay" +
                   $"?timeout={timeoutMs}&url={Uri.EscapeDataString(url)}";

        using var response = await SendAsync(
            HttpMethod.Get, path, null, ct,
            TimeSpan.FromMilliseconds(Math.Max(0, timeoutMs)) + TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = System.Text.Json.JsonDocument.Parse(text);
        return doc.RootElement.TryGetProperty("delay", out var delay) ? delay.GetInt32() : 0;
    }

    /// <summary>Проверка узла провайдера через <c>/providers/proxies/{provider}/{proxy}/healthcheck</c>; узлы провайдера отсутствуют в <c>/proxies</c>.</summary>
    public async Task<int> ProviderProxyDelayAsync(
        string provider, string proxy, string url, int timeoutMs, CancellationToken ct)
    {
        var path = $"/providers/proxies/{Uri.EscapeDataString(provider)}/" +
                   $"{Uri.EscapeDataString(proxy)}/healthcheck" +
                   $"?timeout={timeoutMs}&url={Uri.EscapeDataString(url)}";

        using var response = await SendAsync(
            HttpMethod.Get, path, null, ct,
            TimeSpan.FromMilliseconds(Math.Max(0, timeoutMs)) + TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = System.Text.Json.JsonDocument.Parse(text);
        return doc.RootElement.TryGetProperty("delay", out var delay) ? delay.GetInt32() : 0;
    }

    /// <summary>Живость прокси по <c>GET /proxies/{name}</c>; null — признак не получен.</summary>
    public async Task<(bool Alive, int DelayMs)?> ProxyLivenessAsync(string name, CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(
                HttpMethod.Get, $"/proxies/{Uri.EscapeDataString(name)}", null, ct).ConfigureAwait(false);

            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = System.Text.Json.JsonDocument.Parse(text);

            var node = doc.RootElement;
            if (!node.TryGetProperty("alive", out var alive) ||
                alive.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                return null;

            return (alive.GetBoolean(), LastDelay(node));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                      or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Живость первого узла провайдера по <c>GET /providers/proxies/{name}</c>; null — признак не получен.</summary>
    public async Task<(bool Alive, int DelayMs)?> ProviderLivenessAsync(string name, CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(
                HttpMethod.Get, $"/providers/proxies/{Uri.EscapeDataString(name)}", null, ct).ConfigureAwait(false);

            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = System.Text.Json.JsonDocument.Parse(text);

            if (!doc.RootElement.TryGetProperty("proxies", out var proxies) ||
                proxies.ValueKind != System.Text.Json.JsonValueKind.Array ||
                proxies.GetArrayLength() == 0)
                return null;

            var node = proxies[0];
            if (!node.TryGetProperty("alive", out var alive) ||
                alive.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                return null;

            return (alive.GetBoolean(), LastDelay(node));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                      or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Живость узла провайдера по имени из <c>/providers/proxies/{provider}</c>.</summary>
    public async Task<(bool Alive, int DelayMs)?> ProviderProxyLivenessAsync(
        string provider, string proxyName, CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(
                HttpMethod.Get,
                $"/providers/proxies/{Uri.EscapeDataString(provider)}", null, ct).ConfigureAwait(false);

            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = System.Text.Json.JsonDocument.Parse(text);

            if (!doc.RootElement.TryGetProperty("proxies", out var proxies) ||
                proxies.ValueKind != System.Text.Json.JsonValueKind.Array)
                return null;

            foreach (var node in proxies.EnumerateArray())
            {
                if (!node.TryGetProperty("name", out var name) ||
                    !string.Equals(name.GetString(), proxyName, StringComparison.Ordinal))
                    continue;
                if (!node.TryGetProperty("alive", out var alive) ||
                    alive.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                    return null;

                return (alive.GetBoolean(), LastDelay(node));
            }

            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                      or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Задержка последней проверки узла; ноль — проверки не было.</summary>
    private static int LastDelay(System.Text.Json.JsonElement node)
    {
        if (!node.TryGetProperty("history", out var history) ||
            history.ValueKind != System.Text.Json.JsonValueKind.Array ||
            history.GetArrayLength() == 0)
            return 0;

        var last = history[history.GetArrayLength() - 1];
        return last.TryGetProperty("delay", out var delay) &&
               delay.ValueKind == System.Text.Json.JsonValueKind.Number
            ? delay.GetInt32()
            : 0;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, HttpContent? body, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? RequestTimeout);

        using var request = new HttpRequestMessage(method, _base + path) { Content = body };
        if (_secret is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);

        var response = await _http.SendAsync(
            request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;

        var text = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        response.Dispose();
        throw new HttpRequestException($"mihomo {method} {path} — {status}: {text}");
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

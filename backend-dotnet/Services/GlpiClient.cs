using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using WareHub.Api.Contracts;

namespace WareHub.Api.Services;

public sealed record GlpiRef(int? Id, string? Name);

public sealed class GlpiAsset
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Comment { get; set; }
    public string? Serial { get; set; }
    public string? Otherserial { get; set; }
    public GlpiRef? Manufacturer { get; set; }
    public GlpiRef? User { get; set; }
    public GlpiRef? Model { get; set; }
    public GlpiRef? Type { get; set; }
    public GlpiRef? Location { get; set; }
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public string? ExtraString(string key)
    {
        if (Extra is null) return null;
        foreach (var (k, v) in Extra)
        {
            if (!string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) continue;
            if (v.ValueKind == JsonValueKind.String) return v.GetString();
            if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
        }
        return null;
    }
}

public sealed partial class GlpiClient(HttpClient http, IOptions<GlpiOptions> optionsAccessor, ILogger<GlpiClient> logger, GlpiTokenCache tokenCache)
{
    private static readonly JsonSerializerOptions SnakeCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    private readonly GlpiOptions _options = optionsAccessor.Value;

    public bool IsConfigured => _options.IsConfigured;

    private void InvalidateToken() => tokenCache.ExpiresAt = DateTimeOffset.MinValue;

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        if (tokenCache.Token is not null && DateTimeOffset.UtcNow < tokenCache.ExpiresAt)
            return tokenCache.Token;
        await tokenCache.Lock.WaitAsync(ct);
        try
        {
            if (tokenCache.Token is not null && DateTimeOffset.UtcNow < tokenCache.ExpiresAt)
                return tokenCache.Token;
            return await RequestTokenAsync(ct);
        }
        finally
        {
            tokenCache.Lock.Release();
        }
    }

    private async Task<string> RequestTokenAsync(CancellationToken ct)
    {
        var maxAttempts = Math.Max(1, _options.MaxRetries + 1);
        for (var attempt = 1; ; attempt++)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{_options.BaseUrl}/token");
            var basicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuth);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["username"] = _options.Username!,
                ["password"] = _options.Password!,
                ["scope"] = _options.Scope,
            });

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct);
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await DelayBeforeRetryAsync(attempt, null, ct);
                continue;
            }

            using (response)
            {
                var retryable = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                if (retryable && attempt < maxAttempts)
                {
                    await DelayBeforeRetryAsync(attempt, response.Headers.RetryAfter, ct);
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogError("GLPI token request failed ({Status}): {Body}", response.StatusCode, body);
                    throw new InvalidOperationException($"Không lấy được token từ GLPI (HTTP {(int)response.StatusCode}). Kiểm tra lại client_id/client_secret/username/password.");
                }

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var accessToken = root.GetProperty("access_token").GetString()
                    ?? throw new InvalidOperationException("Phản hồi từ GLPI không có access_token");
                var expiresIn = root.TryGetProperty("expires_in", out var expiresEl) ? expiresEl.GetInt32() : 3600;

                tokenCache.Token = accessToken;
                tokenCache.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(expiresIn - 30, 30));
                return accessToken;
            }
        }
    }

    private static async Task DelayBeforeRetryAsync(int attempt, RetryConditionHeaderValue? retryAfter, CancellationToken ct)
    {
        TimeSpan delay;
        if (retryAfter?.Delta is { } delta) delay = delta;
        else if (retryAfter?.Date is { } date) delay = date - DateTimeOffset.UtcNow;
        else delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        if (delay > TimeSpan.FromSeconds(30)) delay = TimeSpan.FromSeconds(30);
        await Task.Delay(delay, ct);
    }

    public Task<List<GlpiAsset>> GetComputersAsync(CancellationToken ct = default) => GetAssetsAsync(_options.ComputerEndpoint, "máy tính", ct);

    public Task<List<GlpiAsset>> GetPhonesAsync(CancellationToken ct = default) => GetAssetsAsync(_options.PhoneEndpoint, "điện thoại", ct);

    public Task<List<GlpiAsset>> GetMonitorsAsync(CancellationToken ct = default) => GetAssetsAsync(_options.MonitorEndpoint, "màn hình", ct);

    public Task<List<GlpiAsset>> GetPrintersAsync(CancellationToken ct = default) => GetAssetsAsync(_options.PrinterEndpoint, "máy in", ct);

    public async Task<List<GlpiAsset>> GetTabletsAsync(CancellationToken ct = default) =>
        await GetAssetsAsync(await ResolveTabletEndpointAsync(ct), "máy tính bảng", ct);

    private async Task<string> ResolveTabletEndpointAsync(CancellationToken ct)
    {
        var endpoint = Blank(_options.TabletEndpoint);
        if (endpoint is null)
        {
            if (!IsConfigured)
                throw new InvalidOperationException("Chưa cấu hình kết nối GLPI (thiếu BaseUrl/ClientId/Username/Password trong appsettings).");
            var prefix = VersionPrefix();
            var custom = (await LoadSpecPathsAsync(prefix, ct))
                .Select(p => Regex.Match(p, @"/Assets/Custom/([^/{}]+)$", RegexOptions.IgnoreCase))
                .Where(m => m.Success)
                .ToList();
            var found = custom.FirstOrDefault(m => m.Groups[1].Value.Replace("_", "").Replace("-", "").Contains("tablet", StringComparison.OrdinalIgnoreCase));
            if (found is null)
                throw new InvalidOperationException(custom.Count > 0
                    ? $"Không tìm thấy loại tài sản máy tính bảng trong GLPI. Các loại tự định nghĩa có: {string.Join(", ", custom.Select(m => m.Groups[1].Value))}. Đặt Glpi:TabletEndpoint cho đúng."
                    : "Không dò được đường dẫn máy tính bảng (Tablet Device) từ tài liệu API của GLPI. Đặt Glpi:TabletEndpoint, dạng /v2.3/Assets/Custom/<tên hệ thống>.");
            var path = found.Value;
            endpoint = path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path : prefix + path;
        }
        return endpoint;
    }

    public async Task<List<GlpiAsset>> GetSimcardsAsync(CancellationToken ct = default)
    {
        var endpoint = Blank(_options.SimcardListEndpoint);
        if (endpoint is not null) return await GetAssetsAsync(endpoint, "SIM", ct);

        if (!IsConfigured)
            throw new InvalidOperationException("Chưa cấu hình kết nối GLPI (thiếu BaseUrl/ClientId/Username/Password trong appsettings).");
        var prefix = VersionPrefix();
        var discovered = (await LoadSpecPathsAsync(prefix, ct))
            .Where(p => !p.Contains('{') && p.Contains("simcard", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? p : prefix + p);
        var candidates = discovered.Concat([$"{prefix}/Assets/Simcard", $"{prefix}/Assets/DeviceSimcard"]).Distinct().ToList();

        List<string> errors = [];
        foreach (var candidate in candidates)
        {
            try { return await GetAssetsAsync(candidate, "SIM", ct); }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException or TaskCanceledException) { errors.Add($"{candidate}: {ex.Message}"); }
        }
        throw new InvalidOperationException($"Không tìm được danh sách SIM trong GLPI (đã thử: {string.Join(" | ", candidates)}). Đặt Glpi:SimcardListEndpoint cho đúng.");
    }

    private async Task<List<GlpiAsset>> GetAssetsAsync(string endpoint, string label, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Chưa cấu hình kết nối GLPI (thiếu BaseUrl/ClientId/Username/Password trong appsettings).");

        const int pageSize = 100;
        const int maxItems = 50_000;
        var concurrency = Math.Clamp(_options.ListConcurrency, 1, 20);
        var all = new List<GlpiAsset>();
        var seen = new HashSet<int>();

        for (var windowStart = 0; windowStart < maxItems; windowStart += pageSize * concurrency)
        {
            var starts = Enumerable.Range(0, concurrency)
                .Select(i => windowStart + i * pageSize)
                .Where(s => s < maxItems)
                .ToList();
            if (starts.Count == 0) break;

            var pages = await Task.WhenAll(starts.Select(s => FetchAssetPageAsync(endpoint, label, s, pageSize, ct)));

            var shortPageSeen = false;
            foreach (var page in pages)
            {
                foreach (var item in page)
                    if (seen.Add(item.Id)) all.Add(item);
                if (page.Count < pageSize) shortPageSeen = true;
            }

            if (shortPageSeen) break;
        }

        return all;
    }

    private async Task<List<GlpiAsset>> FetchAssetPageAsync(string endpoint, string label, int start, int pageSize, CancellationToken ct)
    {
        var maxAttempts = Math.Max(1, _options.MaxRetries + 1);
        var usedFreshToken = false;
        for (var attempt = 1; ; attempt++)
        {
            var token = await GetAccessTokenAsync(ct);
            var request = new HttpRequestMessage(HttpMethod.Get, $"{_options.BaseUrl}{endpoint}?start={start}&limit={pageSize}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct);
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await DelayBeforeRetryAsync(attempt, null, ct);
                continue;
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && !usedFreshToken)
                {
                    usedFreshToken = true;
                    InvalidateToken();
                    continue;
                }

                var retryable = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                if (retryable && attempt < maxAttempts)
                {
                    await DelayBeforeRetryAsync(attempt, response.Headers.RetryAfter, ct);
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogError("GLPI {Label} list request failed ({Status}): {Body}", label, response.StatusCode, body);
                    throw new InvalidOperationException($"Không lấy được danh sách {label} từ GLPI (HTTP {(int)response.StatusCode}). Kiểm tra lại đường dẫn {endpoint} trong cấu hình.");
                }

                return JsonSerializer.Deserialize<List<GlpiAsset>>(body, SnakeCaseJson) ?? [];
            }
        }
    }
}

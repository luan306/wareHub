using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WareHub.Api.Services;

// API cũ của GLPI (apirest.php): dùng cho tài sản tự định nghĩa (vd. máy tính bảng),
// vì API mới (v2.x) không có mục con Infocom cho /Assets/Custom/...
public sealed partial class GlpiClient
{
    private string LegacyApiUrl()
    {
        var configured = Blank(_options.LegacyApiUrl);
        if (configured is not null) return configured.TrimEnd('/');
        var baseUrl = (_options.BaseUrl ?? "").TrimEnd('/');
        var root = Regex.Replace(baseUrl, @"/api\.php$", "", RegexOptions.IgnoreCase);
        return $"{root}/apirest.php";
    }

    // "/v2.3/Assets/Custom/tablet" → "Glpi\CustomAsset\tabletAsset"
    private static string? CustomAssetItemtype(string endpoint)
    {
        var match = Regex.Match(endpoint, @"/Assets/Custom/([^/{}]+)$", RegexOptions.IgnoreCase);
        return match.Success ? $"Glpi\\CustomAsset\\{match.Groups[1].Value}Asset" : null;
    }

    private async Task WriteInfocomLegacyAsync(string itemtype, int itemId, string no, CancellationToken ct)
    {
        var api = LegacyApiUrl();
        var sessionToken = await LegacyInitSessionAsync(api, ct);
        try
        {
            var encodedType = Uri.EscapeDataString(itemtype);
            var (listStatus, listBody) = await LegacySendAsync(HttpMethod.Get, $"{api}/{encodedType}/{itemId}/Infocom", sessionToken, null, ct);
            int? infocomId = null;
            if (IsSuccess(listStatus)) infocomId = ReadFirstId(listBody);
            else if (listStatus != HttpStatusCode.NotFound) throw LegacyFailure(listStatus, listBody, "đọc thông tin tài chính");

            var field = _options.DeliveryFormField;
            var (status, body) = infocomId is int existingId
                ? await LegacySendAsync(HttpMethod.Put, $"{api}/Infocom/{existingId}", sessionToken,
                    JsonSerializer.Serialize(new { input = new Dictionary<string, object> { ["id"] = existingId, [field] = no } }), ct)
                : await LegacySendAsync(HttpMethod.Post, $"{api}/Infocom", sessionToken,
                    JsonSerializer.Serialize(new { input = new Dictionary<string, object> { ["itemtype"] = itemtype, ["items_id"] = itemId, [field] = no } }), ct);
            if (!IsSuccess(status)) throw LegacyFailure(status, body, "ghi Delivery form");
            // PUT trả về [{"<id>": true/false, "message": ...}] — false nghĩa là GLPI không lưu.
            if (body.Contains(":false", StringComparison.Ordinal)) throw LegacyFailure(status, body, "ghi Delivery form");
        }
        finally
        {
            try { await LegacySendAsync(HttpMethod.Get, $"{api}/killSession", sessionToken, null, CancellationToken.None); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        }
    }

    private async Task<string> LegacyInitSessionAsync(string api, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{api}/initSession");
        var userToken = Blank(_options.LegacyUserToken);
        request.Headers.TryAddWithoutValidation("Authorization", userToken is not null
            ? $"user_token {userToken}"
            : $"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.Username}:{_options.Password}"))}");
        AddAppToken(request);
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (IsSuccess(response.StatusCode))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("session_token", out var token) && token.GetString() is { Length: > 0 } value)
                    return value;
            }
            catch (JsonException) { }
        }
        logger.LogError("GLPI legacy initSession thất bại ({Status}): {Body}", response.StatusCode, body.Length > 500 ? body[..500] : body);
        var detail = body.Length > 200 ? body[..200] : body;
        throw new InvalidOperationException(
            $"Không mở được phiên API cũ của GLPI (apirest.php, HTTP {(int)response.StatusCode}). " +
            "Kiểm tra trên GLPI: Thiết lập → Chung → API đã bật \"Legacy REST API\" và \"đăng nhập bằng tài khoản\"; " +
            "nếu API client yêu cầu App-Token thì đặt Glpi:LegacyAppToken (hoặc Glpi:LegacyUserToken) trong appsettings." +
            (string.IsNullOrWhiteSpace(detail) ? "" : $" Phản hồi: {detail}"));
    }

    private async Task<(HttpStatusCode Status, string Body)> LegacySendAsync(HttpMethod method, string url, string sessionToken, string? json, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Session-Token", sessionToken);
        AddAppToken(request);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private void AddAppToken(HttpRequestMessage request)
    {
        if (Blank(_options.LegacyAppToken) is { } appToken) request.Headers.TryAddWithoutValidation("App-Token", appToken);
    }

    private static int? ReadFirstId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var first = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 ? root[0] : root;
            return first.ValueKind == JsonValueKind.Object && first.TryGetProperty("id", out var id) && id.TryGetInt32(out var value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private InvalidOperationException LegacyFailure(HttpStatusCode status, string body, string action)
    {
        logger.LogError("GLPI legacy {Action} thất bại ({Status}): {Body}", action, status, body.Length > 1000 ? body[..1000] : body);
        var detail = body.Length > 200 ? body[..200] : body;
        return new InvalidOperationException($"GLPI (API cũ) từ chối {action} (HTTP {(int)status}).{(string.IsNullOrWhiteSpace(detail) ? "" : $" Phản hồi: {detail}")}");
    }
}

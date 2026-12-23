using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace WareHub.Api.Services;

public sealed partial class GlpiClient
{
    private async Task<string> ResolveAssetEndpointAsync(string loai, CancellationToken ct) => loai switch
    {
        "laptop" or "desktop" => _options.ComputerEndpoint,
        "phone" or "pda" => _options.PhoneEndpoint,
        "monitor" => _options.MonitorEndpoint,
        "printer" => _options.PrinterEndpoint,
        "tablet" => await ResolveTabletEndpointAsync(ct),
        _ => throw new InvalidOperationException($"Loại thiết bị \"{loai}\" chưa hỗ trợ cập nhật lên GLPI."),
    };

    // Loại thiết bị nào ghi được Delivery form lên GLPI.
    public async Task<bool> CanWriteDeliveryFormAsync(string? loai, CancellationToken ct = default)
    {
        if (loai is not ("laptop" or "desktop" or "phone" or "pda" or "monitor" or "printer" or "tablet")) return false;
        if (loai != "tablet") return true;
        // Máy tính bảng là tài sản tự định nghĩa → ghi qua API cũ (apirest.php).
        try { await ResolveTabletEndpointAsync(ct); return true; }
        catch (InvalidOperationException) { return false; }
    }

    // Ghi số phiếu vào "Delivery form" (Thông tin tài chính) của đúng thiết bị có số seri `serial`.
    // Trước khi ghi, đọc lại thiết bị trên GLPI và đối chiếu số seri để không ghi nhầm sang máy khác.
    // Trả về số seri đọc được trên GLPI (đã khớp với `serial`), hoặc null nếu GLPI không có seri để đối chiếu.
    public async Task<string?> SetDeliveryFormAsync(string loai, int glpiId, string serial, string no, CancellationToken ct = default)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Chưa cấu hình kết nối GLPI (thiếu BaseUrl/ClientId/Username/Password trong appsettings).");

        var endpoint = await ResolveAssetEndpointAsync(loai, ct);
        var assetUrl = $"{_options.BaseUrl}{endpoint}/{glpiId}";

        var (assetStatus, assetBody) = await SendAsync(HttpMethod.Get, assetUrl, null, ct);
        if (assetStatus == HttpStatusCode.NotFound)
            throw new InvalidOperationException("Không thấy thiết bị này trên GLPI (có thể đã bị xóa hoặc đổi ID).");
        if (!IsSuccess(assetStatus))
            throw Failure(assetStatus, assetUrl, assetBody);
        var glpiSerial = ReadSerial(assetBody);
        if (glpiSerial is not null && !string.Equals(glpiSerial.Trim(), serial.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Số seri trên GLPI ({glpiSerial}) khác số seri thiết bị ({serial}). Hãy đồng bộ lại thiết bị từ GLPI rồi thử lại, hệ thống không ghi nhầm sang máy khác.");

        // Tài sản tự định nghĩa: API mới không có mục con Infocom → ghi qua API cũ.
        if (CustomAssetItemtype(endpoint) is { } customItemtype)
        {
            await WriteInfocomLegacyAsync(customItemtype, glpiId, no, ct);
            return glpiSerial?.Trim();
        }

        // Infocom là mục con của thiết bị: {endpoint}/{id}/Infocom
        var infocomUrl = $"{assetUrl}/Infocom";
        var payload = JsonSerializer.Serialize(new Dictionary<string, string> { [_options.DeliveryFormField] = no });
        HttpStatusCode status = default;
        string body = "";
        foreach (var method in new[] { HttpMethod.Patch, HttpMethod.Put, HttpMethod.Post })
        {
            (status, body) = await SendAsync(method, infocomUrl, payload, ct);
            if (IsSuccess(status)) return glpiSerial?.Trim();
            // 404/405/501: phương thức này không dùng được cho mục con (hoặc chưa có bản ghi tài chính) → thử cách kế tiếp
            if (status is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)) break;
        }
        throw Failure(status, infocomUrl, body);
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and < 300;

    private static string? ReadSerial(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("serial", out var value) && value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private InvalidOperationException Failure(HttpStatusCode status, string url, string body)
    {
        logger.LogError("GLPI {Method} thất bại ({Status}) tại {Url}: {Body}", "ghi", status, url, body.Length > 1000 ? body[..1000] : body);
        var hint = status switch
        {
            HttpStatusCode.Forbidden => "Tài khoản API GLPI không có quyền sửa thiết bị.",
            HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => "GLPI không cho ghi mục Thông tin tài chính của thiết bị này bằng API.",
            _ => $"Kiểm tra Glpi:DeliveryFormField (\"{_options.DeliveryFormField}\") có khớp tên trường của GLPI.",
        };
        var detail = body.Length > 200 ? body[..200] : body;
        return new InvalidOperationException($"GLPI từ chối cập nhật (HTTP {(int)status}). {hint}{(string.IsNullOrWhiteSpace(detail) ? "" : $" Phản hồi: {detail}")}");
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpMethod method, string url, string? json, CancellationToken ct)
    {
        for (var usedFreshToken = false; ; usedFreshToken = true)
        {
            var token = await GetAccessTokenAsync(ct);
            using var request = new HttpRequestMessage(method, url);
            if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && !usedFreshToken)
            {
                InvalidateToken();
                continue;
            }
            return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }
    }
}

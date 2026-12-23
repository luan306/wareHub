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

    public async Task SetDeliveryFormAsync(string loai, int glpiId, string no, CancellationToken ct = default)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Chưa cấu hình kết nối GLPI (thiếu BaseUrl/ClientId/Username/Password trong appsettings).");

        var endpoint = await ResolveAssetEndpointAsync(loai, ct);
        var payload = JsonSerializer.Serialize(new Dictionary<string, object> { [_options.DeliveryFormProperty] = new Dictionary<string, string> { [_options.DeliveryFormField] = no } });
        var usedFreshToken = false;
        for (var attempt = 1; ; attempt++)
        {
            var token = await GetAccessTokenAsync(ct);
            using var request = new HttpRequestMessage(HttpMethod.Patch, $"{_options.BaseUrl}{endpoint}/{glpiId}")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && !usedFreshToken)
            {
                usedFreshToken = true;
                InvalidateToken();
                continue;
            }
            if (response.IsSuccessStatusCode) return;

            var body = await response.Content.ReadAsStringAsync(ct);
            logger.LogError("GLPI cập nhật {Endpoint}/{Id} thất bại ({Status}): {Body}", endpoint, glpiId, response.StatusCode, body);
            var hint = response.StatusCode switch
            {
                HttpStatusCode.Forbidden => "Tài khoản API GLPI không có quyền sửa thiết bị.",
                HttpStatusCode.NotFound => "Không thấy thiết bị này trên GLPI (có thể đã bị xóa).",
                _ => $"Kiểm tra Glpi:DeliveryFormProperty (\"{_options.DeliveryFormProperty}\") và Glpi:DeliveryFormField (\"{_options.DeliveryFormField}\") có khớp API của GLPI (mục Delivery form ở tab Thông tin tài chính).",
            };
            throw new InvalidOperationException($"GLPI từ chối cập nhật (HTTP {(int)response.StatusCode}). {hint}");
        }
    }
}

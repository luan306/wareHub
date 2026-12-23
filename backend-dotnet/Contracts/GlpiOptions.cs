namespace WareHub.Api.Contracts;

public sealed class GlpiOptions
{
    public const string SectionName = "Glpi";

    public string? BaseUrl { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }

    public string? Username { get; set; }
    public string? Password { get; set; }

    public string Scope { get; set; } = "api";

    public string ComputerEndpoint { get; set; } = "/v2.3/Assets/Computer";

    public string PhoneEndpoint { get; set; } = "/v2.3/Assets/Phone";

    public string MonitorEndpoint { get; set; } = "/v2.3/Assets/Monitor";

    public string PrinterEndpoint { get; set; } = "/v2.3/Assets/Printer";

    public string? TabletEndpoint { get; set; }

    public string ProcessorEndpoint { get; set; } = "/v2.3/Assets/Computer/{id}/Component/Processor";
    public string MemoryEndpoint { get; set; } = "/v2.3/Assets/Computer/{id}/Component/Memory";
    public string HardDriveEndpoint { get; set; } = "/v2.3/Assets/Computer/{id}/Component/HardDrive";
    public string? NetworkPortEndpoint { get; set; }
    public string? OperatingSystemEndpoint { get; set; }
    public string? SoftwareEndpoint { get; set; }

    public string? SimcardListEndpoint { get; set; }

    public string DeliveryFormField { get; set; } = "delivery_number";

    // API cũ (apirest.php), dùng để ghi Delivery form cho tài sản tự định nghĩa (máy tính bảng...).
    // Bỏ trống LegacyApiUrl thì tự suy từ BaseUrl (".../api.php" → ".../apirest.php").
    // Không có LegacyUserToken thì đăng nhập bằng Username/Password ở trên.
    public string? LegacyApiUrl { get; set; }
    public string? LegacyAppToken { get; set; }
    public string? LegacyUserToken { get; set; }

    public bool SyncDetails { get; set; } = true;

    public int DetailConcurrency { get; set; } = 6;

    public int ListConcurrency { get; set; } = 5;

    public int MaxRetries { get; set; } = 3;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);
}

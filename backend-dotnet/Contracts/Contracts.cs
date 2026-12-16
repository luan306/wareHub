using System.Text.Json;
using System.Text.Json.Serialization;

namespace WareHub.Api.Contracts;

public sealed record LoginRequest(string? Username, string? Password);
public sealed record DeviceRequest(string? Ma, string? Ten, string? Loai, string? Model, string? Cpu, string? Ram, string? Storage, string? UserName = null, DateOnly? RegisteredAt = null, string? PhongBan = null, string? GhiChu = null, string? Producer = null, string? IpAddress = null, string? OsName = null, string? OfficeName = null, string? PhoneNumber = null, string? SimSerial = null);
public sealed record MaintenanceRequest(bool Enabled, string? Message, DateTimeOffset? Until);
public sealed record UserCreateRequest(string? Username, string? Password, string? FullName, string Role = "staff");
public sealed record UserUpdateRequest(string? FullName, string? Role, bool? IsActive, string? Password);
public sealed record LdapAddRequest(string? Username, string? FullName, string Role = "staff");
public sealed record HandoverRequest(int? DeviceId, DateOnly? RegisterDate, string? FullName, JsonElement? Data = null, string? No = null);
public sealed record HandoverUpdateRequest(string? FullName, JsonElement? Data = null, string? No = null);
public sealed record DeviceLoanRequest(string? BorrowerName, string? Department, string? EmployeeId, string? CostCenter, DateTime? BorrowedAt, DateTime? DueAt, string? Signature, JsonElement? Data = null, string? No = null);
public sealed record DeviceLoanUpdateRequest(string? BorrowerName, string? Department, string? EmployeeId, string? CostCenter, DateTime? DueAt, JsonElement? Data = null);
public sealed record DeviceLoanReturnRequest(DateTime? ReturnedAt, string? Signature);
public sealed record PrintRequest([property: JsonPropertyName("deviceIds")] int[]? DeviceIds);
public sealed record ApiKeyCreateRequest(string? Name, string[]? Scopes);


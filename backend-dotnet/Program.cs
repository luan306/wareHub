using System.DirectoryServices.Protocols;
using System.IdentityModel.Tokens.Jwt;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using QRCoder;
using WareHub.Api.Contracts;
using WareHub.Api.Data;
using WareHub.Api.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(builder.Environment.ContentRootPath, "logs")));
var configuration = builder.Configuration;
var connectionString = configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Thiếu ConnectionStrings:Default");
var jwtSecret = configuration["Jwt:Secret"];
if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
    throw new InvalidOperationException("Jwt:Secret phải có tối thiểu 32 ký tự");
if (builder.Environment.IsProduction()
    && (new[] { "change", "dev_only", "example", "placeholder" }.Any(w => jwtSecret.Contains(w, StringComparison.OrdinalIgnoreCase)) || jwtSecret.Distinct().Count() < 12))
    throw new InvalidOperationException("Jwt:Secret đang là giá trị mẫu/yếu. Đặt chuỗi ngẫu nhiên dài (tối thiểu 32 ký tự) bằng biến môi trường Jwt__Secret.");

const string JwtIssuer = "warehub";
const string JwtAudience = "warehub-web";

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 1_048_576;
    options.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
});
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
    // Chỉ tin X-Forwarded-* khi request đến từ proxy trong mạng nội bộ (Docker/IIS/nginx cùng LAN).
    // Nếu tin mọi nguồn, ai gọi thẳng cổng 4000 có thể đổi IP giả để vượt khoá đăng nhập theo IP.
    var trusted = configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>()
        ?? ["127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"];
    foreach (var cidr in trusted)
    {
        var parts = cidr.Split('/');
        if (parts.Length == 2 && System.Net.IPAddress.TryParse(parts[0], out var address) && int.TryParse(parts[1], out var prefix))
            options.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(address, prefix));
    }
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
});
builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
var mysqlVersion = new Lazy<ServerVersion>(() => ServerVersion.AutoDetect(connectionString), LazyThreadSafetyMode.PublicationOnly);
builder.Services.AddDbContext<WareHubDbContext>(options =>
    options.UseMySql(connectionString, mysqlVersion.Value, mysql =>
        mysql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null)
             .CommandTimeout(30)));
builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.Configure<GlpiOptions>(configuration.GetSection(GlpiOptions.SectionName));
builder.Services.AddSingleton<GlpiTokenCache>();
builder.Services.AddHttpClient<GlpiClient>();
builder.Services.Configure<LdapOptions>(configuration.GetSection(LdapOptions.SectionName));
builder.Services.AddSingleton<LdapService>();
builder.Services.AddSingleton<MaintenanceState>();
builder.Services.AddSingleton<UserCache>();
builder.Services.AddSingleton<LoginGuard>();
builder.Services.AddSingleton<GlpiSyncJob>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
        ValidateIssuer = true,
        ValidIssuer = JwtIssuer,
        ValidateAudience = true,
        ValidAudience = JwtAudience,
        ValidateLifetime = true,
        RequireExpirationTime = true,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ClockSkew = TimeSpan.FromSeconds(30)
    };
});
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("admin", policy => policy.RequireRole("admin"));
    options.AddPolicy("superadmin", policy => policy.RequireRole("superadmin"));
});
var origins = configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new() { Title = "WareHub API", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new()
    {
        Name = "Authorization",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Description = "Dán token lấy từ POST /api/auth/login (chỉ phần chuỗi token, không cần gõ chữ \"Bearer\").",
    });
    options.AddSecurityRequirement(new()
    {
        { new Microsoft.OpenApi.Models.OpenApiSecurityScheme { Reference = new() { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "Bearer" } }, [] },
    });
});

var app = builder.Build();

var swaggerUser = configuration["Swagger:Username"];
var swaggerPass = configuration["Swagger:Password"];
if (!string.IsNullOrWhiteSpace(swaggerUser) && !string.IsNullOrWhiteSpace(swaggerPass))
{
    app.Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments("/swagger")) { await next(); return; }
        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..]));
                var sep = decoded.IndexOf(':');
                if (sep >= 0)
                {
                    var user = decoded[..sep];
                    var pass = decoded[(sep + 1)..];
                    if (user == swaggerUser && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pass), Encoding.UTF8.GetBytes(swaggerPass)))
                    {
                        await next();
                        return;
                    }
                }
            }
            catch (FormatException) { }
        }
        context.Response.Headers.WWWAuthenticate = "Basic realm=\"WareHub Swagger\"";
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
    });
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
    headers["Cross-Origin-Opener-Policy"] = "same-origin";
    headers["Cross-Origin-Resource-Policy"] = "same-origin";
    if (context.Request.IsHttps) headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        headers["Cache-Control"] = "no-store";
        headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
    }
    await next();
});
app.UseResponseCompression();
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception exception) when (exception is BadHttpRequestException or JsonException)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = exception is BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = context.Response.StatusCode == StatusCodes.Status413PayloadTooLarge ? "Dữ liệu gửi lên quá lớn" : "Yêu cầu không hợp lệ" });
        }
    }
    catch (Exception exception)
    {
        app.Logger.LogError(exception, "Unhandled API error for {Method} {Path}", context.Request.Method, context.Request.Path);
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new { error = app.Environment.IsDevelopment() ? exception.Message : "Lỗi máy chủ, vui lòng thử lại sau" });
        }
    }
});
app.UseCors();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") && context.Request.Headers.TryGetValue("X-Api-Key", out var presented) && !string.IsNullOrWhiteSpace(presented))
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(presented.ToString().Trim())));
        var db = context.RequestServices.GetRequiredService<WareHubDbContext>();
        var key = await db.ApiKeys.SingleOrDefaultAsync(x => x.KeyHash == hash);
        if (key is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "API key không hợp lệ" });
            return;
        }
        var scopes = key.Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var allowed = scopes.Any(s => ApiKeyScope.Definitions.TryGetValue(s, out var def)
            && context.Request.Path.StartsWithSegments(def.PathPrefix)
            && def.Methods.Contains(context.Request.Method, StringComparer.OrdinalIgnoreCase));
        if (!allowed)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "API key này không có quyền gọi API này" });
            return;
        }
        var identity = new ClaimsIdentity("ApiKey");
        identity.AddClaim(new Claim("api_key_id", key.Id.ToString()));
        identity.AddClaim(new Claim("api_key_name", key.Name));
        context.User = new ClaimsPrincipal(identity);
        if (key.LastUsedAt is null || key.LastUsedAt < DateTime.UtcNow.AddMinutes(-1))
        {
            key.LastUsedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
    }
    await next();
});
var maintenance = app.Services.GetRequiredService<MaintenanceState>();
var userCache = app.Services.GetRequiredService<UserCache>();
var dummyUser = new User { PasswordHash = new PasswordHasher<User>().HashPassword(new User(), "dummy-password-used-only-for-timing") };
app.Use(async (context, next) =>
{
    var info = maintenance.Current;
    if (info.Enabled && context.Request.Path.StartsWithSegments("/api") && !IsMaintenanceExempt(context.Request) && !IsMaintenanceExemptRole(context.User.FindFirstValue(ClaimTypes.Role)))
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "60";
        await context.Response.WriteAsJsonAsync(new { error = info.Message, maintenance = true, until = info.Until });
        return;
    }
    await next();
});
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true && context.User.Identity.AuthenticationType != "ApiKey")
    {
        var id = context.User.FindFirstValue(JwtRegisteredClaimNames.Sub) ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = int.TryParse(id, out var userId) ? await userCache.GetAsync(userId, context.RequestAborted) : null;
        if (user is null || !user.IsActive)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Tài khoản không tồn tại hoặc đã bị khóa" });
            return;
        }
        if (!string.Equals(context.User.FindFirstValue("stamp"), SessionStamp(user), StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Phiên đăng nhập không còn hiệu lực, vui lòng đăng nhập lại" });
            return;
        }
        context.Items["CurrentUser"] = user;
    }
    await next();
});
app.UseAuthorization();

await InitializeDatabaseAsync(app.Services, configuration);

var buildId = File.GetLastWriteTimeUtc(Assembly.GetEntryAssembly()!.Location).ToString("yyyyMMddHHmmss");
app.MapGet("/api/health", () => Results.Ok(new { ok = true, version = buildId, maintenance = maintenance.Current.Enabled }));
app.MapGet("/api/ready", async (WareHubDbContext db, CancellationToken cancellationToken) =>
    await db.Database.CanConnectAsync(cancellationToken)
        ? Results.Ok(new { ready = true, version = buildId })
        : Results.Json(new { ready = false, version = buildId }, statusCode: StatusCodes.Status503ServiceUnavailable));
app.MapGet("/api/maintenance", () => Results.Ok(maintenance.Current));
app.MapPut("/api/maintenance", (MaintenanceRequest request) =>
{
    if (request.Message is { Length: > 300 }) return Results.BadRequest(new { error = "Nội dung thông báo bảo trì không được vượt quá 300 ký tự" });
    maintenance.Set(request.Enabled, request.Message, request.Until);
    return Results.Ok(maintenance.Current);
}).RequireAuthorization("admin");

var auth = app.MapGroup("/api/auth");
auth.MapPost("/login", async (LoginRequest request, HttpContext context, WareHubDbContext db, IPasswordHasher<User> hasher, IConfiguration config, LoginGuard guard, LdapService ldap) =>
{
    var username = request.Username?.Trim();
    if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(request.Password))
        return Results.BadRequest(new { error = "Vui lòng nhập tên đăng nhập và mật khẩu" });
    var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    if (username.Length > 100 || request.Password.Length > PasswordPolicy.MaxLength)
    {
        guard.RecordFailure(ip, username[..Math.Min(username.Length, 100)]);
        return Results.Json(new { error = "Sai tên đăng nhập hoặc mật khẩu" }, statusCode: StatusCodes.Status401Unauthorized);
    }
    if (guard.RemainingLock(ip, username) is { } wait)
    {
        var minutes = Math.Max((int)Math.Ceiling(wait.TotalMinutes), 1);
        app.Logger.LogWarning("SECURITY login blocked (locked) ip={Ip} user={User}", ip, LogSafe(username));
        context.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString();
        return Results.Json(new { error = $"Đăng nhập sai quá nhiều lần. Vui lòng thử lại sau {minutes} phút." }, statusCode: StatusCodes.Status429TooManyRequests);
    }
    var user = await db.Users.SingleOrDefaultAsync(x => x.Username == username);
    var passwordOk = user?.AuthSource == "ldap"
        ? await ldap.VerifyPasswordAsync(user.Username, request.Password, context.RequestAborted)
        : VerifyPassword(user ?? dummyUser, request.Password, hasher) && user is not null;
    if (user is null || !user.IsActive || !passwordOk)
    {
        guard.RecordFailure(ip, username);
        app.Logger.LogWarning("SECURITY login failed ip={Ip} user={User}", ip, LogSafe(username));
        return Results.Json(new { error = "Sai tên đăng nhập hoặc mật khẩu" }, statusCode: StatusCodes.Status401Unauthorized);
    }
    guard.RecordSuccess(ip, username);
    if (maintenance.Current is { Enabled: true } info && !IsMaintenanceExemptRole(user.Role))
        return Results.Json(new { error = info.Message, maintenance = true, until = info.Until }, statusCode: StatusCodes.Status503ServiceUnavailable);
    return Results.Ok(new { token = CreateToken(user, config), user = UserDto(user) });
});
auth.MapGet("/me", (HttpContext context) => Results.Ok(new { user = UserDto((User)context.Items["CurrentUser"]!) })).RequireAuthorization();

var devices = app.MapGroup("/api/devices").RequireAuthorization();
devices.MapGet("/", async (string? search, string? loai, string? lifecycle_status, bool? printed, string? printed_from, string? printed_to, string? sortBy, string? sortDir, int? page, int? pageSize, WareHubDbContext db) =>
{
    search = ClampText(search, 100);
    var query = db.Devices.AsNoTracking().AsQueryable();
    if (!string.IsNullOrWhiteSpace(search)) query = query.Where(x => x.Ma.Contains(search) || x.Ten.Contains(search) || (x.PhongBan ?? "").Contains(search) || (x.UserName ?? "").Contains(search) || (x.IpAddress ?? "").Contains(search));
    if (!string.IsNullOrWhiteSpace(loai)) query = query.Where(x => x.Loai == loai);
    if (!string.IsNullOrWhiteSpace(lifecycle_status)) query = query.Where(x => x.LifecycleStatus == lifecycle_status);
    var hasPrintedDateFilter = !string.IsNullOrWhiteSpace(printed_from) || !string.IsNullOrWhiteSpace(printed_to);
    if (printed == true || (printed != false && hasPrintedDateFilter))
    {
        var printedQuery = db.PrintHistory.AsQueryable();
        if (DateTime.TryParse(printed_from, out var printedFromDate)) printedQuery = printedQuery.Where(p => p.PrintedAt >= printedFromDate.Date);
        if (DateTime.TryParse(printed_to, out var printedToDate)) printedQuery = printedQuery.Where(p => p.PrintedAt < printedToDate.Date.AddDays(1));
        query = query.Where(x => printedQuery.Any(p => p.DeviceId == x.Id));
    }
    else if (printed == false) query = query.Where(x => !db.PrintHistory.Any(p => p.DeviceId == x.Id));
    var descending = sortBy is null ? sortDir != "asc" : sortDir == "desc";
    Expression<Func<Device, object>> keySelector = sortBy switch
    {
        "ma" => x => x.Ma,
        "model" => x => x.Model ?? "",
        "producer" => x => x.Producer ?? "",
        "loai" => x => x.Loai,
        "ten" => x => x.Ten,
        "user_name" => x => x.UserName ?? "",
        "phong_ban" => x => x.PhongBan ?? "",
        "ip_address" => x => x.IpAddress ?? "",
        "ghi_chu" => x => x.GhiChu ?? "",
        "registered_at" => x => x.RegisteredAt ?? DateOnly.MinValue,
        "updated_at" => x => x.UpdatedAt,
        "cpu" => x => x.Cpu ?? "",
        "ram" => x => x.Ram ?? "",
        "storage" => x => x.Storage ?? "",
        "os_name" => x => x.OsName ?? "",
        "office_name" => x => x.OfficeName ?? "",
        "phone_number" => x => x.PhoneNumber ?? "",
        "sim_serial" => x => x.SimSerial ?? "",
        _ => x => x.CreatedAt,
    };
    query = descending ? query.OrderByDescending(keySelector) : query.OrderBy(keySelector);
    if (sortBy is not null) query = ((IOrderedQueryable<Device>)query).ThenByDescending(x => x.CreatedAt);
    var (currentPage, limit) = ParsePaging(page, pageSize, defaultSize: 24);
    var total = await query.CountAsync();
    var rows = await query.Skip((currentPage - 1) * limit).Take(limit).ToListAsync();
    return Results.Ok(new { devices = rows, total, page = currentPage, pageSize = limit, totalPages = TotalPages(total, limit) });
});
devices.MapGet("/{id:int}", async (int id, WareHubDbContext db) =>
{
    var device = await db.Devices.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id);
    return device is null ? Results.NotFound(new { error = "Không tìm thấy thiết bị" }) : Results.Ok(new { device });
});
devices.MapPost("/", async (DeviceRequest request, WareHubDbContext db) =>
{
    var validation = ValidateDevice(request); if (validation is not null) return Results.BadRequest(new { error = validation });
    var device = ToDevice(request); db.Devices.Add(device);
    try { await db.SaveChangesAsync(); return Results.Created($"/api/devices/{device.Id}", new { id = device.Id }); }
    catch (DbUpdateException) { return Results.Conflict(new { error = $"Mã thiết bị \"{request.Ma}\" đã tồn tại" }); }
}).RequireAuthorization("admin");
devices.MapPut("/{id:int}", async (int id, DeviceRequest request, HttpContext context, WareHubDbContext db) =>
{
    var validation = ValidateDevice(request); if (validation is not null) return Results.BadRequest(new { error = validation });
    var existing = await db.Devices.SingleOrDefaultAsync(x => x.Id == id);
    if (existing is null) return Results.NotFound(new { error = "Không tìm thấy thiết bị" });
    if (existing.Ma != request.Ma!.Trim() && await db.Devices.AnyAsync(x => x.Id != id && x.Ma == request.Ma!.Trim())) return Results.Conflict(new { error = $"Mã thiết bị \"{request.Ma}\" đã tồn tại" });
    var before = SnapshotDevice(existing);
    CopyDevice(existing, request);
    var after = SnapshotDevice(existing);
    var currentUser = (User)context.Items["CurrentUser"]!;
    RecordDeviceChanges(db, id, currentUser.Id, currentUser.FullName, DiffDevice(before, after));
    try { await db.SaveChangesAsync(); }
    catch (DbUpdateException) { return Results.Conflict(new { error = $"Mã thiết bị \"{request.Ma}\" đã tồn tại" }); }
    return Results.Ok(new { ok = true });
}).RequireAuthorization("admin");
devices.MapGet("/history", async (string? search, string? from, string? to, int? page, int? pageSize, WareHubDbContext db) =>
{
    var (currentPage, limit) = ParsePaging(page, pageSize, defaultSize: 30);
    search = ClampText(search, 100);
    var query = db.DeviceHistory.AsNoTracking().AsQueryable();
    if (!string.IsNullOrWhiteSpace(search)) query = query.Where(x => x.Device.Ma.Contains(search) || x.Device.Ten.Contains(search) || x.ChangedByName.Contains(search));
    if (DateTime.TryParse(from, out var fromDate)) query = query.Where(x => x.ChangedAt >= fromDate.Date);
    if (DateTime.TryParse(to, out var toDate)) query = query.Where(x => x.ChangedAt < toDate.Date.AddDays(1));
    var total = await query.CountAsync();
    var rows = await query.OrderByDescending(x => x.ChangedAt).Skip((currentPage - 1) * limit).Take(limit)
        .Select(x => new { x.Id, changed_at = x.ChangedAt, x.Device.Ma, x.Device.Ten, field_name = x.FieldName, old_value = x.OldValue, new_value = x.NewValue, changed_by = x.ChangedByName })
        .ToListAsync();
    return Results.Ok(new { history = rows, total, page = currentPage, pageSize = limit });
}).RequireAuthorization("admin");
devices.MapGet("/glpi-probe", (int id, HttpContext context, GlpiClient glpi) => GlpiProbeAsync(glpi, () => glpi.ProbeComputerAsync(id, context.RequestAborted))).RequireAuthorization("admin");
devices.MapGet("/glpi-probe-simcards", (GlpiClient glpi, CancellationToken ct) => GlpiProbeAsync(glpi, () => glpi.ProbeSimcardsAsync(ct))).RequireAuthorization("admin");
devices.MapGet("/glpi-probe-legacy", (string loai, int id, GlpiClient glpi, CancellationToken ct) => GlpiProbeAsync(glpi, () => glpi.ProbeLegacyAsync(loai, id, ct))).RequireAuthorization("admin");
devices.MapGet("/glpi-probe-paths", (string? q, GlpiClient glpi, CancellationToken ct) => GlpiProbeAsync(glpi, () => glpi.ProbeSpecPathsAsync(q, ct))).RequireAuthorization("admin");
devices.MapGet("/glpi-probe-types", (GlpiClient glpi, CancellationToken ct) => GlpiProbeAsync(glpi, async () =>
{
    var computers = await glpi.GetComputersAsync(ct);
    return new
    {
        total = computers.Count,
        with_type = computers.Count(c => c.Type is not null),
        distinct_type_names = computers.Select(c => c.Type?.Name).Distinct().ToList(),
        sample = computers.Take(15).Select(c => new { c.Id, c.Serial, c.Name, type_name = c.Type?.Name, type_id = c.Type?.Id, extra_keys = c.Extra?.Keys.ToList() }),
    };
})).RequireAuthorization("admin");
devices.MapPost("/glpi-sync", (HttpContext context, GlpiClient glpi, GlpiSyncJob job, IServiceScopeFactory scopes, IHostApplicationLifetime lifetime) =>
{
    if (!glpi.IsConfigured) return GlpiNotConfigured();
    var userId = ((User)context.Items["CurrentUser"]!).Id;
    var started = job.TryStart(j => RunGlpiSyncAsync(scopes, userId, j, app.Logger, lifetime.ApplicationStopping), app.Logger);
    return started
        ? Results.Accepted("/api/devices/glpi-sync/status", job.Snapshot())
        : Results.Conflict(new { error = "Đang có một lần đồng bộ GLPI chạy, vui lòng chờ nó xong." });
}).RequireAuthorization("admin");
devices.MapGet("/glpi-sync/status", (GlpiSyncJob job) => Results.Ok(job.Snapshot())).RequireAuthorization("admin");
devices.MapGet("/glpi-sync/history", async (WareHubDbContext db, int? limit) =>
{
    var take = Math.Clamp(limit ?? 20, 1, 100);
    var rows = await db.Database.SqlQueryRaw<GlpiSyncRunRow>(
        "SELECT Id, started_at AS StartedAt, finished_at AS FinishedAt, ok AS Ok, triggered_by_name AS TriggeredByName, result_json AS ResultJson, error AS Error FROM glpi_sync_runs ORDER BY started_at DESC LIMIT {0}", take).ToListAsync();
    return Results.Ok(new
    {
        runs = rows.Select(r => new
        {
            r.Id,
            started_at = r.StartedAt,
            finished_at = r.FinishedAt,
            ok = r.Ok,
            triggered_by_name = r.TriggeredByName,
            result = ParseResultJson(r.ResultJson),
            error = r.Error,
        }),
    });
}).RequireAuthorization("admin");
devices.MapPost("/{id:int}/clone", async (int id, DeviceRequest request, WareHubDbContext db) =>
{
    var validation = ValidateDevice(request); if (validation is not null) return Results.BadRequest(new { error = validation });
    if (!await db.Devices.AnyAsync(x => x.Id == id)) return Results.NotFound(new { error = "Không tìm thấy thiết bị gốc" });
    var clone = ToDevice(request);
    db.Devices.Add(clone);
    try { await db.SaveChangesAsync(); return Results.Created($"/api/devices/{clone.Id}", new { id = clone.Id }); }
    catch (DbUpdateException) { return Results.Conflict(new { error = $"Mã thiết bị \"{request.Ma}\" đã tồn tại" }); }
}).RequireAuthorization("admin");
devices.MapDelete("/{id:int}", async (int id, WareHubDbContext db) =>
{
    var device = await db.Devices.FindAsync(id); if (device is null) return Results.NotFound(new { error = "Không tìm thấy thiết bị" });
    db.Devices.Remove(device); await db.SaveChangesAsync(); return Results.Ok(new { ok = true });
}).RequireAuthorization("admin");

var users = app.MapGroup("/api/users").RequireAuthorization("admin");
users.MapGet("/", async (WareHubDbContext db) => Results.Ok(new
{
    users = await db.Users.AsNoTracking().OrderByDescending(x => x.CreatedAt)
        .Select(x => new { x.Id, x.Username, x.FullName, x.Role, auth_source = x.AuthSource, is_active = x.IsActive, created_at = x.CreatedAt }).ToListAsync(),
}));
users.MapGet("/ldap-search", async (string? q, LdapService ldap, WareHubDbContext db, CancellationToken ct) =>
{
    var (searchResult, error) = await SearchLdapAsync(q, ldap, ct);
    if (error is not null) return error;
    var matches = searchResult!;
    var candidateUsernames = matches.Select(m => m.Username).ToList();
    var existing = candidateUsernames.Count == 0 ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        : (await db.Users.Where(x => candidateUsernames.Contains(x.Username)).Select(x => x.Username).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    return Results.Ok(new
    {
        results = matches.Where(m => !existing.Contains(m.Username)).Select(m => new { username = m.Username, full_name = m.FullName, email = m.Email }),
        truncated = matches.Count >= LdapService.MaxResults,
    });
});
users.MapPost("/ldap-add", async (LdapAddRequest request, HttpContext context, WareHubDbContext db, IPasswordHasher<User> hasher) =>
{
    var username = request.Username?.Trim(); var fullName = request.FullName?.Trim();
    if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(fullName)) return Results.BadRequest(new { error = "Thiếu tên đăng nhập hoặc họ tên" });
    if (username.Length > 50) return Results.BadRequest(new { error = "Tên đăng nhập không được vượt quá 50 ký tự" });
    if (fullName.Length > 100) return Results.BadRequest(new { error = "Họ tên không được vượt quá 100 ký tự" });
    if (!IsValidRole(request.Role)) return Results.BadRequest(new { error = "Vai trò không hợp lệ" });
    if (RequiresSuperadmin(request.Role) && ((User)context.Items["CurrentUser"]!).Role != "superadmin") return Results.Forbid();
    if (await db.Users.AnyAsync(x => x.Username == username)) return Results.Conflict(new { error = $"Tên đăng nhập \"{username}\" đã tồn tại" });
    var user = new User { Username = username, FullName = fullName, Role = request.Role, AuthSource = "ldap" };
    user.PasswordHash = hasher.HashPassword(user, Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"));
    db.Users.Add(user);
    await db.SaveChangesAsync();
    AuditUserAction(app.Logger, context, "tạo từ LDAP", user.Username, $"vai trò {user.Role}");
    return Results.Created($"/api/users/{user.Id}", new { id = user.Id });
});
users.MapPost("/", async (UserCreateRequest request, HttpContext context, WareHubDbContext db, IPasswordHasher<User> hasher) =>
{
    var username = request.Username?.Trim(); var fullName = request.FullName?.Trim();
    if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(request.Password)) return Results.BadRequest(new { error = "Vui lòng nhập đầy đủ tên đăng nhập, mật khẩu, họ tên" });
    if (username.Length > 50) return Results.BadRequest(new { error = "Tên đăng nhập không được vượt quá 50 ký tự" });
    if (fullName.Length > 100) return Results.BadRequest(new { error = "Họ tên không được vượt quá 100 ký tự" });
    if (PasswordPolicy.Validate(request.Password, username) is { } weakPassword) return Results.BadRequest(new { error = weakPassword });
    if (!IsValidRole(request.Role)) return Results.BadRequest(new { error = "Vai trò không hợp lệ" });
    if (RequiresSuperadmin(request.Role) && ((User)context.Items["CurrentUser"]!).Role != "superadmin") return Results.Forbid();
    if (await db.Users.AnyAsync(x => x.Username == username)) return Results.Conflict(new { error = $"Tên đăng nhập \"{username}\" đã tồn tại" });
    var user = new User { Username = username, FullName = fullName, Role = request.Role }; user.PasswordHash = hasher.HashPassword(user, request.Password); db.Users.Add(user); await db.SaveChangesAsync(); AuditUserAction(app.Logger, context, "tạo", user.Username, $"vai trò {user.Role}"); return Results.Created($"/api/users/{user.Id}", new { id = user.Id });
});
users.MapPut("/{id:int}", async (int id, UserUpdateRequest request, HttpContext context, WareHubDbContext db, IPasswordHasher<User> hasher) =>
{
    var user = await db.Users.FindAsync(id); if (user is null) return Results.NotFound(new { error = "Không tìm thấy người dùng" });
    var currentUser = (User)context.Items["CurrentUser"]!;
    if (currentUser.Id == id && ((request.Role is not null && request.Role != user.Role) || request.IsActive == false))
        return Results.BadRequest(new { error = "Không thể tự đổi vai trò hoặc tự khoá chính mình" });
    if (RequiresSuperadmin(request.Role, user.Role) && currentUser.Role != "superadmin"
        && (request.Role is not null || request.IsActive.HasValue || !string.IsNullOrWhiteSpace(request.Password)))
        return Results.Forbid();
    if (request.FullName is not null)
    {
        var trimmedFullName = request.FullName.Trim();
        if (trimmedFullName.Length == 0) return Results.BadRequest(new { error = "Họ tên không được để trống" });
        if (trimmedFullName.Length > 100) return Results.BadRequest(new { error = "Họ tên không được vượt quá 100 ký tự" });
        user.FullName = trimmedFullName;
    }
    if (request.Role is not null)
    {
        if (!IsValidRole(request.Role)) return Results.BadRequest(new { error = "Vai trò không hợp lệ" });
        user.Role = request.Role;
    }
    if (request.IsActive.HasValue) user.IsActive = request.IsActive.Value;
    if (!string.IsNullOrWhiteSpace(request.Password))
    {
        if (user.AuthSource == "ldap") return Results.BadRequest(new { error = "Tài khoản gắn LDAP không đặt lại mật khẩu ở đây — mật khẩu quản lý bên Active Directory." });
        if (PasswordPolicy.Validate(request.Password, user.Username) is { } weakPassword) return Results.BadRequest(new { error = weakPassword });
        user.PasswordHash = hasher.HashPassword(user, request.Password);
    }
    await db.SaveChangesAsync(); userCache.Invalidate(id);
    AuditUserAction(app.Logger, context, "sửa", user.Username, $"vai trò {user.Role}, hoạt động {user.IsActive}, đặt lại mật khẩu {!string.IsNullOrWhiteSpace(request.Password)}");
    return Results.Ok(new { ok = true });
});
users.MapDelete("/{id:int}", async (int id, HttpContext context, WareHubDbContext db) =>
{
    var current = (User)context.Items["CurrentUser"]!; if (current.Id == id) return Results.BadRequest(new { error = "Không thể tự xoá chính mình" });
    var user = await db.Users.FindAsync(id); if (user is null) return Results.NotFound(new { error = "Không tìm thấy người dùng" });
    if (RequiresSuperadmin(user.Role) && current.Role != "superadmin") return Results.Forbid();
    db.Users.Remove(user);
    await db.SaveChangesAsync();
    userCache.Invalidate(id); AuditUserAction(app.Logger, context, "xoá", user.Username, ""); return Results.Ok(new { ok = true });
});

var print = app.MapGroup("/api/print").RequireAuthorization();
print.MapPost("/", async (PrintRequest request, HttpContext context, WareHubDbContext db) =>
{
    if (request.DeviceIds is null || request.DeviceIds.Length == 0 || request.DeviceIds.Length > 500 || request.DeviceIds.Any(x => x < 1)) return Results.BadRequest(new { error = "Danh sách thiết bị không hợp lệ" });
    var ids = request.DeviceIds.Distinct().ToArray(); var devicesFound = await db.Devices.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync();
    if (devicesFound.Count != ids.Length) return Results.Conflict(new { error = "Danh sách có thiết bị không tồn tại. Không có thiết bị nào được ghi lịch sử." });
    var user = (User)context.Items["CurrentUser"]!; db.PrintHistory.AddRange(devicesFound.Select(x => new PrintHistory { DeviceId = x.Id, UserId = user.Id, PrintedByName = user.FullName })); await db.SaveChangesAsync();
    var deviceRows = devicesFound.Select(x => new { x.Id, x.Ma, x.Ten, x.Loai, x.Kho, x.Model, x.Cpu, x.Ram, x.Storage, x.IsActive, x.LifecycleStatus, x.UserName, x.RegisteredAt, x.PhongBan, x.GhiChu, x.Producer, x.IpAddress }).ToList();
    return Results.Ok(new { devices = deviceRows });
});
print.MapGet("/history", async (string? from, string? to, string? search, int? page, int? pageSize, WareHubDbContext db) =>
{
    var (currentPage, limit) = ParsePaging(page, pageSize, defaultSize: 30);
    search = ClampText(search, 100); var query = db.PrintHistory.AsNoTracking().AsQueryable();
    if (DateTime.TryParse(from, out var fromDate)) query = query.Where(x => x.PrintedAt >= fromDate.Date);
    if (DateTime.TryParse(to, out var toDate)) query = query.Where(x => x.PrintedAt < toDate.Date.AddDays(1));
    if (!string.IsNullOrWhiteSpace(search)) query = query.Where(x => x.Device.Ma.Contains(search) || x.Device.Ten.Contains(search) || x.PrintedByName.Contains(search));
    var total = await query.CountAsync(); var rows = await query.OrderByDescending(x => x.PrintedAt).Skip((currentPage - 1) * limit).Take(limit).Select(x => new { x.Id, printed_at = x.PrintedAt, x.Device.Ma, x.Device.Ten, x.Device.Loai, x.Device.Kho, printed_by = x.PrintedByName }).ToListAsync(); return Results.Ok(new { history = rows, total, page = currentPage, pageSize = limit });
});

var handovers = app.MapGroup("/api/handovers").RequireAuthorization();
handovers.MapGet("/ldap-search", async (string? q, LdapService ldap, CancellationToken ct) =>
{
    var (searchResult, error) = await SearchLdapAsync(q, ldap, ct);
    if (error is not null) return error;
    var matches = searchResult!;
    return Results.Ok(new
    {
        results = matches.Select(m => new { username = m.Username, full_name = m.FullName, email = m.Email, department = m.Department, employee_id = m.EmployeeId }),
        truncated = matches.Count >= LdapService.MaxResults,
    });
});
handovers.MapGet("/next-no", async (DateOnly? date, WareHubDbContext db) =>
{
    var day = date ?? DateOnly.FromDateTime(DateTime.Today);
    if (day.Year is < 2000 or > 2099) return Results.BadRequest(new { error = "Ngày lập biên bản không hợp lệ" });
    return Results.Ok(new { no = await NextHandoverNoAsync(db, day) });
});
handovers.MapPost("/", async (HandoverRequest request, HttpContext context, WareHubDbContext db) =>
{
    var day = request.RegisterDate ?? DateOnly.FromDateTime(DateTime.Today);
    if (day.Year is < 2000 or > 2099) return Results.BadRequest(new { error = "Ngày lập biên bản không hợp lệ" });
    var device = request.DeviceId is int deviceId ? await db.Devices.AsNoTracking().SingleOrDefaultAsync(x => x.Id == deviceId) : null;
    var user = (User)context.Items["CurrentUser"]!;
    if (request.DeviceId is not null && device is null) return Results.BadRequest(new { error = "Không tìm thấy thiết bị của phiếu" });
    var kind = HandoverKind(device?.Loai);
    var fullName = Truncate(request.FullName, 100);
    var payload = JsonPayload(request.Data);
    return await SaveWithSlipNoAsync(db, request.No, day, NextHandoverNoAsync, no =>
    {
        var handover = new Handover { No = no, Kind = kind, DeviceId = device?.Id, DeviceMa = device?.Ma, FullName = fullName, Payload = payload, UserId = user.Id, CreatedByName = user.FullName };
        db.Handovers.Add(handover);
        return () => handover.Id;
    });
});
handovers.MapPut("/{id:int}", async (int id, HandoverUpdateRequest request, WareHubDbContext db) =>
{
    var handover = await db.Handovers.FindAsync(id);
    if (handover is null) return Results.NotFound(new { error = "Không tìm thấy phiếu" });
    var newNo = Truncate(request.No, 12);
    if (!string.IsNullOrWhiteSpace(newNo) && newNo != handover.No)
    {
        if (await db.Handovers.AnyAsync(x => x.Id != handover.Id && x.No == newNo && x.Kind == handover.Kind)) return Results.Conflict(new { error = $"Số phiếu \"{newNo}\" đã tồn tại" });
        handover.No = newNo;
    }
    handover.FullName = Truncate(request.FullName, 100);
    handover.Payload = JsonPayload(request.Data);
    await db.SaveChangesAsync();
    return Results.Ok(new { no = handover.No, id = handover.Id });
});
handovers.MapGet("/latest", async (int device_id, string? model, WareHubDbContext db) =>
{
    var latest = await db.Handovers.AsNoTracking().Where(x => x.DeviceId == device_id && x.Payload != null)
        .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync();
    if (latest is not null && ParseResultJson(latest.Payload) is { } latestData)
        return Results.Ok(new { found = true, source = "device", no = latest.No, created_at = latest.CreatedAt, data = latestData });

    model = ClampText(model, 200);
    if (!string.IsNullOrWhiteSpace(model))
    {
        var candidates = await db.Handovers.AsNoTracking().Where(x => x.Payload != null && x.Payload.Contains(model))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Take(30).ToListAsync();
        foreach (var candidate in candidates)
        {
            if (ParseResultJson(candidate.Payload) is not JsonElement { ValueKind: JsonValueKind.Object } data) continue;
            if (data.TryGetProperty("model", out var modelValue) && modelValue.ValueKind == JsonValueKind.String && string.Equals(modelValue.GetString()?.Trim(), model.Trim(), StringComparison.OrdinalIgnoreCase))
                return Results.Ok(new { found = true, source = "model", no = candidate.No, created_at = candidate.CreatedAt, data });
        }
    }
    return Results.Ok(new { found = false });
});
handovers.MapPost("/{id:int}/sync-glpi", async (int id, WareHubDbContext db, GlpiClient glpi, CancellationToken ct) =>
{
    var handover = await db.Handovers.FindAsync([id], ct);
    if (handover is null) return Results.NotFound(new { error = "Không tìm thấy phiếu" });
    var device = handover.DeviceId is int deviceId ? await db.Devices.AsNoTracking().SingleOrDefaultAsync(x => x.Id == deviceId, ct) : null;
    if (device?.GlpiId is not int glpiId || string.IsNullOrEmpty(device.Loai))
        return Results.BadRequest(new { error = "Thiết bị của phiếu này không có trên GLPI nên không cập nhật được" });
    if (!await glpi.CanWriteDeliveryFormAsync(device.Loai, ct))
        return Results.BadRequest(new { error = $"GLPI không hỗ trợ ghi Delivery form qua API cho loại thiết bị này ({device.Loai}). Hãy nhập số phiếu trực tiếp trên GLPI." });
    // Thiết bị đính kèm + màn hình trong phiếu cũng được ghi cùng số phiếu.
    var extraIds = HandoverExtraDeviceIds(handover.Payload, device.Id);
    var extras = extraIds.Count == 0 ? [] : await db.Devices.AsNoTracking().Where(x => extraIds.Contains(x.Id)).ToListAsync(ct);
    var writable = new List<Device>();
    var skipped = new List<string>();
    foreach (var extra in extras)
        if (extra.GlpiId is not null && await glpi.CanWriteDeliveryFormAsync(extra.Loai, ct)) writable.Add(extra);
        else skipped.Add(extra.Ma);
    string? mainGlpiSerial;
    try
    {
        mainGlpiSerial = await glpi.SetDeliveryFormAsync(device.Loai, glpiId, device.Ma, handover.No, ct);
    }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
    }
    var written = new System.Collections.Concurrent.ConcurrentBag<object>();
    var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
    await Parallel.ForEachAsync(writable, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct }, async (extra, token) =>
    {
        try
        {
            var glpiSerial = await glpi.SetDeliveryFormAsync(extra.Loai, extra.GlpiId!.Value, extra.Ma, handover.No, token);
            written.Add(new { ma = extra.Ma, loai = extra.Loai, glpi_serial = glpiSerial });
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException) { failures.Add($"{extra.Ma}: {ex.Message}"); }
    });
    if (!failures.IsEmpty)
        return Results.Json(new { error = $"Đã ghi thiết bị chính nhưng lỗi {failures.Count} thiết bị đính kèm — {string.Join(" | ", failures)}" }, statusCode: StatusCodes.Status502BadGateway);
    handover.GlpiSyncedNo = handover.No;
    handover.GlpiSyncedAt = DateTime.Now;
    await db.SaveChangesAsync(ct);
    var devicesWritten = new List<object> { new { ma = device.Ma, loai = device.Loai, glpi_serial = mainGlpiSerial } };
    devicesWritten.AddRange(written);
    return Results.Ok(new { ok = true, glpi_synced_no = handover.GlpiSyncedNo, glpi_synced_at = handover.GlpiSyncedAt, devices = devicesWritten, extra_synced = writable.Count, skipped });
});
handovers.MapGet("/", async (string? search, string? kind, string? sync, int? page, int? pageSize, WareHubDbContext db) =>
{
    search = ClampText(search, 100);
    var query = db.Handovers.AsNoTracking().AsQueryable();
    if (sync == "synced") query = query.Where(x => x.GlpiSyncedNo != null && x.GlpiSyncedNo == x.No);
    else if (sync == "pending") query = query.Where(x => x.GlpiSyncedNo == null || x.GlpiSyncedNo != x.No);
    if (!string.IsNullOrWhiteSpace(search))
    {
        var term = search.Trim();
        query = query.Where(x => x.No.Contains(term) || (x.FullName ?? "").Contains(term) || (x.DeviceMa ?? "").Contains(term) || (x.Payload ?? "").Contains(term));
    }
    if (kind == "phone") query = query.Where(x => x.Kind == "mobile");
    else if (kind == "computer") query = query.Where(x => x.Kind == "computer");
    var (currentPage, limit) = ParsePaging(page, pageSize, defaultSize: 30);
    var total = await query.CountAsync();
    var rows = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Skip((currentPage - 1) * limit).Take(limit).ToListAsync();
    var missingNameUserIds = rows.Where(x => string.IsNullOrEmpty(x.CreatedByName)).Select(x => x.UserId).Distinct().ToList();
    var userNames = missingNameUserIds.Count > 0
        ? await db.Users.AsNoTracking().Where(x => missingNameUserIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.FullName)
        : [];
    var items = rows.Select(x => new
    {
        x.Id, x.No, x.DeviceId, x.DeviceMa, x.FullName, x.CreatedAt, x.GlpiSyncedAt,
        GlpiSynced = x.GlpiSyncedNo != null && x.GlpiSyncedNo == x.No,
        PrintedBy = string.IsNullOrEmpty(x.CreatedByName) ? userNames.GetValueOrDefault(x.UserId) : x.CreatedByName,
        Data = ParseResultJson(x.Payload),
    });
    return Results.Ok(new { handovers = items, total, page = currentPage, pageSize = limit, totalPages = TotalPages(total, limit) });
});
handovers.MapDelete("/{id:int}", async (int id, WareHubDbContext db) =>
{
    var handover = await db.Handovers.FindAsync(id);
    if (handover is null) return Results.NotFound(new { error = "Không tìm thấy phiếu" });
    db.Handovers.Remove(handover);
    await db.SaveChangesAsync();
    return Results.Ok(new { ok = true });
}).RequireAuthorization("admin");

var loans = app.MapGroup("/api/loans").RequireAuthorization();
loans.MapGet("/ldap-search", async (string? q, LdapService ldap, WareHubDbContext db, CancellationToken ct) =>
{
    var (searchResult, error) = await SearchLdapAsync(q, ldap, ct);
    if (error is not null) return error;
    var matches = searchResult!;
    var employeeIds = matches.Where(m => !string.IsNullOrWhiteSpace(m.EmployeeId)).Select(m => m.EmployeeId!).Distinct().ToList();
    var costCenters = employeeIds.Count == 0 ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        : await db.EmployeeCostCenters.AsNoTracking().Where(x => employeeIds.Contains(x.EmployeeId))
            .ToDictionaryAsync(x => x.EmployeeId, x => x.CostCenter, StringComparer.OrdinalIgnoreCase, ct);
    return Results.Ok(new
    {
        results = matches.Select(m => new
        {
            username = m.Username, full_name = m.FullName, email = m.Email, department = m.Department, employee_id = m.EmployeeId,
            cost_center = m.EmployeeId != null && costCenters.TryGetValue(m.EmployeeId, out var cc) ? cc : null,
        }),
        truncated = matches.Count >= LdapService.MaxResults,
    });
});
loans.MapGet("/next-no", async (DateOnly? date, WareHubDbContext db) =>
{
    var day = date ?? DateOnly.FromDateTime(DateTime.Today);
    if (day.Year is < 2000 or > 2099) return Results.BadRequest(new { error = "Ngày không hợp lệ" });
    return Results.Ok(new { no = await NextLoanNoAsync(db, day) });
});
loans.MapPost("/", async (DeviceLoanRequest request, HttpContext context, WareHubDbContext db) =>
{
    var borrowerName = Truncate(request.BorrowerName, 100);
    if (string.IsNullOrWhiteSpace(borrowerName)) return Results.BadRequest(new { error = "Thiếu họ tên người mượn" });
    if (SignatureError(request.Signature, "Thiếu chữ ký người mượn") is { } signatureError) return Results.BadRequest(new { error = signatureError });
    var payload = JsonPayload(request.Data);
    if (!(request.Data is { ValueKind: JsonValueKind.Object } dataValue && dataValue.TryGetProperty("devices", out var devicesEl) && devicesEl.ValueKind == JsonValueKind.Array && devicesEl.GetArrayLength() > 0))
        return Results.BadRequest(new { error = "Chưa chọn thiết bị cho mượn" });
    var borrowedAt = request.BorrowedAt ?? DateTime.Now;
    var day = DateOnly.FromDateTime(borrowedAt);
    if (day.Year is < 2000 or > 2099) return Results.BadRequest(new { error = "Thời gian mượn không hợp lệ" });
    if (request.DueAt is { } due && due < borrowedAt) return Results.BadRequest(new { error = "Hạn trả không được trước thời gian mượn" });
    var user = (User)context.Items["CurrentUser"]!;
    return await SaveWithSlipNoAsync(db, request.No, day, NextLoanNoAsync, no =>
    {
        var loan = new DeviceLoan { No = no, BorrowerName = borrowerName, Department = Truncate(request.Department, 100), EmployeeId = Truncate(request.EmployeeId, 50), CostCenter = Truncate(request.CostCenter, 50), BorrowedAt = borrowedAt, DueAt = request.DueAt, Payload = payload, Signature = request.Signature, UserId = user.Id, CreatedByName = user.FullName };
        db.DeviceLoans.Add(loan);
        return () => loan.Id;
    });
});
loans.MapPut("/{id:int}", async (int id, DeviceLoanUpdateRequest request, WareHubDbContext db) =>
{
    var loan = await db.DeviceLoans.FindAsync(id);
    if (loan is null) return Results.NotFound(new { error = "Không tìm thấy phiếu" });
    var borrowerName = Truncate(request.BorrowerName, 100);
    if (!string.IsNullOrWhiteSpace(borrowerName)) loan.BorrowerName = borrowerName;
    loan.Department = Truncate(request.Department, 100);
    loan.EmployeeId = Truncate(request.EmployeeId, 50);
    loan.CostCenter = Truncate(request.CostCenter, 50);
    if (request.DueAt is { } due && due < loan.BorrowedAt) return Results.BadRequest(new { error = "Hạn trả không được trước thời gian mượn" });
    loan.DueAt = request.DueAt;
    if (request.Data is not null) loan.Payload = JsonPayload(request.Data);
    await db.SaveChangesAsync();
    return Results.Ok(new { ok = true, id = loan.Id });
});
loans.MapPut("/{id:int}/return", async (int id, DeviceLoanReturnRequest request, WareHubDbContext db) =>
{
    var loan = await db.DeviceLoans.FindAsync(id);
    if (loan is null) return Results.NotFound(new { error = "Không tìm thấy phiếu" });
    if (loan.ReturnedAt is not null) return Results.Conflict(new { error = "Phiếu này đã đánh dấu trả rồi" });
    if (SignatureError(request.Signature, "Thiếu chữ ký người trả") is { } signatureError) return Results.BadRequest(new { error = signatureError });
    var returnedAt = request.ReturnedAt ?? DateTime.Now;
    if (returnedAt < loan.BorrowedAt) return Results.BadRequest(new { error = "Thời gian trả không được trước thời gian mượn" });
    if (returnedAt > DateTime.Now.AddDays(1)) return Results.BadRequest(new { error = "Thời gian trả không được ở tương lai" });
    loan.ReturnedAt = returnedAt;
    loan.ReturnSignature = request.Signature;
    await db.SaveChangesAsync();
    return Results.Ok(new { ok = true, returned_at = loan.ReturnedAt, return_signature = loan.ReturnSignature });
});
loans.MapGet("/", async (string? search, string? status, int? page, int? pageSize, WareHubDbContext db) =>
{
    search = ClampText(search, 100);
    var query = db.DeviceLoans.AsNoTracking().AsQueryable();
    if (!string.IsNullOrWhiteSpace(search))
    {
        var term = search.Trim();
        query = query.Where(x => x.No.Contains(term) || x.BorrowerName.Contains(term) || (x.Department ?? "").Contains(term) || (x.EmployeeId ?? "").Contains(term) || (x.CostCenter ?? "").Contains(term) || (x.Payload ?? "").Contains(term));
    }
    var now = DateTime.Now;
    // Đếm 3 trạng thái trong 1 truy vấn (trước đây frontend gọi thêm 3 request chỉ để lấy số đếm).
    var counts = await query.GroupBy(_ => 1).Select(g => new
    {
        borrowed = g.Count(x => x.ReturnedAt == null && (x.DueAt == null || x.DueAt >= now)),
        overdue = g.Count(x => x.ReturnedAt == null && x.DueAt != null && x.DueAt < now),
        returned = g.Count(x => x.ReturnedAt != null),
    }).FirstOrDefaultAsync() ?? new { borrowed = 0, overdue = 0, returned = 0 };
    if (status == "returned") query = query.Where(x => x.ReturnedAt != null);
    else if (status == "overdue") query = query.Where(x => x.ReturnedAt == null && x.DueAt != null && x.DueAt < now);
    else if (status == "borrowed") query = query.Where(x => x.ReturnedAt == null && (x.DueAt == null || x.DueAt >= now));
    var (currentPage, limit) = ParsePaging(page, pageSize, defaultSize: 30);
    var total = await query.CountAsync();
    // Không SELECT 2 cột chữ ký (ảnh base64 LONGTEXT) cho danh sách — chỉ lấy khi mở phiếu qua GET /loans/{id}.
    var rows = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Skip((currentPage - 1) * limit).Take(limit)
        .Select(x => new { x.Id, x.No, x.BorrowerName, x.Department, x.EmployeeId, x.CostCenter, x.BorrowedAt, x.DueAt, x.ReturnedAt, x.CreatedAt, x.CreatedByName, x.Payload })
        .ToListAsync();
    var items = rows.Select(x => new
    {
        x.Id, x.No, x.BorrowerName, x.Department, x.EmployeeId, x.CostCenter, x.BorrowedAt, x.DueAt, x.ReturnedAt, x.CreatedAt, x.CreatedByName,
        Status = LoanStatus(x.ReturnedAt, x.DueAt, now),
        Data = ParseResultJson(x.Payload),
    });
    return Results.Ok(new { loans = items, total, page = currentPage, pageSize = limit, totalPages = TotalPages(total, limit), counts });
});
loans.MapGet("/{id:int}", async (int id, WareHubDbContext db) =>
{
    var x = await db.DeviceLoans.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id);
    if (x is null) return Results.NotFound(new { error = "Không tìm thấy phiếu" });
    return Results.Ok(new
    {
        x.Id, x.No, x.BorrowerName, x.Department, x.EmployeeId, x.CostCenter, x.BorrowedAt, x.DueAt, x.ReturnedAt, x.CreatedAt, x.CreatedByName,
        Status = LoanStatus(x.ReturnedAt, x.DueAt, DateTime.Now),
        x.Signature, x.ReturnSignature,
        Data = ParseResultJson(x.Payload),
    });
});
loans.MapDelete("/{id:int}", async (int id, WareHubDbContext db) =>
{
    var loan = await db.DeviceLoans.FindAsync(id);
    if (loan is null) return Results.NotFound(new { error = "Không tìm thấy phiếu" });
    db.DeviceLoans.Remove(loan);
    await db.SaveChangesAsync();
    return Results.Ok(new { ok = true });
}).RequireAuthorization("admin");

app.MapGet("/api/diagnostics/ldap", async (LdapService ldap, IOptions<LdapOptions> ldapOptions, CancellationToken ct) =>
{
    var opts = ldapOptions.Value;
    object protocolsResult;
    try
    {
        var matches = await ldap.SearchUsersAsync("a", ct);
        protocolsResult = new { ok = true, count = matches.Count };
    }
    catch (Exception ex)
    {
        protocolsResult = new { ok = false, exceptionType = ex.GetType().FullName, message = ex.Message };
    }

    object adsiResult;
    try
    {
#pragma warning disable CA1416
        using var de = new System.DirectoryServices.DirectoryEntry($"LDAP://{opts.Host}:{opts.Port}/{opts.BaseDn}", opts.BindUsername, opts.BindPassword);
        using var searcher = new System.DirectoryServices.DirectorySearcher(de) { Filter = "(sAMAccountName=*a*)" };
        searcher.PropertiesToLoad.Add("sAMAccountName");
        var result = searcher.FindOne();
#pragma warning restore CA1416
        adsiResult = new { ok = true, found = result is not null };
    }
    catch (Exception ex)
    {
        adsiResult = new { ok = false, exceptionType = ex.GetType().FullName, message = ex.Message };
    }

    return Results.Ok(new { protocols = protocolsResult, adsi = adsiResult });
}).RequireAuthorization("admin");

var employees = app.MapGroup("/api/employees").RequireAuthorization("admin");
employees.MapGet("/cost-centers/count", async (WareHubDbContext db) => Results.Ok(new { count = await db.EmployeeCostCenters.CountAsync() }));
employees.MapPost("/cost-centers/import", async (HttpRequest request, WareHubDbContext db) =>
{
    request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 8_388_608;
    if (!request.HasFormContentType) return Results.BadRequest(new { error = "Thiếu file" });
    var form = await request.ReadFormAsync();
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0) return Results.BadRequest(new { error = "Thiếu file" });
    if (file.Length > 8_388_608) return Results.BadRequest(new { error = "File quá lớn (tối đa 8MB)" });
    if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Chỉ nhận file .xlsx" });

    List<(string EmployeeId, string? FullName, string CostCenter)> rows;
    List<int> numericIdRows;
    try
    {
        using var stream = file.OpenReadStream();
        using var workbook = new XLWorkbook(stream);
        if (!workbook.Worksheets.Any()) return Results.BadRequest(new { error = "File không có sheet nào" });
        var sheet = workbook.Worksheets.First();
        var headerRow = sheet.FirstRowUsed();
        if (headerRow is null) return Results.BadRequest(new { error = "File rỗng" });
        int? employeeIdCol = null, fullNameCol = null, costCenterCol = null;
        foreach (var cell in headerRow.CellsUsed())
        {
            var header = cell.GetString().Trim().ToLowerInvariant().Replace(" ", "");
            if (header is "msnv" or "employeeid" or "mnv") employeeIdCol = cell.Address.ColumnNumber;
            else if (header is "fullname" or "hoten" or "name") fullNameCol = cell.Address.ColumnNumber;
            else if (header is "costcenter") costCenterCol = cell.Address.ColumnNumber;
        }
        if (employeeIdCol is null || costCenterCol is null)
            return Results.BadRequest(new { error = "Thiếu cột MSNV hoặc CostCenter trong file (dòng đầu phải có tiêu đề cột)" });

        rows = new();
        numericIdRows = new();
        foreach (var row in sheet.RowsUsed().Skip(1))
        {
            var idCell = row.Cell(employeeIdCol.Value);
            var employeeId = idCell.GetString().Trim();
            if (string.IsNullOrWhiteSpace(employeeId)) continue;
            var costCenter = row.Cell(costCenterCol.Value).GetString().Trim();
            if (string.IsNullOrWhiteSpace(costCenter)) continue;
            var fullName = fullNameCol.HasValue ? row.Cell(fullNameCol.Value).GetString().Trim() : null;
            // Cột MSNV lưu dạng số (không phải Text) nghĩa là Excel đã tự bỏ số 0 đầu trước khi tới đây —
            // không thể khôi phục, chỉ báo lại dòng nào để người import tự kiểm tra và sửa trong file gốc.
            if (idCell.DataType == XLDataType.Number) numericIdRows.Add(row.RowNumber());
            rows.Add((Truncate(employeeId, 50)!, Truncate(fullName, 100), Truncate(costCenter, 50)!));
        }
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = $"Không đọc được file Excel: {ex.Message}" });
    }
    if (rows.Count == 0) return Results.BadRequest(new { error = "Không có dòng dữ liệu hợp lệ trong file" });

    var deduped = rows.GroupBy(r => r.EmployeeId, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()).ToList();
    var now = DateTime.Now;
    var strategy = db.Database.CreateExecutionStrategy();
    await strategy.ExecuteAsync(async () =>
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM employee_cost_centers");
        foreach (var batch in deduped.Chunk(500))
        {
            db.EmployeeCostCenters.AddRange(batch.Select(r => new EmployeeCostCenter { EmployeeId = r.EmployeeId, FullName = r.FullName, CostCenter = r.CostCenter, ImportedAt = now }));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        await tx.CommitAsync();
    });
    return Results.Ok(new { imported = deduped.Count, skipped = rows.Count - deduped.Count, numeric_id_rows = numericIdRows });
});

var printLabels = app.MapGroup("/api/print-labels").RequireAuthorization();
printLabels.MapGet("/", async (WareHubDbContext db) => Results.Ok(new
{
    overrides = await db.PrintLabelOverrides.AsNoTracking().ToDictionaryAsync(x => x.LabelKey, x => x.Value),
}));
printLabels.MapPut("/", async (Dictionary<string, string?> overrides, WareHubDbContext db) =>
{
    await UpsertPrintLabelOverridesAsync(db, overrides);
    return Results.Ok(new { ok = true });
}).RequireAuthorization("admin");
printLabels.MapPost("/import", async (HttpRequest request, WareHubDbContext db) =>
{
    request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 8_388_608;
    if (!request.HasFormContentType) return Results.BadRequest(new { error = "Thiếu file" });
    var form = await request.ReadFormAsync();
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0) return Results.BadRequest(new { error = "Thiếu file" });
    if (file.Length > 8_388_608) return Results.BadRequest(new { error = "File quá lớn (tối đa 8MB)" });
    if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Chỉ nhận file .xlsx" });

    Dictionary<string, string?> overrides;
    try
    {
        using var stream = file.OpenReadStream();
        using var workbook = new XLWorkbook(stream);
        if (!workbook.Worksheets.Any()) return Results.BadRequest(new { error = "File không có sheet nào" });
        var sheet = workbook.Worksheets.First();
        var headerRow = sheet.FirstRowUsed();
        if (headerRow is null) return Results.BadRequest(new { error = "File rỗng" });
        int? keyCol = null, valueCol = null;
        foreach (var cell in headerRow.CellsUsed())
        {
            var header = cell.GetString().Trim().ToLowerInvariant().Replace(" ", "");
            if (header is "key" or "makey" or "khoa") keyCol = cell.Address.ColumnNumber;
            else if (header is "value" or "giatri" or "noidung") valueCol = cell.Address.ColumnNumber;
        }
        if (keyCol is null || valueCol is null)
            return Results.BadRequest(new { error = "Thiếu cột Key hoặc Value trong file (dòng đầu phải có tiêu đề cột)" });

        overrides = new(StringComparer.Ordinal);
        foreach (var row in sheet.RowsUsed().Skip(1))
        {
            var key = row.Cell(keyCol.Value).GetString().Trim();
            if (string.IsNullOrWhiteSpace(key)) continue;
            overrides[key] = row.Cell(valueCol.Value).GetString();
        }
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = $"Không đọc được file Excel: {ex.Message}" });
    }
    if (overrides.Count == 0) return Results.BadRequest(new { error = "Không có dòng dữ liệu hợp lệ trong file" });

    await UpsertPrintLabelOverridesAsync(db, overrides);
    return Results.Ok(new { imported = overrides.Count });
}).RequireAuthorization("admin");

var qr = app.MapGroup("/api/qr").RequireAuthorization();
qr.MapGet("/devices/{deviceId:int}", async (int deviceId, int? size, WareHubDbContext db) =>
{
    var device = await db.Devices.AsNoTracking().SingleOrDefaultAsync(x => x.Id == deviceId); if (device is null) return Results.NotFound(new { error = "Không tìm thấy thiết bị" });
    var pixels = Math.Clamp(size ?? 256, 64, 1024); var payload = device.Ma.Trim();
    using var generator = new QRCodeGenerator(); using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M); var png = new PngByteQRCode(data).GetGraphic(Math.Max(pixels / 25, 4)); return Results.File(png, "image/png");
});

var apiKeys = app.MapGroup("/api/apikeys").RequireAuthorization("admin");
apiKeys.MapGet("/", async (WareHubDbContext db) => Results.Ok(new
{
    keys = await db.ApiKeys.AsNoTracking().OrderByDescending(x => x.CreatedAt)
        .Select(x => new { x.Id, x.Name, scopes = x.Scopes, created_by = x.CreatedByName, created_at = x.CreatedAt, last_used_at = x.LastUsedAt })
        .ToListAsync(),
}));
apiKeys.MapPost("/", async (ApiKeyCreateRequest request, HttpContext context, WareHubDbContext db) =>
{
    var name = Truncate(request.Name, 100);
    if (string.IsNullOrWhiteSpace(name)) return Results.BadRequest(new { error = "Vui lòng nhập tên để nhận biết API key (vd \"QR cho Nguyễn Văn A\")" });
    var scopes = (request.Scopes ?? []).Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length > 0).Distinct().ToList();
    if (scopes.Count == 0) return Results.BadRequest(new { error = $"Chọn ít nhất 1 quyền. Quyền hợp lệ: {string.Join(", ", ApiKeyScope.Definitions.Keys)}" });
    var unknown = scopes.Where(s => !ApiKeyScope.Definitions.ContainsKey(s)).ToList();
    if (unknown.Count > 0) return Results.BadRequest(new { error = $"Quyền không hợp lệ: {string.Join(", ", unknown)}. Quyền hợp lệ: {string.Join(", ", ApiKeyScope.Definitions.Keys)}" });

    var rawKey = $"whk_{Convert.ToHexString(RandomNumberGenerator.GetBytes(32))}";
    var currentUser = (User)context.Items["CurrentUser"]!;
    var key = new ApiKey { Name = name!, KeyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey))), Scopes = string.Join(',', scopes), CreatedByName = currentUser.FullName };
    db.ApiKeys.Add(key);
    await db.SaveChangesAsync();
    return Results.Created($"/api/apikeys/{key.Id}", new { id = key.Id, key = rawKey, name = key.Name, scopes });
});
apiKeys.MapDelete("/{id:int}", async (int id, WareHubDbContext db) =>
{
    var key = await db.ApiKeys.FindAsync(id);
    if (key is null) return Results.NotFound(new { error = "Không tìm thấy API key" });
    db.ApiKeys.Remove(key);
    await db.SaveChangesAsync();
    return Results.Ok(new { ok = true });
});

app.Run();

static bool IsMaintenanceExempt(HttpRequest request) =>
    request.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase)
    || request.Path.Equals("/api/ready", StringComparison.OrdinalIgnoreCase)
    || (HttpMethods.IsGet(request.Method) && request.Path.Equals("/api/maintenance", StringComparison.OrdinalIgnoreCase))
    || (HttpMethods.IsPost(request.Method) && request.Path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase));
static bool IsMaintenanceExemptRole(string? role) => role is "admin" or "superadmin";
static bool IsValidRole(string? role) => role is "admin" or "staff" or "superadmin";
static bool RequiresSuperadmin(string? requestedRole, string? currentRole = null) =>
    requestedRole == "superadmin" || currentRole == "superadmin";

static string? ValidateDevice(DeviceRequest request)
{
    if (string.IsNullOrWhiteSpace(request.Ma) || string.IsNullOrWhiteSpace(request.Ten) || string.IsNullOrWhiteSpace(request.Loai))
        return "Vui lòng nhập Mã, Tên và Loại thiết bị";
    if (request.Loai is not ("laptop" or "desktop" or "tablet" or "pda" or "monitor" or "phone" or "printer"))
        return "Loại thiết bị không hợp lệ";
    var tooLong = new (string Label, string? Value, int Max)[]
    {
        ("Mã thiết bị", request.Ma, 50),
        ("Tên thiết bị", request.Ten, 150),
        ("Model", request.Model, 150),
        ("CPU", request.Cpu, 100),
        ("RAM", request.Ram, 100),
        ("Storage", request.Storage, 100),
        ("User Name", request.UserName, 100),
        ("Phòng ban", request.PhongBan, 100),
        ("Ghi chú", request.GhiChu, 500),
        ("Nhà sản xuất", request.Producer, 100),
        ("IP Address", request.IpAddress, 45),
        ("Windows", request.OsName, 100),
        ("Office", request.OfficeName, 100),
        ("Số điện thoại", request.PhoneNumber, 30),
        ("Serial SIM", request.SimSerial, 50),
    }.FirstOrDefault(field => (field.Value?.Length ?? 0) > field.Max);
    return tooLong.Label is not null ? $"{tooLong.Label} không được vượt quá {tooLong.Max} ký tự" : null;
}
static Device ToDevice(DeviceRequest request) { var device = new Device { IsActive = true, LifecycleStatus = "old" }; CopyDevice(device, request); return device; }
static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
static void CopyDevice(Device target, DeviceRequest request)
{
    target.Ma = request.Ma!.Trim();
    target.Ten = request.Ten!.Trim();
    target.Loai = request.Loai!;
    target.Kho = request.Loai == "phone" ? "12" : "24";
    target.Model = request.Model;
    target.Cpu = request.Cpu;
    target.Ram = request.Ram;
    target.Storage = request.Storage;
    target.UserName = request.UserName;
    target.RegisteredAt = request.RegisteredAt;
    target.PhongBan = request.PhongBan;
    target.GhiChu = request.GhiChu;
    target.Producer = request.Producer;
    target.IpAddress = request.IpAddress;
    target.OsName = NullIfBlank(request.OsName);
    target.OfficeName = NullIfBlank(request.OfficeName);
    target.PhoneNumber = NullIfBlank(request.PhoneNumber);
    target.SimSerial = NullIfBlank(request.SimSerial);
}
static string? Truncate(string? value, int max) => string.IsNullOrWhiteSpace(value) ? null : (value.Length > max ? value[..max] : value);
static async Task<(List<LdapUserMatch>? Matches, IResult? Error)> SearchLdapAsync(string? q, LdapService ldap, CancellationToken ct)
{
    var query = q?.Trim();
    if (query?.Length == 1) return (null, Results.BadRequest(new { error = "Nhập ít nhất 2 ký tự để tìm" }));
    if (!ldap.IsConfigured) return (null, Results.BadRequest(new { error = "Chưa cấu hình kết nối LDAP (mục \"Ldap\" trong cấu hình)." }));
    try { return (await ldap.SearchUsersAsync(query, ct), null); }
    catch (Exception ex) when (ex is DirectoryException or InvalidOperationException) { return (null, Results.BadRequest(new { error = $"Không kết nối được LDAP: {ex.Message}" })); }
}
static Dictionary<string, string?> SnapshotDevice(Device device) => new()
{
    ["ma"] = device.Ma,
    ["ten"] = device.Ten,
    ["loai"] = device.Loai,
    ["model"] = device.Model,
    ["producer"] = device.Producer,
    ["ip_address"] = device.IpAddress,
    ["user_name"] = device.UserName,
    ["phong_ban"] = device.PhongBan,
    ["ghi_chu"] = device.GhiChu,
    ["registered_at"] = device.RegisteredAt?.ToString("yyyy-MM-dd"),
    ["cpu"] = device.Cpu,
    ["ram"] = device.Ram,
    ["storage"] = device.Storage,
    ["os_name"] = device.OsName,
    ["office_name"] = device.OfficeName,
    ["phone_number"] = device.PhoneNumber,
    ["sim_serial"] = device.SimSerial,
};

static async Task RunGlpiSyncAsync(IServiceScopeFactory scopes, int userId, GlpiSyncJob job, ILogger logger, CancellationToken ct)
{
    var startedAt = DateTimeOffset.UtcNow;
    await using var scope = scopes.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<WareHubDbContext>();
    var glpi = scope.ServiceProvider.GetRequiredService<GlpiClient>();
    var actorName = await db.Users.AsNoTracking().Where(x => x.Id == userId).Select(x => x.FullName).SingleOrDefaultAsync(ct) ?? "?";
    job.Report("lists");

    try
    {
        var computersTask = TryFetchAsync(() => glpi.GetComputersAsync(ct), ct);
        var phonesTask = TryFetchAsync(() => glpi.GetPhonesAsync(ct), ct);
        var tabletsTask = TryFetchAsync(() => glpi.GetTabletsAsync(ct), ct);
        var monitorsTask = TryFetchAsync(() => glpi.GetMonitorsAsync(ct), ct);
        var printersTask = TryFetchAsync(() => glpi.GetPrintersAsync(ct), ct);
        await Task.WhenAll(computersTask, phonesTask, tabletsTask, monitorsTask, printersTask);
        var (computers, computerError) = computersTask.Result;
        if (computerError is not null)
        {
            job.Fail(computerError);
            await PersistGlpiSyncRunAsync(scopes, startedAt, actorName, false, null, computerError, logger);
            return;
        }
        var (phones, phoneError) = phonesTask.Result;
        var (tablets, tabletError) = tabletsTask.Result;
        var (monitors, monitorError) = monitorsTask.Result;
        var (printers, printerError) = printersTask.Result;

        var assets = computers.Select(c => (Asset: c, Loai: ComputerLoai(c), Kho: "24"))
            .Concat(phones.Select(p => (Asset: p, Loai: PhoneLoai(p), Kho: PhoneLoai(p) == "pda" ? "24" : "12")))
            .Concat(tablets.Select(t => (Asset: t, Loai: "tablet", Kho: "24")))
            .Concat(monitors.Select(m => (Asset: m, Loai: "monitor", Kho: "24")))
            .Concat(printers.Select(p => (Asset: p, Loai: "printer", Kho: "24")))
            .ToList();

        var detailReport = new GlpiDetailReport();
        var details = new Dictionary<int, GlpiComputerDetails>();
        var phoneDetails = new Dictionary<int, GlpiPhoneDetails>();
        if (glpi.DetailsEnabled && computers.Count > 0)
        {
            try { details = await glpi.GetDetailsForComputersAsync(computers.Where(c => !string.IsNullOrWhiteSpace(c.Serial)).Select(c => c.Id), detailReport, (done, total) => job.Report("computers", done, total), ct); }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) { detailReport.Warn("all", $"Không lấy được chi tiết máy tính: {ex.Message}"); }
        }

        if (glpi.DetailsEnabled && phones.Count > 0)
        {
            job.Report("phones");
            try
            {
                var simcards = await glpi.GetSimcardsAsync(ct);
                phoneDetails = GlpiParsers.MatchPhonesByUser(phones, simcards);
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) { detailReport.Warn("sim-all", $"Không lấy được danh sách SIM: {ex.Message}"); }
        }
        var detailed = 0;
        bool ApplyExtras(Device device, string loai, int glpiId)
        {
            if (loai is "laptop" or "desktop" && details.TryGetValue(glpiId, out var computer) && computer.HasAny) { ApplyDetails(device, computer); return true; }
            if (loai == "phone" && phoneDetails.TryGetValue(glpiId, out var sim) && sim.HasAny) { ApplyPhoneDetails(device, sim); return true; }
            return false;
        }

        var existingBySerial = await db.Devices.ToDictionaryAsync(x => x.Ma, StringComparer.OrdinalIgnoreCase);
        var existingByGlpiKey = existingBySerial.Values
            .Where(x => x.GlpiId is not null && x.GlpiType is not null)
            .GroupBy(x => (x.GlpiType!, x.GlpiId!.Value))
            .ToDictionary(g => g.Key, g => g.First());
        var seenSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int created = 0, updated = 0, unchanged = 0, skipped = 0, duplicates = 0, errors = 0, processed = 0;
        var skippedNames = new List<string>();
        var errorNames = new List<string>();

        const int batchSize = 200;
        var pending = new List<(EntityEntry Entry, string Kind, string Label)>();

        async Task FlushAsync()
        {
            if (pending.Count == 0) return;
            var remaining = pending;
            pending = [];
            while (remaining.Count > 0)
            {
                try
                {
                    await db.SaveChangesAsync(CancellationToken.None);
                    remaining = [];
                }
                catch (DbUpdateException ex)
                {
                    var failedEntities = ex.Entries.Select(e => e.Entity).ToHashSet();
                    var next = new List<(EntityEntry Entry, string Kind, string Label)>();
                    var isolated = failedEntities.Count > 0;
                    foreach (var item in remaining)
                    {
                        if (isolated && !failedEntities.Contains(item.Entry.Entity)) { next.Add(item); continue; }
                        errors++;
                        if (item.Kind == "created") created--; else if (item.Kind == "updated") updated--;
                        if (errorNames.Count < 20) errorNames.Add($"{item.Label}: {ex.InnerException?.Message ?? ex.Message}");
                        if (item.Entry.State != EntityState.Detached) item.Entry.State = EntityState.Detached;
                    }
                    remaining = next;
                }
            }
        }

        foreach (var (c, loai, kho) in assets)
        {
            processed++;
            var serial = Truncate(c.Serial, 50);
            if (string.IsNullOrWhiteSpace(serial))
            {
                skipped++;
                if (skippedNames.Count < 20) skippedNames.Add(Truncate(c.Name, 60) ?? $"GLPI #{c.Id}");
                continue;
            }
            if (!seenSerials.Add(serial)) { duplicates++; continue; }

            Device? existing = existingByGlpiKey.TryGetValue((loai, c.Id), out var byGlpi) ? byGlpi
                : loai is "laptop" or "desktop" && existingByGlpiKey.TryGetValue((loai == "laptop" ? "desktop" : "laptop", c.Id), out var byOtherComputerLoai) ? byOtherComputerLoai
                : loai is "phone" or "pda" && existingByGlpiKey.TryGetValue((loai == "phone" ? "pda" : "phone", c.Id), out var byOtherPhoneLoai) ? byOtherPhoneLoai
                : existingBySerial.TryGetValue(serial, out var bySerial) && bySerial.GlpiId is null ? bySerial
                : null;

            if (existing is not null)
            {
                if (!string.Equals(existing.Ma, serial, StringComparison.OrdinalIgnoreCase)
                    && existingBySerial.TryGetValue(serial, out var conflict) && conflict.Id != existing.Id)
                {
                    skipped++;
                    if (skippedNames.Count < 20) skippedNames.Add($"{Truncate(c.Name, 40) ?? serial} (seri {serial} đã dùng bởi thiết bị khác)");
                    continue;
                }
                var before = SnapshotDevice(existing);
                existing.Ma = serial;
                existing.GlpiId = c.Id;
                existing.GlpiType = loai;
                if (loai is "laptop" or "desktop" && existing.Loai is "laptop" or "desktop") existing.Loai = loai;
                else if (loai is "phone" or "pda" && existing.Loai is "phone" or "pda") existing.Loai = loai;
                ApplyGlpiAsset(existing, c);
                if (ApplyExtras(existing, loai, c.Id)) detailed++;
                var changes = DiffDevice(before, SnapshotDevice(existing));
                RecordDeviceChanges(db, existing.Id, userId, actorName, changes);
                if (changes.Count > 0)
                {
                    updated++;
                    pending.Add((db.Entry(existing), "updated", Truncate(c.Name, 40) ?? serial));
                }
                else unchanged++;
            }
            else if (existingBySerial.TryGetValue(serial, out var takenBy))
            {
                skipped++;
                if (skippedNames.Count < 20) skippedNames.Add($"{Truncate(c.Name, 40) ?? serial} (seri {serial} đã dùng bởi thiết bị #{takenBy.Id}, bỏ qua để tránh trùng)");
            }
            else
            {
                var newDevice = new Device { Ma = serial, Ten = serial, Loai = loai, Kho = kho, IsActive = true, LifecycleStatus = "old", GlpiId = c.Id, GlpiType = loai };
                ApplyGlpiAsset(newDevice, c);
                if (ApplyExtras(newDevice, loai, c.Id)) detailed++;
                db.Devices.Add(newDevice);
                created++;
                pending.Add((db.Entry(newDevice), "created", Truncate(c.Name, 40) ?? serial));
            }

            if (pending.Count >= batchSize)
            {
                job.Report("saving", processed, assets.Count);
                await FlushAsync();
            }
        }

        job.Report("saving", processed, assets.Count);
        await FlushAsync();

        var result = new { ok = true, total = assets.Count, computers = computers.Count, phones = phones.Count, phone_error = phoneError, tablets = tablets.Count, tablet_error = tabletError, monitors = monitors.Count, monitor_error = monitorError, printers = printers.Count, printer_error = printerError, created, updated, unchanged, skipped, skipped_names = skippedNames, duplicates, errors, error_names = errorNames, detailed, detail_warnings = detailReport.Warnings };
        job.Complete(result);
        await PersistGlpiSyncRunAsync(scopes, startedAt, actorName, true, result, null, logger);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "GLPI sync failed");
        var message = ex is InvalidOperationException or HttpRequestException ? ex.Message : "Lỗi không mong muốn khi đồng bộ GLPI, xem nhật ký máy chủ.";
        job.Fail(message);
        await PersistGlpiSyncRunAsync(scopes, startedAt, actorName, false, null, message, logger);
    }
}
static async Task PersistGlpiSyncRunAsync(IServiceScopeFactory scopes, DateTimeOffset startedAt, string? triggeredByName, bool ok, object? result, string? error, ILogger logger)
{
    try
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WareHubDbContext>();
        var resultJson = result is null ? null : JsonSerializer.Serialize(result);
        if (resultJson is { Length: > 16_000 }) resultJson = resultJson[..16_000];
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO glpi_sync_runs (started_at, finished_at, ok, triggered_by_name, result_json, error) VALUES ({0}, {1}, {2}, {3}, {4}, {5})",
            startedAt.UtcDateTime, DateTimeOffset.UtcNow.UtcDateTime, ok, (object?)triggeredByName ?? DBNull.Value, (object?)resultJson ?? DBNull.Value, (object?)error ?? DBNull.Value);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Không ghi được lịch sử đồng bộ GLPI");
    }
}
// Id các thiết bị đính kèm (attachments) và màn hình (monitors) lưu trong payload phiếu bàn giao.
static HashSet<int> HandoverExtraDeviceIds(string? payloadJson, int mainDeviceId)
{
    var ids = new HashSet<int>();
    if (ParseResultJson(payloadJson) is not JsonElement { ValueKind: JsonValueKind.Object } payload) return ids;
    foreach (var listName in (ReadOnlySpan<string>)["attachments", "monitors"])
        if (payload.TryGetProperty(listName, out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var entry in list.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var id) && id != mainDeviceId)
                    ids.Add(id);
    return ids;
}
static object? ParseResultJson(string? json)
{
    if (string.IsNullOrEmpty(json)) return null;
    try { return JsonSerializer.Deserialize<JsonElement>(json); }
    catch (JsonException) { return null; }
}
static IResult GlpiNotConfigured() => Results.BadRequest(new { error = "Chưa cấu hình kết nối GLPI. Thêm mục \"Glpi\" (BaseUrl, ClientId, ClientSecret, Username, Password) vào appsettings.Development.json." });
static async Task<IResult> GlpiProbeAsync<T>(GlpiClient glpi, Func<Task<T>> probe)
{
    if (!glpi.IsConfigured) return GlpiNotConfigured();
    try { return Results.Ok(await probe()); }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway); }
}
static async Task<(List<GlpiAsset> Items, string? Error)> TryFetchAsync(Func<Task<List<GlpiAsset>>> fetch, CancellationToken ct)
{
    try { return (await fetch(), null); }
    catch (InvalidOperationException ex) { return ([], ex.Message); }
    catch (HttpRequestException ex) { return ([], $"Không kết nối được tới GLPI: {ex.Message}"); }
    catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return ([], "Không kết nối được tới GLPI: hết thời gian chờ"); }
}
static string ComputerLoai(GlpiAsset asset) =>
    asset.Type?.Name is { } typeName && typeName.Contains("desktop", StringComparison.OrdinalIgnoreCase) ? "desktop" : "laptop";
static string PhoneLoai(GlpiAsset asset) =>
    asset.Type?.Name is { } typeName && typeName.Contains("pda", StringComparison.OrdinalIgnoreCase) ? "pda" : "phone";
static void ApplyGlpiAsset(Device device, GlpiAsset asset)
{
    if (Truncate(asset.Name, 150) is { } name) device.Ten = name;
    device.Model = Truncate(asset.Model?.Name, 150) ?? device.Model;
    device.Producer = Truncate(asset.Manufacturer?.Name, 100) ?? device.Producer;
    device.UserName = Truncate(asset.User?.Name, 100);
    device.PhongBan = Truncate(asset.Location?.Name, 100) ?? device.PhongBan;
    device.GhiChu = Truncate(asset.Comment, 500) ?? device.GhiChu;
}
static void ApplyPhoneDetails(Device device, GlpiPhoneDetails details)
{
    device.PhoneNumber = Truncate(details.PhoneNumber, 30) ?? device.PhoneNumber;
    device.SimSerial = Truncate(details.SimSerial, 50) ?? device.SimSerial;
}
static void ApplyDetails(Device device, GlpiComputerDetails details)
{
    device.Cpu = Truncate(details.Cpu, 100) ?? device.Cpu;
    device.Ram = Truncate(details.Ram, 100) ?? device.Ram;
    device.Storage = Truncate(details.Storage, 100) ?? device.Storage;
    device.IpAddress = Truncate(details.Ip, 45) ?? device.IpAddress;
    device.OsName = Truncate(details.Windows, 100) ?? device.OsName;
    device.OfficeName = Truncate(details.Office, 100) ?? device.OfficeName;
}
static List<(string Field, string? OldValue, string? NewValue)> DiffDevice(Dictionary<string, string?> before, Dictionary<string, string?> after) =>
    before.Where(entry => entry.Value != after[entry.Key]).Select(entry => (entry.Key, entry.Value, after[entry.Key])).ToList();
static void RecordDeviceChanges(WareHubDbContext db, int deviceId, int userId, string actorName, List<(string Field, string? OldValue, string? NewValue)> changes) =>
    db.DeviceHistory.AddRange(changes.Select(c => new DeviceHistory { DeviceId = deviceId, UserId = userId, ChangedByName = actorName, FieldName = c.Field, OldValue = ClipHistory(c.OldValue), NewValue = ClipHistory(c.NewValue) }));
static string? ClipHistory(string? value) => value is { Length: > 255 } ? value[..255] : value;
static (int Page, int Limit) ParsePaging(int? page, int? pageSize, int defaultSize) => (Math.Max(page ?? 1, 1), Math.Clamp(pageSize ?? defaultSize, 1, 100));
static int TotalPages(int total, int limit) => Math.Max((int)Math.Ceiling(total / (double)limit), 1);
// Quá giới hạn thì báo lỗi 413 (middleware trả "Dữ liệu gửi lên quá lớn"), không âm thầm lưu null làm mất nội dung phiếu.
static string? JsonPayload(JsonElement? data)
{
    if (data is not { ValueKind: JsonValueKind.Object } value) return null;
    var raw = value.GetRawText();
    return raw.Length <= 64_000 ? raw : throw new BadHttpRequestException("Payload quá lớn", StatusCodes.Status413PayloadTooLarge);
}
static string LoanStatus(DateTime? returnedAt, DateTime? dueAt, DateTime now) =>
    returnedAt != null ? "returned" : dueAt != null && dueAt < now ? "overdue" : "borrowed";
static string HandoverKind(string? loai) => loai is "phone" or "tablet" ? "mobile" : "computer";
static string SlipPrefix(DateOnly day) => $"{day.Year % 100:D2}{day.Month:D2}";
static Task<string> NextHandoverNoAsync(WareHubDbContext db, DateOnly day) => NextSlipNoAsync(db.Handovers.Select(x => x.No), day);
static Task<string> NextLoanNoAsync(WareHubDbContext db, DateOnly day) => NextSlipNoAsync(db.DeviceLoans.Select(x => x.No), day);
static async Task<string> NextSlipNoAsync(IQueryable<string> numbers, DateOnly day)
{
    var prefix = SlipPrefix(day);
    var nos = await numbers.Where(no => no.StartsWith(prefix)).ToListAsync();
    var maxSequence = 0;
    foreach (var no in nos)
        if (int.TryParse(no.AsSpan(prefix.Length), out var n) && n > maxSequence) maxSequence = n;
    return $"{prefix}{maxSequence + 1:D3}";
}
// Lưu phiếu mới: nếu người dùng tự nhập số thì dùng đúng số đó (trùng → 409);
// nếu không thì cấp số tự động YYMMnnn, đụng số do người khác vừa lưu cùng lúc thì thử số kế tiếp.
// addEntity thêm entity vào DbContext với số đã cho và trả về hàm đọc Id sau khi lưu.
static async Task<IResult> SaveWithSlipNoAsync(WareHubDbContext db, string? requestedNo, DateOnly day, Func<WareHubDbContext, DateOnly, Task<string>> nextNo, Func<string, Func<int>> addEntity)
{
    var customNo = Truncate(requestedNo, 12)?.Trim();
    if (!string.IsNullOrEmpty(customNo))
    {
        var getId = addEntity(customNo);
        try { await db.SaveChangesAsync(); return Results.Ok(new { no = customNo, id = getId() }); }
        catch (DbUpdateException) { return Results.Conflict(new { error = $"Số phiếu \"{customNo}\" đã tồn tại" }); }
    }
    var prefix = SlipPrefix(day);
    var sequence = int.Parse((await nextNo(db, day)).AsSpan(prefix.Length));
    for (var attempt = 0; attempt < 5; attempt++, sequence++)
    {
        var no = $"{prefix}{sequence:D3}";
        var getId = addEntity(no);
        try { await db.SaveChangesAsync(); return Results.Ok(new { no, id = getId() }); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); }
    }
    return Results.Conflict(new { error = "Không cấp được số phiếu, vui lòng thử lại" });
}
// Chữ ký lấy từ SignaturePad (canvas.toDataURL('image/png')). Chỉ nhận đúng dạng đó để chuỗi lạ
// (URL ngoài, javascript:, SVG chứa script…) không bao giờ được đưa vào <img src> khi in phiếu.
static string? SignatureError(string? signature, string missingMessage)
{
    const string prefix = "data:image/png;base64,";
    if (string.IsNullOrWhiteSpace(signature)) return missingMessage;
    if (signature.Length > 500_000) return "Ảnh chữ ký quá lớn";
    if (!signature.StartsWith(prefix, StringComparison.Ordinal)) return "Chữ ký không hợp lệ";
    var body = signature.AsSpan(prefix.Length);
    var buffer = new byte[body.Length];
    return Convert.TryFromBase64Chars(body, buffer, out _) ? null : "Chữ ký không hợp lệ";
}
static string LogSafe(string? value) => value is null ? "" : new string(value.Where(c => !char.IsControl(c)).Take(100).ToArray());
static string? ClampText(string? value, int max) => value is not null && value.Length > max ? value[..max] : value;
static string SessionStamp(User user) => Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{user.PasswordHash}|{user.Role}")))[..22];
static void AuditUserAction(ILogger logger, HttpContext context, string action, string target, string detail) =>
    logger.LogWarning("AUDIT {Actor} đã {Action} người dùng {Target} {Detail} (ip {Ip})", ((User)context.Items["CurrentUser"]!).Username, action, target, detail, context.Connection.RemoteIpAddress);
static object UserDto(User user) => new { user.Id, user.Username, user.FullName, user.Role, is_active = user.IsActive };
static bool VerifyPassword(User user, string password, IPasswordHasher<User> hasher)
{
    if (user.PasswordHash.StartsWith("$2", StringComparison.Ordinal))
        return BCrypt.Net.BCrypt.Verify(password, user.PasswordHash);
    return hasher.VerifyHashedPassword(user, user.PasswordHash, password) != PasswordVerificationResult.Failed;
}
static string CreateToken(User user, IConfiguration config)
{
    var claims = new List<Claim>
    {
        new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
        new(JwtRegisteredClaimNames.UniqueName, user.Username),
        new(ClaimTypes.Role, user.Role),
        new("full_name", user.FullName),
        new("stamp", SessionStamp(user)),
    };
    if (user.Role == "superadmin") claims.Add(new Claim(ClaimTypes.Role, "admin"));
    var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:Secret"]!));
    var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
    var expires = DateTime.UtcNow.AddHours(config.GetValue("Jwt:ExpiresInHours", 8));
    return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(JwtIssuer, JwtAudience, claims, expires: expires, signingCredentials: credentials));
}
static async Task InitializeDatabaseAsync(IServiceProvider services, IConfiguration configuration)
{
    await using var scope = services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<WareHubDbContext>();
    for (var attempt = 1; attempt <= 20; attempt++)
    {
        try
        {
            await EnsureSchemaAsync(db);
            await SeedDefaultAdminAsync(db, scope.ServiceProvider, configuration);
            return;
        }
        catch when (attempt < 20)
        {
            await Task.Delay(2000);
        }
    }
}
static async Task EnsureSchemaAsync(WareHubDbContext db)
{
    await db.Database.EnsureCreatedAsync();
    await EnsureDeviceColumnAsync(db, "producer");
    await EnsureDeviceColumnAsync(db, "ip_address");
    await EnsureDeviceColumnAsync(db, "os_name");
    await EnsureDeviceColumnAsync(db, "office_name");
    await EnsureDeviceColumnAsync(db, "phone_number");
    await EnsureDeviceColumnAsync(db, "sim_serial");
    await EnsureDeviceColumnAsync(db, "glpi_id");
    await EnsureDeviceColumnAsync(db, "glpi_type");
    await EnsureIndexAsync(db, "devices", "IX_devices_glpi_type_id", "`glpi_type`, `glpi_id`");
    if (!await ColumnExistsAsync(db, "users", "auth_source"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE users ADD COLUMN auth_source VARCHAR(10) NOT NULL DEFAULT 'local'");
    await EnsureIndexAsync(db, "devices", "IX_devices_Loai", "`Loai`");
    await EnsureIndexAsync(db, "devices", "IX_devices_LifecycleStatus", "`lifecycle_status`");
    await EnsureIndexAsync(db, "devices", "IX_devices_PhongBan", "`phong_ban`");
    await EnsureIndexAsync(db, "print_history", "IX_print_history_PrintedAt", "`printed_at`");
    await EnsureDeviceHistoryTableAsync(db);
    await EnsureApiKeyTableAsync(db);
    await EnsureHandoverTableAsync(db);
    await EnsureHandoverKindColumnAsync(db);
    await EnsureHistoryActorNameColumnsAsync(db);
    await EnsureIndexAsync(db, "handovers", "IX_handovers_CreatedAt", "`created_at`");
    await EnsureIndexAsync(db, "handovers", "IX_handovers_DeviceId", "`device_id`, `created_at`");
    await EnsureIndexAsync(db, "devices", "IX_devices_CreatedAt", "`created_at`");
    await EnsureDeviceLoanTableAsync(db);
    await EnsureIndexAsync(db, "device_loans", "IX_device_loans_CreatedAt", "`created_at`");
    await EnsureEmployeeCostCenterTableAsync(db);
    await EnsurePrintLabelOverrideTableAsync(db);
    await EnsureGlpiSyncRunsTableAsync(db);
    await db.Database.ExecuteSqlRawAsync("UPDATE devices SET is_active = 1 WHERE is_active = 0");
    await EnsureIndexDroppedAsync(db, "devices", "idx_devices_loai");
    await EnsureIndexDroppedAsync(db, "devices", "idx_devices_phong_ban");
    await EnsureIndexDroppedAsync(db, "devices", "IX_devices_IsActive");
}
static async Task SeedDefaultAdminAsync(WareHubDbContext db, IServiceProvider services, IConfiguration configuration)
{
    if (await db.Users.AnyAsync())
    {
        if (!await db.Users.AnyAsync(x => x.Role == "superadmin"))
        {
            var oldestAdmin = await db.Users.Where(x => x.Role == "admin").OrderBy(x => x.CreatedAt).FirstOrDefaultAsync();
            if (oldestAdmin is not null) { oldestAdmin.Role = "superadmin"; await db.SaveChangesAsync(); }
        }
        return;
    }
    var user = new User { Username = configuration["DefaultAdmin:User"] ?? "admin", FullName = configuration["DefaultAdmin:FullName"] ?? "Quản trị viên", Role = "superadmin" };
    var password = configuration["DefaultAdmin:Password"] ?? throw new InvalidOperationException("Thiếu DefaultAdmin:Password");
    if (PasswordPolicy.Validate(password, user.Username) is { } weak)
    {
        var message = $"DefaultAdmin:Password không đạt yêu cầu bảo mật ({weak}). Đặt mật khẩu mạnh hơn trong cấu hình.";
        if (services.GetRequiredService<IHostEnvironment>().IsProduction()) throw new InvalidOperationException(message);
        services.GetRequiredService<ILoggerFactory>().CreateLogger("Security").LogWarning("{Message}", message);
    }
    user.PasswordHash = services.GetRequiredService<IPasswordHasher<User>>().HashPassword(user, password);
    db.Users.Add(user);
    await db.SaveChangesAsync();
}
static async Task<bool> ColumnExistsAsync(WareHubDbContext db, string table, string column) =>
    await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS `Value` FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = {0} AND column_name = {1}", table, column).SingleAsync() > 0;
static async Task<bool> TableExistsAsync(WareHubDbContext db, string table) =>
    await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS `Value` FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = {0}", table).SingleAsync() > 0;
static async Task<bool> IndexExistsAsync(WareHubDbContext db, string table, string indexName) =>
    await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS `Value` FROM information_schema.statistics WHERE table_schema = DATABASE() AND table_name = {0} AND index_name = {1}", table, indexName).SingleAsync() > 0;
static async Task EnsureDeviceColumnAsync(WareHubDbContext db, string columnName)
{
    if (await ColumnExistsAsync(db, "devices", columnName)) return;
    var sql = columnName switch
    {
        "producer" => "ALTER TABLE devices ADD COLUMN producer VARCHAR(100) NULL",
        "ip_address" => "ALTER TABLE devices ADD COLUMN ip_address VARCHAR(45) NULL",
        "os_name" => "ALTER TABLE devices ADD COLUMN os_name VARCHAR(100) NULL",
        "office_name" => "ALTER TABLE devices ADD COLUMN office_name VARCHAR(100) NULL",
        "phone_number" => "ALTER TABLE devices ADD COLUMN phone_number VARCHAR(30) NULL",
        "sim_serial" => "ALTER TABLE devices ADD COLUMN sim_serial VARCHAR(50) NULL",
        "glpi_id" => "ALTER TABLE devices ADD COLUMN glpi_id INT NULL",
        "glpi_type" => "ALTER TABLE devices ADD COLUMN glpi_type VARCHAR(20) NULL",
        _ => throw new InvalidOperationException("Cột thiết bị không hợp lệ"),
    };
    await db.Database.ExecuteSqlRawAsync(sql);
}
#pragma warning disable EF1002
static async Task EnsureIndexAsync(WareHubDbContext db, string table, string indexName, string columnExpression)
{
    if (!await IndexExistsAsync(db, table, indexName))
        await db.Database.ExecuteSqlRawAsync($"CREATE INDEX `{indexName}` ON `{table}` ({columnExpression})");
}
static async Task EnsureIndexDroppedAsync(WareHubDbContext db, string table, string indexName)
{
    if (await IndexExistsAsync(db, table, indexName))
        await db.Database.ExecuteSqlRawAsync($"DROP INDEX `{indexName}` ON `{table}`");
}
#pragma warning disable EF1002
static async Task DropForeignKeysOnColumnAsync(WareHubDbContext db, string table, string column)
{
    var names = await db.Database.SqlQueryRaw<string>(
        "SELECT CONSTRAINT_NAME AS `Value` FROM information_schema.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = {0} AND COLUMN_NAME = {1} AND REFERENCED_TABLE_NAME IS NOT NULL",
        table, column).ToListAsync();
    foreach (var name in names.Where(n => System.Text.RegularExpressions.Regex.IsMatch(n, "^[A-Za-z0-9_]+$")))
        await db.Database.ExecuteSqlRawAsync($"ALTER TABLE `{table}` DROP FOREIGN KEY `{name}`");
}
#pragma warning restore EF1002
static async Task EnsureHandoverTableAsync(WareHubDbContext db)
{
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS handovers (
            Id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
            `no` VARCHAR(12) NOT NULL,
            kind VARCHAR(10) NOT NULL DEFAULT 'computer',
            device_id INT NULL,
            device_ma VARCHAR(50) NULL,
            full_name VARCHAR(100) NULL,
            payload LONGTEXT NULL,
            user_id INT NOT NULL,
            created_by_name VARCHAR(100) NULL,
            created_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
            UNIQUE INDEX IX_handovers_no_kind (`no`, `kind`)
        )
        """);
    if (!await ColumnExistsAsync(db, "handovers", "payload"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE handovers ADD COLUMN payload LONGTEXT NULL AFTER full_name");
}
static async Task EnsureDeviceLoanTableAsync(WareHubDbContext db)
{
    if (!await TableExistsAsync(db, "device_loans"))
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE device_loans (
                Id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
                `no` VARCHAR(12) NOT NULL,
                borrower_name VARCHAR(100) NOT NULL,
                department VARCHAR(100) NULL,
                employee_id VARCHAR(50) NULL,
                cost_center VARCHAR(50) NULL,
                borrowed_at DATETIME NOT NULL,
                due_at DATETIME NULL,
                returned_at DATETIME NULL,
                return_signature LONGTEXT NULL,
                payload LONGTEXT NULL,
                signature LONGTEXT NULL,
                user_id INT NOT NULL,
                created_by_name VARCHAR(100) NULL,
                created_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
                UNIQUE INDEX IX_device_loans_no (`no`)
            )
            """);
        return;
    }
    if (!await ColumnExistsAsync(db, "device_loans", "employee_id"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE device_loans ADD COLUMN employee_id VARCHAR(50) NULL AFTER department");
    if (!await ColumnExistsAsync(db, "device_loans", "cost_center"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE device_loans ADD COLUMN cost_center VARCHAR(50) NULL AFTER employee_id");
    if (!await ColumnExistsAsync(db, "device_loans", "return_signature"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE device_loans ADD COLUMN return_signature LONGTEXT NULL AFTER returned_at");
}
static async Task EnsureEmployeeCostCenterTableAsync(WareHubDbContext db)
{
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS employee_cost_centers (
            Id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
            employee_id VARCHAR(50) NOT NULL,
            full_name VARCHAR(100) NULL,
            cost_center VARCHAR(50) NOT NULL,
            imported_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
            UNIQUE INDEX IX_employee_cost_centers_employee_id (`employee_id`)
        )
        """);
}
static async Task UpsertPrintLabelOverridesAsync(WareHubDbContext db, Dictionary<string, string?> overrides)
{
    var now = DateTime.Now;
    var keys = overrides.Keys.ToList();
    var strategy = db.Database.CreateExecutionStrategy();
    await strategy.ExecuteAsync(async () =>
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var existing = await db.PrintLabelOverrides.Where(x => keys.Contains(x.LabelKey)).ToDictionaryAsync(x => x.LabelKey);
        foreach (var (key, value) in overrides)
        {
            if (string.IsNullOrEmpty(value))
            {
                if (existing.TryGetValue(key, out var toRemove)) db.PrintLabelOverrides.Remove(toRemove);
                continue;
            }
            if (existing.TryGetValue(key, out var row)) row.Value = value;
            else db.PrintLabelOverrides.Add(new PrintLabelOverride { LabelKey = key, Value = value, UpdatedAt = now });
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    });
}
static async Task EnsurePrintLabelOverrideTableAsync(WareHubDbContext db)
{
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS print_label_overrides (
            label_key VARCHAR(100) NOT NULL PRIMARY KEY,
            value TEXT NOT NULL,
            updated_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6)
        )
        """);
}
static async Task EnsureGlpiSyncRunsTableAsync(WareHubDbContext db)
{
    if (await TableExistsAsync(db, "glpi_sync_runs")) return;
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE glpi_sync_runs (
            Id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
            started_at DATETIME(6) NOT NULL,
            finished_at DATETIME(6) NULL,
            ok TINYINT(1) NOT NULL DEFAULT 0,
            triggered_by_name VARCHAR(100) NULL,
            result_json TEXT NULL,
            error VARCHAR(1000) NULL,
            INDEX IX_glpi_sync_runs_StartedAt (started_at)
        )
        """);
}
static async Task EnsureHandoverKindColumnAsync(WareHubDbContext db)
{
    if (!await ColumnExistsAsync(db, "handovers", "kind"))
    {
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE handovers ADD COLUMN kind VARCHAR(10) NOT NULL DEFAULT 'computer'");
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE handovers h
            LEFT JOIN devices d ON d.Id = h.device_id
            SET h.kind = 'mobile'
            WHERE d.Loai IN ('phone','tablet') OR (d.Id IS NULL AND h.payload LIKE '%"kind":"phone"%')
            """);
    }
    await EnsureIndexDroppedAsync(db, "handovers", "IX_handovers_no");
    if (!await IndexExistsAsync(db, "handovers", "IX_handovers_no_kind"))
        await db.Database.ExecuteSqlRawAsync("CREATE UNIQUE INDEX IX_handovers_no_kind ON handovers (`no`, `kind`)");
}
static async Task EnsureDeviceHistoryTableAsync(WareHubDbContext db)
{
    if (await TableExistsAsync(db, "device_history")) return;
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE device_history (
            Id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
            device_id INT NOT NULL,
            user_id INT NOT NULL,
            changed_by_name VARCHAR(100) NOT NULL DEFAULT '',
            field_name VARCHAR(30) NOT NULL,
            old_value VARCHAR(255) NULL,
            new_value VARCHAR(255) NULL,
            changed_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
            INDEX IX_device_history_ChangedAt (changed_at),
            INDEX IX_device_history_DeviceId (device_id),
            CONSTRAINT FK_device_history_devices FOREIGN KEY (device_id) REFERENCES devices (Id) ON DELETE CASCADE
        )
        """);
}
static async Task EnsureHistoryActorNameColumnsAsync(WareHubDbContext db)
{
    await DropForeignKeysOnColumnAsync(db, "print_history", "user_id");
    await DropForeignKeysOnColumnAsync(db, "device_history", "user_id");

    if (!await ColumnExistsAsync(db, "print_history", "printed_by_name"))
    {
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE print_history ADD COLUMN printed_by_name VARCHAR(100) NOT NULL DEFAULT ''");
        await db.Database.ExecuteSqlRawAsync("UPDATE print_history h JOIN users u ON u.Id = h.user_id SET h.printed_by_name = u.full_name WHERE h.printed_by_name = ''");
    }
    if (!await ColumnExistsAsync(db, "device_history", "changed_by_name"))
    {
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE device_history ADD COLUMN changed_by_name VARCHAR(100) NOT NULL DEFAULT ''");
        await db.Database.ExecuteSqlRawAsync("UPDATE device_history h JOIN users u ON u.Id = h.user_id SET h.changed_by_name = u.full_name WHERE h.changed_by_name = ''");
    }
    if (!await ColumnExistsAsync(db, "handovers", "created_by_name"))
    {
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE handovers ADD COLUMN created_by_name VARCHAR(100) NULL");
        await db.Database.ExecuteSqlRawAsync("UPDATE handovers h JOIN users u ON u.Id = h.user_id SET h.created_by_name = u.full_name WHERE h.created_by_name IS NULL");
    }
    if (!await ColumnExistsAsync(db, "handovers", "glpi_synced_no"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE handovers ADD COLUMN glpi_synced_no VARCHAR(12) NULL, ADD COLUMN glpi_synced_at DATETIME NULL");
}
static async Task EnsureApiKeyTableAsync(WareHubDbContext db)
{
    if (await TableExistsAsync(db, "api_keys")) return;
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE api_keys (
            Id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
            name VARCHAR(100) NOT NULL,
            key_hash CHAR(64) NOT NULL,
            scopes VARCHAR(200) NOT NULL,
            created_by_name VARCHAR(100) NULL,
            created_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
            last_used_at DATETIME(6) NULL,
            UNIQUE INDEX IX_api_keys_KeyHash (key_hash)
        )
        """);
}
static class ApiKeyScope
{
    public static readonly Dictionary<string, (string PathPrefix, string[] Methods)> Definitions = new()
    {
        ["qr"] = ("/api/qr", ["GET"]),
        ["handovers"] = ("/api/handovers", ["GET"]),
    };
}
sealed record GlpiSyncRunRow(int Id, DateTime StartedAt, DateTime? FinishedAt, bool Ok, string? TriggeredByName, string? ResultJson, string? Error);

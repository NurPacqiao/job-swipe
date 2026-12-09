using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.RateLimiting;
using JobSwipe.Api;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// All secrets come from environment variables on Render (see README): never from files in the repo.
var connectionString = ToNpgsql(config.GetConnectionString("Db") ?? throw new InvalidOperationException("ConnectionStrings__Db is not set."));
var settings = new AppSettings(
    GoogleClientId: config["Google:ClientId"] ?? throw new InvalidOperationException("Google__ClientId is not set."),
    AllowedEmail: config["Auth:AllowedEmail"] ?? throw new InvalidOperationException("Auth__AllowedEmail is not set."),
    MachineKeyHash: SHA256.HashData(Encoding.UTF8.GetBytes(
        config["Machine:Key"] is { Length: >= 32 } key ? key : throw new InvalidOperationException("Machine__Key must be set (32+ characters)."))));

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(settings);
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins((config["Cors:Origins"] ?? "https://nurpacqiao.github.io").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
    .WithHeaders("Authorization", "Content-Type", "X-Requested-With")
    .WithMethods("GET", "POST", "PUT")));
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddFixedWindowLimiter("signin", w => { w.PermitLimit = 10; w.Window = TimeSpan.FromMinutes(1); w.QueueLimit = 0; });
});
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 64 * 1024 * 1024);   // jobs.db; CVs are capped at 10 MB

var app = builder.Build();
await Db.InitAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.UseCors();
app.UseRateLimiter();
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});
app.UseMiddleware<AuthMiddleware>();

app.MapGet("/api/health", () => Results.Ok(new { ok = true }));
UserApi.Map(app);
MachineApi.Map(app);

app.Run();

// Neon shows its connection string as a postgresql://user:pass@host/db link; Npgsql wants Host=…;Database=… .
// Either form works here. A link always gets SSL Mode=VerifyFull (encrypted, certificate checked).
static string ToNpgsql(string value)
{
    if (!value.StartsWith("postgres://") && !value.StartsWith("postgresql://")) return value;
    var uri = new Uri(value);
    var user = uri.UserInfo.Split(':', 2);
    return new NpgsqlConnectionStringBuilder
    {
        Host = uri.Host,
        Port = uri.Port > 0 ? uri.Port : 5432,
        Database = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/')),
        Username = Uri.UnescapeDataString(user[0]),
        Password = user.Length > 1 ? Uri.UnescapeDataString(user[1]) : null,
        SslMode = SslMode.VerifyFull,
    }.ConnectionString;
}

public sealed record AppSettings(string GoogleClientId, string AllowedEmail, byte[] MachineKeyHash);

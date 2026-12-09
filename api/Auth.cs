using System.Security.Cryptography;
using System.Text;
using Google.Apis.Auth;
using Npgsql;

namespace JobSwipe.Api;

/// <summary>
/// Two kinds of callers:
///   /api/machine/*  – your Mac, with the header X-Machine-Key (a long random secret only the Mac and Render know)
///   everything else – the app, with "Authorization: Bearer &lt;session token&gt;" from Google sign-in
/// Only /api/health and /api/auth/google are open.
/// </summary>
public sealed class AuthMiddleware(RequestDelegate next, NpgsqlDataSource db, AppSettings settings)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "";
        if (!path.StartsWith("/api/") || path is "/api/health" or "/api/auth/google" || HttpMethods.IsOptions(ctx.Request.Method))
        {
            await next(ctx);
            return;
        }

        if (path.StartsWith("/api/machine/"))
        {
            var given = SHA256.HashData(Encoding.UTF8.GetBytes(ctx.Request.Headers["X-Machine-Key"].ToString()));
            if (!CryptographicOperations.FixedTimeEquals(given, settings.MachineKeyHash))
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            await next(ctx);
            return;
        }

        var header = ctx.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..].Trim() : "";
        var email = token == "" ? null : await db.ScalarAsync<string>(
            "SELECT email FROM sessions WHERE token_hash = @h AND expires > now()", ("h", Sessions.Hash(token)));
        if (email is null)
        {
            ctx.Response.StatusCode = 401;
            return;
        }
        await next(ctx);
    }
}

public static class Sessions
{
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Checks Google's ID token (signature, audience = our client id, verified email = you), then opens a 90-day session.</summary>
    public static async Task<IResult> SignInAsync(string? credential, NpgsqlDataSource db, AppSettings settings)
    {
        GoogleJsonWebSignature.Payload payload;
        try
        {
            payload = await GoogleJsonWebSignature.ValidateAsync(credential ?? "",
                new GoogleJsonWebSignature.ValidationSettings { Audience = [settings.GoogleClientId] });
        }
        catch (InvalidJwtException) { return Results.Json(new { error = "Google sign-in failed." }, statusCode: 401); }

        if (!payload.EmailVerified || !string.Equals(payload.Email, settings.AllowedEmail, StringComparison.OrdinalIgnoreCase))
            return Results.Json(new { error = "This is a private app, and that account isn't allowed." }, statusCode: 403);

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await db.ExecAsync("DELETE FROM sessions WHERE expires < now()");
        await db.ExecAsync("INSERT INTO sessions (token_hash, email, expires) VALUES (@h, @e, now() + interval '90 days')",
            ("h", Hash(token)), ("e", payload.Email));
        return Results.Ok(new { token });
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

namespace JobSwipe.Api;

/// <summary>What the phone app calls (signed in with Google). Postgres builds most JSON answers itself.</summary>
public static class UserApi
{
    public const long MaxCvBytes = 10 * 1024 * 1024;

    // "today" means today in Poland, not on the server's UTC clock
    private const string TodayStart = "(date_trunc('day', now() AT TIME ZONE 'Europe/Warsaw') AT TIME ZONE 'Europe/Warsaw')";

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/auth/google", (SignInBody body, NpgsqlDataSource db, AppSettings s) => Sessions.SignInAsync(body.Credential, db, s))
            .RequireRateLimiting("signin");

        app.MapPost("/api/auth/logout", async (HttpContext ctx, NpgsqlDataSource db) =>
        {
            var token = ctx.Request.Headers.Authorization.ToString().Replace("Bearer ", "").Trim();
            await db.ExecAsync("DELETE FROM sessions WHERE token_hash = @h", ("h", Sessions.Hash(token)));
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/me", async (NpgsqlDataSource db) =>
        {
            var json = await db.ScalarAsync<string>($"""
                SELECT json_build_object(
                    'mac',          (SELECT json_build_object('state', value::json->>'state', 'seen', updated_at) FROM kv WHERE key = 'mac'),
                    'search',       (SELECT json_build_object('summary', value::json->>'summary', 'ok', (value::json->>'ok')::bool, 'at', updated_at) FROM kv WHERE key = 'search'),
                    'queued',       count(*) FILTER (WHERE status = 'Queued'),
                    'waiting',      count(*) FILTER (WHERE status IN ('Approved', 'Applying')),
                    'needsYou',     count(*) FILTER (WHERE status = 'NeedsYou'),
                    'appliedToday', count(*) FILTER (WHERE status = 'Applied' AND status_at >= {TodayStart})
                )::text FROM jobs
                """);
            var node = JsonNode.Parse(json!)!.AsObject();
            node["name"] = ProfileName(await db.GetKvAsync("profile"));
            return Results.Text(node.ToJsonString(), "application/json");
        });

        app.MapGet("/api/cards", async (NpgsqlDataSource db) => Results.Text(await db.ScalarAsync<string>("""
            SELECT coalesce(json_agg(card || jsonb_build_object('id', id, 'score', score) ORDER BY score DESC NULLS LAST, id DESC), '[]')::text
            FROM jobs WHERE status = 'Queued'
            """), "application/json"));

        app.MapPost("/api/sync", async (SyncBody body, NpgsqlDataSource db) =>
        {
            var results = new List<object>();
            foreach (var a in body.Actions ?? [])
            {
                var (status, note) = a.Action switch
                {
                    "apply" => ("Approved", "swiped right"),
                    "skip" => ("Skipped", "swiped left"),
                    _ => (null, null),
                };
                if (status is null) { results.Add(new { a.Id, a.Action, result = "unknown action" }); continue; }
                var changed = await db.ExecAsync("""
                    UPDATE jobs SET status = @s, status_note = @n, status_at = now(), user_changed_at = clock_timestamp()
                    WHERE id = @id AND status = 'Queued'
                    """, ("s", status), ("n", note), ("id", a.Id));
                results.Add(new { a.Id, a.Action, result = changed == 1 ? status.ToLowerInvariant() : "already handled" });
            }
            return Results.Ok(new { results });
        });

        app.MapGet("/api/activity", async (NpgsqlDataSource db) => Results.Text(await db.ScalarAsync<string>("""
            SELECT json_build_object(
                'mac', (SELECT json_build_object('state', value::json->>'state', 'seen', updated_at) FROM kv WHERE key = 'mac'),
                'needsYou', (SELECT coalesce(json_agg(r), '[]') FROM (
                    SELECT id, card->>'title' AS title, card->>'company' AS company, card->>'url' AS url, status,
                           status_at AS at, status_note AS note, report, answers
                    FROM jobs WHERE status = 'NeedsYou' ORDER BY status_at DESC LIMIT 50) r),
                'inProgress', (SELECT coalesce(json_agg(r), '[]') FROM (
                    SELECT id, card->>'title' AS title, card->>'company' AS company, card->>'url' AS url, status, status_at AS at
                    FROM jobs WHERE status IN ('Applying', 'Approved') ORDER BY status = 'Applying' DESC, status_at) r),
                'applied', (SELECT coalesce(json_agg(r), '[]') FROM (
                    SELECT id, card->>'title' AS title, card->>'company' AS company, card->>'url' AS url, status,
                           status_at AS at, status_note AS note, report
                    FROM jobs WHERE status = 'Applied' ORDER BY status_at DESC LIMIT 40) r)
            )::text
            """), "application/json"));

        app.MapPost("/api/jobs/{id:long}/answers", async (long id, AnswersBody body, NpgsqlDataSource db) =>
        {
            var answers = new JsonObject();
            foreach (var (q, a) in body.Answers ?? [])
                if (!string.IsNullOrWhiteSpace(q) && !string.IsNullOrWhiteSpace(a)) answers[q.Trim()] = a.Trim();
            if (answers.Count == 0) return Results.BadRequest(new { error = "No answers." });
            var changed = await db.ExecAsync("""
                UPDATE jobs SET answers = coalesce(answers, '{}'::jsonb) || @a, status = 'Approved', status_note = 'retry with your answers',
                                status_at = now(), user_changed_at = clock_timestamp()
                WHERE id = @id AND status = 'NeedsYou'
                """, ("a", new Jsonb(answers.ToJsonString())), ("id", id));
            return changed == 1 ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = "It isn't waiting for answers any more." });
        });

        app.MapPost("/api/jobs/{id:long}/resolve", async (long id, ResolveBody body, NpgsqlDataSource db) =>
        {
            // action → (new status, note, which statuses it may come from)
            (string Status, string Note, string[] From)? rule = body.Action switch
            {
                "applied" => ("Applied", "you applied yourself", ["NeedsYou", "Approved", "Queued"]),
                "skip" => ("Skipped", "gave up / cancelled in the app", ["NeedsYou", "Approved"]),
                "retry" => ("Approved", "retry", ["NeedsYou"]),
                "queue" => ("Queued", "cancelled: back to the cards", ["Approved", "NeedsYou"]),
                _ => null,
            };
            if (rule is null) return Results.BadRequest(new { error = "Unknown action." });
            var changed = await db.ExecAsync("""
                UPDATE jobs SET status = @s, status_note = @n, status_at = now(), user_changed_at = clock_timestamp()
                WHERE id = @id AND status = ANY(@from)
                """, ("s", rule.Value.Status), ("n", rule.Value.Note), ("id", id), ("from", rule.Value.From));
            return changed == 1 ? Results.Ok(new { ok = true })
                : Results.BadRequest(new { error = "Not possible right now (it may be applying at this moment)." });
        });

        // ---------- profile + CVs ----------

        app.MapGet("/api/profile", async (NpgsqlDataSource db) => Results.Ok(new { text = await db.GetKvAsync("profile") ?? "" }));

        app.MapPut("/api/profile", async (ProfileBody body, NpgsqlDataSource db) =>
        {
            var text = body.Text ?? "";
            if (ValidateProfile(text) is { } error) return Results.BadRequest(new { error });
            await db.SetKvAsync("profile", text);
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/cvs", async (NpgsqlDataSource db) =>
        {
            var keys = ProfileCvKeys(await db.GetKvAsync("profile"));
            var rows = new Dictionary<string, (long Size, DateTime Updated)>();
            await using (var cmd = db.Cmd("SELECT key, length(content), updated_at FROM cvs"))
            await using (var r = await cmd.ExecuteReaderAsync())
                while (await r.ReadAsync()) rows[r.GetString(0)] = (r.GetInt32(1), r.GetDateTime(2));
            return Results.Ok(keys.Union(rows.Keys).Select(k => new
            {
                key = k,
                exists = rows.ContainsKey(k),
                size = rows.TryGetValue(k, out var v) ? v.Size : 0,
                modified = rows.TryGetValue(k, out var w) ? w.Updated : (DateTime?)null,
            }));
        });

        app.MapGet("/api/cvs/{key}", async (string key, NpgsqlDataSource db) =>
        {
            var bytes = await db.ScalarAsync<byte[]>("SELECT content FROM cvs WHERE key = @k", ("k", key));
            return bytes is null ? Results.NotFound() : Results.File(bytes, "application/pdf", $"cv-{key}.pdf");
        });

        app.MapPost("/api/cvs/{key}", async (string key, HttpRequest req, NpgsqlDataSource db) =>
        {
            if (!ProfileCvKeys(await db.GetKvAsync("profile")).Contains(key))
                return Results.BadRequest(new { error = "Unknown CV. Add it to \"cvs\" in your profile first." });
            if (!req.HasFormContentType) return Results.BadRequest(new { error = "Send the PDF as a file." });
            var file = (await req.ReadFormAsync()).Files.FirstOrDefault();
            if (file is null || file.Length == 0) return Results.BadRequest(new { error = "No file." });
            if (file.Length > MaxCvBytes) return Results.BadRequest(new { error = "Max 10 MB." });
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            return await SaveCvAsync(db, key, ms.ToArray()) ?? Results.Ok(new { ok = true });
        });
    }

    /// <summary>Returns an error result, or null when saved.</summary>
    public static async Task<IResult?> SaveCvAsync(NpgsqlDataSource db, string key, byte[] bytes)
    {
        if (bytes.Length < 5 || bytes[0] != '%' || bytes[1] != 'P' || bytes[2] != 'D' || bytes[3] != 'F' || bytes[4] != '-')
            return Results.BadRequest(new { error = "That isn't a PDF." });
        await db.ExecAsync("""
            INSERT INTO cvs (key, content, sha256, updated_at) VALUES (@k, @c, @h, now())
            ON CONFLICT (key) DO UPDATE SET content = EXCLUDED.content, sha256 = EXCLUDED.sha256, updated_at = now()
            """, ("k", key), ("c", bytes), ("h", Convert.ToHexString(SHA256.HashData(bytes))));
        return null;
    }

    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static string? ValidateProfile(string text)
    {
        try { return JsonNode.Parse(text, documentOptions: Lenient) is JsonObject ? null : "The profile must be a JSON object { … }."; }
        catch (JsonException ex) { return "Not valid JSON: " + ex.Message; }
    }

    private static string ProfileName(string? profile)
    {
        try { return profile is null ? "" : JsonNode.Parse(profile, documentOptions: Lenient)?["fullName"]?.GetValue<string>() ?? ""; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return ""; }
    }

    public static HashSet<string> ProfileCvKeys(string? profile)
    {
        try
        {
            return profile is not null && JsonNode.Parse(profile, documentOptions: Lenient)?["cvs"] is JsonObject cvs
                ? cvs.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];
        }
        catch (JsonException) { return []; }
    }

    public sealed record SignInBody(string? Credential);
    public sealed record SwipeAction(long Id, string Action);
    public sealed record SyncBody(List<SwipeAction>? Actions);
    public sealed record AnswersBody(Dictionary<string, string>? Answers);
    public sealed record ResolveBody(string Action);
    public sealed record ProfileBody(string? Text);
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;

namespace JobSwipe.Api;

/// <summary>
/// What your Mac calls (header X-Machine-Key). The Mac finds and scores jobs, sends them up as cards,
/// picks up your swipes, claims a job right before applying (so a cancel in the app can't be missed),
/// and reports what happened.
/// </summary>
public static class MachineApi
{
    private static readonly string[] SeedStatuses = ["Queued", "Approved", "NeedsYou", "Applied"];
    private static readonly string[] ReportStatuses = ["Applied", "NeedsYou", "Approved"];
    private static readonly string[] AllowedFiles = ["jobs.db", "notes.json"];

    public static void Map(WebApplication app)
    {
        var m = app.MapGroup("/api/machine");

        m.MapPost("/heartbeat", async (Heartbeat body, NpgsqlDataSource db) =>
        {
            await db.SetKvAsync("mac", new JsonObject { ["state"] = body.State ?? "", ["current"] = body.Current }.ToJsonString());
            return Results.Ok(new { ok = true });
        });

        m.MapPost("/cards", async (CardsBody body, NpgsqlDataSource db) =>
        {
            foreach (var j in body.Jobs ?? [])
            {
                if (j.Card is null) continue;
                // New card: takes the Mac's status. Existing card: only its content is refreshed, never your decision.
                await db.ExecAsync("""
                    INSERT INTO jobs (id, card, score, status, status_note) VALUES (@id, @card, @score, @status, @note)
                    ON CONFLICT (id) DO UPDATE SET card = EXCLUDED.card, score = EXCLUDED.score
                    """,
                    ("id", j.Id), ("card", new Jsonb(j.Card.ToJsonString())), ("score", j.Score),
                    ("status", SeedStatuses.Contains(j.Status) ? j.Status : "Queued"), ("note", j.Note));
            }
            var gone = 0;
            if (body.QueuedIds is { } ids)
                // Cards the Mac no longer has in its queue (expired, applied from the terminal...) disappear from the app.
                // Not ones you touched in the last 10 minutes: the Mac may not have picked that change up yet.
                gone = await db.ExecAsync("""
                    UPDATE jobs SET status = 'Gone', status_at = now()
                    WHERE status = 'Queued' AND NOT (id = ANY(@ids))
                      AND (user_changed_at IS NULL OR user_changed_at < now() - interval '10 minutes')
                    """, ("ids", ids.ToArray()));
            return Results.Ok(new { ok = true, gone });
        });

        // all=false: your swipes / cancels / answers (for the Mac). all=true: every status change (for the cloud search's memory).
        m.MapGet("/changes", async (DateTime? since, bool? all, NpgsqlDataSource db) =>
        {
            var list = new List<object>();
            DateTime? cursor = since;
            var col = all == true ? "status_at" : "user_changed_at";
            await using (var cmd = db.Cmd($"""
                SELECT id, status, answers::text, {col} FROM jobs
                WHERE {col} IS NOT NULL AND (@since::timestamptz IS NULL OR {col} > @since)
                ORDER BY {col}
                """, ("since", since is null ? null : DateTime.SpecifyKind(since.Value, DateTimeKind.Utc))))
            await using (var r = await cmd.ExecuteReaderAsync())
                while (await r.ReadAsync())
                {
                    var at = r.GetDateTime(3);
                    list.Add(new { id = r.GetInt64(0), status = r.GetString(1), answers = r.IsDBNull(2) ? null : JsonNode.Parse(r.GetString(2)), at });
                    cursor = at;
                }
            return Results.Ok(new { changes = list, cursor });
        });

        m.MapPost("/claim/{id:long}", async (long id, NpgsqlDataSource db) =>
        {
            await using var cmd = db.Cmd("""
                UPDATE jobs SET status = 'Applying', status_note = 'your Mac is applying', status_at = now()
                WHERE id = @id AND status = 'Approved' RETURNING coalesce(answers::text, '{}')
                """, ("id", id));
            var answers = await cmd.ExecuteScalarAsync() as string;
            if (answers is not null) return Results.Ok(new { ok = true, answers = JsonNode.Parse(answers) });
            var status = await db.ScalarAsync<string>("SELECT status FROM jobs WHERE id = @id", ("id", id));
            return Results.Ok(new { ok = false, status });
        });

        m.MapPost("/report/{id:long}", async (long id, ReportBody body, NpgsqlDataSource db) =>
        {
            if (!ReportStatuses.Contains(body.Status)) return Results.BadRequest(new { error = "Bad status." });
            var changed = await db.ExecAsync("""
                UPDATE jobs SET status = @s, status_note = @n, report = coalesce(@r, report), status_at = now()
                WHERE id = @id AND status IN ('Applying', 'Approved', 'NeedsYou')
                """, ("s", body.Status), ("n", body.Note), ("r", body.Report is null ? null : new Jsonb(body.Report.ToJsonString())), ("id", id));
            return Results.Ok(new { ok = changed == 1 });
        });

        // One card with everything (the Mac needs it to apply to a job the cloud search found).
        m.MapGet("/jobs/{id:long}", async (long id, NpgsqlDataSource db) =>
        {
            var json = await db.ScalarAsync<string>("""
                SELECT json_build_object('id', id, 'status', status, 'score', score, 'card', card)::text FROM jobs WHERE id = @id
                """, ("id", id));
            return json is null ? Results.NotFound() : Results.Text(json, "application/json");
        });

        // The cloud job search: what it last did, shown in the app.
        m.MapPost("/search-status", async (SearchStatus body, NpgsqlDataSource db) =>
        {
            await db.SetKvAsync("search", new JsonObject { ["summary"] = body.Summary ?? "", ["ok"] = body.Ok }.ToJsonString());
            return Results.Ok(new { ok = true });
        });

        // Small files the cloud job search keeps between runs.
        m.MapGet("/files/{name}", async (string name, NpgsqlDataSource db) =>
        {
            if (!AllowedFiles.Contains(name)) return Results.NotFound();
            var bytes = await db.ScalarAsync<byte[]>("SELECT content FROM files WHERE name = @n", ("n", name));
            return bytes is null ? Results.NotFound() : Results.File(bytes, "application/octet-stream");
        });

        m.MapPut("/files/{name}", async (string name, HttpRequest req, NpgsqlDataSource db) =>
        {
            if (!AllowedFiles.Contains(name)) return Results.BadRequest(new { error = "Unknown file." });
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms);
            if (ms.Length == 0) return Results.BadRequest(new { error = "Empty file." });
            await db.ExecAsync("""
                INSERT INTO files (name, content, updated_at) VALUES (@n, @c, now())
                ON CONFLICT (name) DO UPDATE SET content = EXCLUDED.content, updated_at = now()
                """, ("n", name), ("c", ms.ToArray()));
            return Results.Ok(new { ok = true, size = ms.Length });
        });

        // ---------- profile + CVs (the Mac keeps its copies in sync; SHA-256 tells who changed what) ----------

        m.MapGet("/profile", async (NpgsqlDataSource db) =>
        {
            var text = await db.GetKvAsync("profile");
            return Results.Ok(new { text, sha256 = text is null ? null : Sha(Encoding.UTF8.GetBytes(text)) });
        });

        m.MapPut("/profile", async (UserApi.ProfileBody body, NpgsqlDataSource db) =>
        {
            var text = body.Text ?? "";
            if (UserApi.ValidateProfile(text) is { } error) return Results.BadRequest(new { error });
            await db.SetKvAsync("profile", text);
            return Results.Ok(new { ok = true });
        });

        m.MapGet("/cvs", async (NpgsqlDataSource db) =>
        {
            var list = new List<object>();
            await using var cmd = db.Cmd("SELECT key, sha256 FROM cvs");
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) list.Add(new { key = r.GetString(0), sha256 = r.GetString(1) });
            return Results.Ok(list);
        });

        m.MapGet("/cvs/{key}", async (string key, NpgsqlDataSource db) =>
        {
            var bytes = await db.ScalarAsync<byte[]>("SELECT content FROM cvs WHERE key = @k", ("k", key));
            return bytes is null ? Results.NotFound() : Results.File(bytes, "application/pdf");
        });

        m.MapPut("/cvs/{key}", async (string key, HttpRequest req, NpgsqlDataSource db) =>
        {
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms);
            if (ms.Length > UserApi.MaxCvBytes) return Results.BadRequest(new { error = "Max 10 MB." });
            return await UserApi.SaveCvAsync(db, key, ms.ToArray()) ?? Results.Ok(new { ok = true });
        });
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public sealed record Heartbeat(string? State, long? Current);
    public sealed record CardIn(long Id, string Status, int? Score, string? Note, JsonObject? Card);
    public sealed record CardsBody(List<CardIn>? Jobs, List<long>? QueuedIds);
    public sealed record SearchStatus(string? Summary, bool Ok);
    public sealed record ReportBody(string Status, string? Note, JsonObject? Report);
}

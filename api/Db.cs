using Npgsql;

namespace JobSwipe.Api;

/// <summary>
/// Neon (PostgreSQL). Four small tables, created on startup:
///   jobs     – one card per job (the Mac's job id), its status and what the Mac reported
///   kv       – profile.json text, the Mac's last heartbeat
///   cvs      – CV PDFs by key (fullstack, backend, …)
///   files    – the cloud job search's memory (jobs.db: every offer seen, so nothing is shown twice) + notes.json
///   sessions – sign-in tokens (only their SHA-256 hash)
/// </summary>
public static class Db
{
    public static async Task InitAsync(NpgsqlDataSource db)
    {
        await using var cmd = db.CreateCommand("""
            CREATE TABLE IF NOT EXISTS jobs (
                id              bigint PRIMARY KEY,
                card            jsonb NOT NULL,
                score           int,
                status          text NOT NULL,
                status_note     text,
                report          jsonb,
                answers         jsonb,
                status_at       timestamptz NOT NULL DEFAULT now(),
                user_changed_at timestamptz,
                created_at      timestamptz NOT NULL DEFAULT now()
            );
            CREATE INDEX IF NOT EXISTS ix_jobs_status ON jobs (status);
            CREATE INDEX IF NOT EXISTS ix_jobs_user_changed ON jobs (user_changed_at);
            CREATE TABLE IF NOT EXISTS kv (
                key        text PRIMARY KEY,
                value      text NOT NULL,
                updated_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS cvs (
                key        text PRIMARY KEY,
                content    bytea NOT NULL,
                sha256     text NOT NULL,
                updated_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS files (
                name       text PRIMARY KEY,
                content    bytea NOT NULL,
                updated_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS sessions (
                token_hash text PRIMARY KEY,
                email      text NOT NULL,
                expires    timestamptz NOT NULL
            );
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    public static NpgsqlCommand Cmd(this NpgsqlDataSource db, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = db.CreateCommand(sql);
        foreach (var (name, value) in args)
            if (value is Jsonb j) cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = j.Text });
            else cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public static async Task<int> ExecAsync(this NpgsqlDataSource db, string sql, params (string, object?)[] args)
    {
        await using var cmd = db.Cmd(sql, args);
        return await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<T?> ScalarAsync<T>(this NpgsqlDataSource db, string sql, params (string, object?)[] args)
    {
        await using var cmd = db.Cmd(sql, args);
        var v = await cmd.ExecuteScalarAsync();
        return v is null or DBNull ? default : (T)v;
    }

    public static async Task<string?> GetKvAsync(this NpgsqlDataSource db, string key) =>
        await db.ScalarAsync<string>("SELECT value FROM kv WHERE key = @k", ("k", key));

    public static async Task SetKvAsync(this NpgsqlDataSource db, string key, string value) =>
        await db.ExecAsync("""
            INSERT INTO kv (key, value, updated_at) VALUES (@k, @v, now())
            ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, updated_at = now()
            """, ("k", key), ("v", value));
}

/// <summary>A parameter that is sent as jsonb.</summary>
public sealed record Jsonb(string Text);

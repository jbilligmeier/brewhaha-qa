using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Orchestrator;

public sealed class EnvironmentRecord
{
    public required string Id { get; init; }
    public required string Customer { get; init; }
    public required string Build { get; init; }
    public required string AppBuild { get; init; }
    public required string Owner { get; init; }
    public required string Method { get; init; }
    public required int Port { get; init; }
    public string Status { get; set; } = "creating";
    public DateTime CreatedUtc { get; init; }
    public DateTime ExpiresUtc { get; init; }
    public int? Pid { get; set; }
    public required string Folder { get; init; }
    public required string Login { get; init; }
    /// <summary>Original database name → this environment's copy.</summary>
    public Dictionary<string, string> Databases { get; set; } = new();
    public string SystemDatabase { get; set; } = "";
    public List<StepTiming> Timings { get; set; } = new();
}

public sealed record StepTiming(string Step, double Seconds);

/// <summary>The orchestrator's own state (environments and the tool-call log) in a small database on the host SQL.</summary>
public sealed class StateStore(IOptions<OrchestratorOptions> options)
{
    private readonly OrchestratorOptions _o = options.Value;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private Task<SqlConnection> OpenAsync(CancellationToken ct = default) => SqlOps.OpenAsync(_o.HostSqlConnectionString, _o.StateDatabase, ct);

    /// <summary>At boot SQL Server may still be starting; keep trying for up to 5 minutes before giving up.</summary>
    public async Task EnsureCreatedAsync(CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var probe = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
                break;
            }
            catch (SqlException e) when (attempt < 60)
            {
                Console.Error.WriteLine($"SQL Server not reachable yet (attempt {attempt}): {e.Message.Split('\n')[0]}");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        await using (var master = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct))
            await SqlOps.ExecAsync(master, $"IF DB_ID({SqlOps.Lit(_o.StateDatabase)}) IS NULL CREATE DATABASE {SqlOps.Q(_o.StateDatabase)}", ct);
        await using var c = await OpenAsync(ct);
        await SqlOps.ExecAsync(c, """
            IF OBJECT_ID('dbo.environments') IS NULL
            CREATE TABLE dbo.environments (
                id varchar(16) NOT NULL PRIMARY KEY,
                customer nvarchar(100) NOT NULL,
                build varchar(20) NOT NULL,
                app_build varchar(20) NOT NULL,
                owner nvarchar(100) NOT NULL,
                method varchar(20) NOT NULL,
                port int NOT NULL,
                status varchar(20) NOT NULL,
                created_utc datetime2 NOT NULL,
                expires_utc datetime2 NOT NULL,
                deleted_utc datetime2 NULL,
                pid int NULL,
                folder nvarchar(400) NOT NULL,
                login sysname NOT NULL,
                system_db sysname NOT NULL,
                databases nvarchar(max) NOT NULL,
                timings nvarchar(max) NOT NULL);
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_environments_port_live')
                CREATE UNIQUE INDEX ux_environments_port_live ON dbo.environments (port) WHERE deleted_utc IS NULL;
            IF OBJECT_ID('dbo.tool_calls') IS NULL
            CREATE TABLE dbo.tool_calls (
                id bigint IDENTITY(1,1) PRIMARY KEY,
                at_utc datetime2 NOT NULL DEFAULT sysutcdatetime(),
                caller nvarchar(100) NOT NULL,
                tool varchar(50) NOT NULL,
                arguments nvarchar(max) NOT NULL,
                duration_ms int NOT NULL,
                ok bit NOT NULL,
                error nvarchar(max) NULL);
            """, ct);
    }

    /// <summary>Insert a new environment on the lowest free port. The filtered unique index makes this race-safe.</summary>
    public async Task<EnvironmentRecord> ReserveAsync(Func<int, EnvironmentRecord> make, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var used = new HashSet<int>();
            await using (var cmd = new SqlCommand("SELECT port FROM dbo.environments WHERE deleted_utc IS NULL", c))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) used.Add(r.GetInt32(0));
            var port = Enumerable.Range(_o.PortRangeStart, _o.PortRangeEnd - _o.PortRangeStart + 1).FirstOrDefault(p => !used.Contains(p));
            if (port == 0) throw new InvalidOperationException($"No free ports between {_o.PortRangeStart} and {_o.PortRangeEnd}; delete an environment first.");
            var rec = make(port);
            try
            {
                await using var ins = new SqlCommand("""
                    INSERT dbo.environments (id, customer, build, app_build, owner, method, port, status, created_utc, expires_utc,
                        pid, folder, login, system_db, databases, timings)
                    VALUES (@id, @customer, @build, @app_build, @owner, @method, @port, @status, @created, @expires,
                        NULL, @folder, @login, @system_db, @databases, @timings)
                    """, c);
                Bind(ins, rec);
                await ins.ExecuteNonQueryAsync(ct);
                return rec;
            }
            catch (SqlException e) when (e.Number is 2601 or 2627) { /* someone took the port; try the next one */ }
        }
        throw new InvalidOperationException("Couldn't reserve a port.");
    }

    public async Task SaveAsync(EnvironmentRecord rec, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("""
            UPDATE dbo.environments SET status = @status, pid = @pid, system_db = @system_db, databases = @databases, timings = @timings
            WHERE id = @id
            """, c);
        Bind(cmd, rec);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkDeletedAsync(string id, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand("UPDATE dbo.environments SET status = 'deleted', pid = NULL, deleted_utc = sysutcdatetime() WHERE id = @id", c);
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<EnvironmentRecord?> GetAsync(string id, CancellationToken ct = default) =>
        (await QueryAsync("WHERE id = @id AND deleted_utc IS NULL", ct, ("@id", id))).FirstOrDefault();

    public Task<List<EnvironmentRecord>> ListLiveAsync(CancellationToken ct = default) =>
        QueryAsync("WHERE deleted_utc IS NULL ORDER BY created_utc", ct);

    private async Task<List<EnvironmentRecord>> QueryAsync(string where, CancellationToken ct, params (string, object)[] ps)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = new SqlCommand($"""
            SELECT id, customer, build, app_build, owner, method, port, status, created_utc, expires_utc, pid, folder, login,
                   system_db, databases, timings
            FROM dbo.environments {where}
            """, c);
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        var list = new List<EnvironmentRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new EnvironmentRecord
            {
                Id = r.GetString(0), Customer = r.GetString(1), Build = r.GetString(2), AppBuild = r.GetString(3),
                Owner = r.GetString(4), Method = r.GetString(5), Port = r.GetInt32(6), Status = r.GetString(7),
                CreatedUtc = DateTime.SpecifyKind(r.GetDateTime(8), DateTimeKind.Utc),
                ExpiresUtc = DateTime.SpecifyKind(r.GetDateTime(9), DateTimeKind.Utc),
                Pid = r.IsDBNull(10) ? null : r.GetInt32(10), Folder = r.GetString(11), Login = r.GetString(12),
                SystemDatabase = r.GetString(13),
                Databases = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(14), Json) ?? new(),
                Timings = JsonSerializer.Deserialize<List<StepTiming>>(r.GetString(15), Json) ?? new(),
            });
        return list;
    }

    private static void Bind(SqlCommand cmd, EnvironmentRecord rec)
    {
        cmd.Parameters.AddWithValue("@id", rec.Id);
        cmd.Parameters.AddWithValue("@customer", rec.Customer);
        cmd.Parameters.AddWithValue("@build", rec.Build);
        cmd.Parameters.AddWithValue("@app_build", rec.AppBuild);
        cmd.Parameters.AddWithValue("@owner", rec.Owner);
        cmd.Parameters.AddWithValue("@method", rec.Method);
        cmd.Parameters.AddWithValue("@port", rec.Port);
        cmd.Parameters.AddWithValue("@status", rec.Status);
        cmd.Parameters.AddWithValue("@created", rec.CreatedUtc);
        cmd.Parameters.AddWithValue("@expires", rec.ExpiresUtc);
        cmd.Parameters.AddWithValue("@pid", (object?)rec.Pid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@folder", rec.Folder);
        cmd.Parameters.AddWithValue("@login", rec.Login);
        cmd.Parameters.AddWithValue("@system_db", rec.SystemDatabase);
        cmd.Parameters.AddWithValue("@databases", JsonSerializer.Serialize(rec.Databases, Json));
        cmd.Parameters.AddWithValue("@timings", JsonSerializer.Serialize(rec.Timings, Json));
    }

    public async Task LogCallAsync(string caller, string tool, string arguments, long durationMs, string? error)
    {
        try
        {
            await using var c = await OpenAsync();
            await using var cmd = new SqlCommand(
                "INSERT dbo.tool_calls (caller, tool, arguments, duration_ms, ok, error) VALUES (@c, @t, @a, @d, @ok, @e)", c);
            cmd.Parameters.AddWithValue("@c", caller);
            cmd.Parameters.AddWithValue("@t", tool);
            cmd.Parameters.AddWithValue("@a", arguments);
            cmd.Parameters.AddWithValue("@d", (int)Math.Min(durationMs, int.MaxValue));
            cmd.Parameters.AddWithValue("@ok", error is null);
            cmd.Parameters.AddWithValue("@e", (object?)error ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqlException) { /* the log must never break a tool call; it also goes to the app log */ }
    }
}

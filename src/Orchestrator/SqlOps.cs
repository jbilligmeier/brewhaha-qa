using Sim.Common;
using Microsoft.Data.SqlClient;

namespace Orchestrator;

/// <summary>The SQL Server operations the orchestrator needs: backup, restore under a new name, snapshots, logins.</summary>
public static class SqlOps
{
    public static string Q(string name) => "[" + name.Replace("]", "]]") + "]";
    public static string Lit(string s) => "N'" + s.Replace("'", "''") + "'";

    public static async Task<SqlConnection> OpenAsync(string connectionString, string? database = null, CancellationToken ct = default)
    {
        var b = new SqlConnectionStringBuilder(connectionString);
        if (database is not null) b.InitialCatalog = database;
        var c = new SqlConnection(b.ConnectionString);
        await c.OpenAsync(ct);
        return c;
    }

    public static async Task ExecAsync(SqlConnection c, string sql, CancellationToken ct = default)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static async Task<T?> ScalarAsync<T>(SqlConnection c, string sql, CancellationToken ct = default)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 };
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is null or DBNull ? default : (T)v;
    }

    public static Task BackupAsync(SqlConnection c, string database, string fileForSql, bool compress, CancellationToken ct = default) =>
        ExecAsync(c, $"BACKUP DATABASE {Q(database)} TO DISK = {Lit(fileForSql)} WITH COPY_ONLY, INIT, FORMAT{(compress ? ", COMPRESSION" : ", NO_COMPRESSION")}", ct);

    /// <summary>Restore a backup as <paramref name="newName"/>, moving each file into the data folder.</summary>
    public static async Task RestoreAsAsync(SqlConnection c, string backupForSql, string newName, string dataDirForSql, CancellationToken ct = default)
    {
        var moves = new List<string>();
        await using (var cmd = new SqlCommand($"RESTORE FILELISTONLY FROM DISK = {Lit(backupForSql)}", c) { CommandTimeout = 0 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var logical = r.GetString(r.GetOrdinal("LogicalName"));
                var type = r.GetString(r.GetOrdinal("Type"));
                var ext = type == "L" ? ".ldf" : ".mdf";
                moves.Add($"MOVE {Lit(logical)} TO {Lit(JoinSqlPath(dataDirForSql, $"{newName}_{logical}{ext}"))}");
            }
        }
        await ExecAsync(c, $"RESTORE DATABASE {Q(newName)} FROM DISK = {Lit(backupForSql)} WITH {string.Join(", ", moves)}, REPLACE, RECOVERY", ct);
        await ExecAsync(c, $"ALTER DATABASE {Q(newName)} SET RECOVERY SIMPLE", ct);
    }

    /// <summary>
    /// Restore a backup into <paramref name="dirForSql"/> with predictable file names (prefix_logical.mdf/.ldf),
    /// returning each file's logical name, type and file name, for a later attach.
    /// </summary>
    public static async Task<List<AttachFile>> RestoreToFilesAsync(SqlConnection c, string backupForSql, string tempName, string dirForSql, string prefix, CancellationToken ct = default)
    {
        var files = new List<AttachFile>();
        await using (var cmd = new SqlCommand($"RESTORE FILELISTONLY FROM DISK = {Lit(backupForSql)}", c) { CommandTimeout = 0 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var logical = r.GetString(r.GetOrdinal("LogicalName"));
                var type = r.GetString(r.GetOrdinal("Type"));
                files.Add(new AttachFile(logical, type, $"{prefix}_{logical}{(type == "L" ? ".ldf" : ".mdf")}"));
            }
        var moves = files.Select(f => $"MOVE {Lit(f.Logical)} TO {Lit(JoinSqlPath(dirForSql, f.File))}");
        await ExecAsync(c, $"RESTORE DATABASE {Q(tempName)} FROM DISK = {Lit(backupForSql)} WITH {string.Join(", ", moves)}, REPLACE, RECOVERY", ct);
        await ExecAsync(c, $"ALTER DATABASE {Q(tempName)} SET RECOVERY SIMPLE", ct);
        return files;
    }

    public static Task AttachAsync(SqlConnection c, string database, IEnumerable<string> filesForSql, CancellationToken ct = default) =>
        ExecAsync(c, $"CREATE DATABASE {Q(database)} ON {string.Join(", ", filesForSql.Select(f => $"(FILENAME = {Lit(f)})"))} FOR ATTACH", ct);

    public static async Task CreateSnapshotAsync(SqlConnection c, string database, string snapshot, string dataDirForSql, CancellationToken ct = default)
    {
        var files = new List<string>();
        await using (var cmd = new SqlCommand($"SELECT name FROM sys.master_files WHERE database_id = DB_ID({Lit(database)}) AND type = 0", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var logical = r.GetString(0);
                files.Add($"(NAME = {Q(logical)}, FILENAME = {Lit(JoinSqlPath(dataDirForSql, $"{snapshot}_{logical}.ss"))})");
            }
        await ExecAsync(c, $"CREATE DATABASE {Q(snapshot)} ON {string.Join(", ", files)} AS SNAPSHOT OF {Q(database)}", ct);
    }

    public static async Task RevertToSnapshotAsync(SqlConnection c, string database, string snapshot, CancellationToken ct = default)
    {
        await ExecAsync(c, $"ALTER DATABASE {Q(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", ct);
        try { await ExecAsync(c, $"RESTORE DATABASE {Q(database)} FROM DATABASE_SNAPSHOT = {Lit(snapshot)}", ct); }
        finally { await ExecAsync(c, $"ALTER DATABASE {Q(database)} SET MULTI_USER", ct); }
    }

    public static Task DropDatabaseIfExistsAsync(SqlConnection c, string database, CancellationToken ct = default) =>
        ExecAsync(c, $"""
            IF DB_ID({Lit(database)}) IS NOT NULL
            BEGIN
                IF EXISTS (SELECT 1 FROM sys.databases WHERE name = {Lit(database)} AND source_database_id IS NULL)
                    ALTER DATABASE {Q(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE {Q(database)};
            END
            """, ct);

    /// <summary>
    /// A login that can use only the given databases (db_owner in each, no user anywhere else, guest is off in user
    /// databases) and can't list other databases.
    /// </summary>
    public static async Task CreateScopedLoginAsync(SqlConnection c, string login, string password, IEnumerable<string> databases, CancellationToken ct = default)
    {
        var dbs = databases.ToList();
        await ExecAsync(c, $"""
            IF SUSER_ID({Lit(login)}) IS NULL
                CREATE LOGIN {Q(login)} WITH PASSWORD = {Lit(password)}, CHECK_POLICY = OFF, DEFAULT_DATABASE = {Q(dbs[0])};
            DENY VIEW ANY DATABASE TO {Q(login)};
            """, ct);
        foreach (var db in dbs)
            await ExecAsync(c, $"""
                USE {Q(db)};
                IF USER_ID({Lit(login)}) IS NULL CREATE USER {Q(login)} FOR LOGIN {Q(login)};
                ALTER ROLE db_owner ADD MEMBER {Q(login)};
                """, ct);
    }

    public static Task DropLoginIfExistsAsync(SqlConnection c, string login, CancellationToken ct = default) =>
        ExecAsync(c, $"""
            DECLARE @k nvarchar(max) = N'';
            SELECT @k += N'KILL ' + CONVERT(nvarchar(10), session_id) + N'; ' FROM sys.dm_exec_sessions WHERE login_name = {Lit(login)};
            EXEC (@k);
            IF SUSER_ID({Lit(login)}) IS NOT NULL DROP LOGIN {Q(login)};
            """, ct);

    /// <summary>Join for a path SQL Server will read: keep the separator style the folder already uses.</summary>
    public static string JoinSqlPath(string dir, string file) =>
        dir.Contains('\\') ? dir.TrimEnd('\\') + "\\" + file : dir.TrimEnd('/') + "/" + file;
}

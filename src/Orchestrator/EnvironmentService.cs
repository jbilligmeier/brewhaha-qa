using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Sim.Common;

namespace Orchestrator;

public sealed record CreateResult(
    string Id, string Url, string Customer, string Build, string AppBuild, string Method,
    IReadOnlyDictionary<string, string> Databases, double SecondsTaken, IReadOnlyList<StepTiming> Steps, DateTime ExpiresUtc,
    string? Cache = null);

public sealed record EnvironmentSummary(
    string Id, string Url, string Customer, string Build, string AppBuild, string Owner, string Method, string Status,
    bool AppRunning, double AgeMinutes, DateTime ExpiresUtc, IReadOnlyDictionary<string, string> Databases);

public sealed record SqlResultSet(IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows, bool Truncated);
public sealed record SqlResult(string Database, IReadOnlyList<SqlResultSet> ResultSets, int RecordsAffected, IReadOnlyList<string> Messages);

/// <summary>Creates, resets and deletes environments: a private copy of one customer's databases plus a Brewhaha on its own port.</summary>
public sealed class EnvironmentService(
    IOptions<OrchestratorOptions> options, StateStore state, Catalog catalog, AppHost apps, S3Golden s3, PrintCapture prints, ILogger<EnvironmentService> log)
{
    private readonly OrchestratorOptions _o = options.Value;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private const int MaxRows = 200;

    private SemaphoreSlim Lock(string id) => _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
    private string Url(int port) => $"{(_o.AppsUseHttps ? "https" : "http")}://{_o.PublicHost}:{port}/";
    private TimeSpan HealthTimeout => TimeSpan.FromSeconds(_o.HealthTimeoutSeconds);

    public async Task<CreateResult> CreateAsync(string customerName, string build, string owner, string? method = null, string? appBuild = null, CancellationToken ct = default)
    {
        method = (method ?? (s3.Enabled ? "clone" : "fast")).ToLowerInvariant();
        if (s3.Enabled && method is not ("clone" or "attach"))
            throw new ArgumentException("On this host environments come from S3: method must be 'clone' (default) or 'attach'.");
        if (method is not ("fast" or "baseline" or "attach" or "clone"))
            throw new ArgumentException("method must be 'fast', 'attach', 'clone' or 'baseline'.");
        if (method is "attach" or "clone" && !_o.AttachEnabled) throw new InvalidOperationException("Attach and clone aren't set up on this host.");
        if (!BuildVersion.TryParse(build, out _)) throw new ArgumentException($"'{build}' is not a build number like 3.14.0.");
        appBuild ??= build;
        var customer = catalog.FindCustomer(customerName);

        GoldenManifest? golden = null;
        AttachManifest? attach = null;
        if (method is "attach" or "clone" && s3.Enabled) { /* fetched from S3 (or the cache) inside the timed steps below */ }
        else if (method is "attach" or "clone")
        {
            attach = catalog.ReadAttachManifest(customer.Name, build) ?? throw new InvalidOperationException(
                $"No attach files for {customer.Name} at {build}. Run refresh_golden_store for {customer.Name} first.");
        }
        else if (method == "fast")
        {
            golden = catalog.ReadManifest(customer.Name, build) ?? throw new InvalidOperationException(
                $"No golden set for {customer.Name} at {build}. Golden builds for {customer.Name}: " +
                $"{(customer.GoldenBuilds.Count == 0 ? "none" : string.Join(", ", customer.GoldenBuilds))}. Run refresh_golden_store first, or use method 'baseline'.");
        }
        else if (BuildVersion.Parse(build) < BuildVersion.Parse(customer.Build))
            throw new InvalidOperationException($"{customer.Name} is at {customer.Build}; the updater can't go down to {build}.");

        var t = new StepTimer();
        var id = NewId();
        var now = DateTime.UtcNow;
        var rec = await state.ReserveAsync(port => new EnvironmentRecord
        {
            Id = id, Customer = customer.Name, Build = build, AppBuild = appBuild, Owner = owner, Method = method, Port = port,
            CreatedUtc = now, ExpiresUtc = now.AddHours(_o.ExpiryHours), Folder = Path.Combine(_o.EnvironmentsRoot, id),
            Login = $"env_{id}",
        }, ct);
        var password = NewPassword();
        await Lock(id).WaitAsync(ct);
        try
        {
            string? cache = null;
            if (s3.Enabled)
            {
                var cr = await s3.EnsureCachedAsync(customer.Name, build, ct);
                t.Steps.Add(new StepTiming(cr.Downloaded ? $"download from S3 ({cr.Bytes / 1e9:0.0} GB)" : "files already cached", cr.Seconds));
                cache = cr.Downloaded ? "cold" : "warm";
                await CreateAttachAsync(rec, cr.Manifest, cr.Directory, clone: method == "clone", t, ct);
            }
            else if (attach is not null) await CreateAttachAsync(rec, attach, catalog.AttachDir(attach.Customer, attach.Build), clone: method == "clone", t, ct);
            else if (golden is not null) await CreateFastAsync(rec, golden, t, ct);
            else await CreateBaselineAsync(rec, customer, t, ct);

            var names = rec.Databases.Values.ToList();
            await t.RunAsync("create scoped login", async () =>
            {
                await using var c = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
                await SqlOps.CreateScopedLoginAsync(c, rec.Login, password, names, ct);
            });
            await t.RunAsync("update companies", () => RepointCompaniesAsync(rec, ct));
            await t.RunAsync(prints.UsesPrinters ? "add capture printers" : "make print folder", () => prints.AddAsync(rec.Id, rec.Port, ct));
            await t.RunAsync("point printing at the capture printers", () => RepointPrintersAsync(rec, ct));

            var ini = new AppIni
            {
                ["SERVER"] = _o.HostSqlServerForApps, ["DATABASE"] = rec.SystemDatabase, ["PORT"] = rec.Port.ToString(),
                ["USERID"] = rec.Login, ["PASSWORD"] = password,
            };
            if (_o.AppsUseHttps) { ini["CERTFILE"] = _o.AppCertPath; ini["CERTPASSWORD"] = _o.AppCertPassword; }
            ini["PRINTDIR"] = prints.PrintDir(rec.Id);
            string buildFolder;
            if (method != "baseline")
            {
                t.Run("write brewhaha.ini", () => { Directory.CreateDirectory(rec.Folder); ini.Save(Path.Combine(rec.Folder, AppIni.FileName)); });
                buildFolder = catalog.EnsureCached(appBuild);
            }
            else
            {
                ini.Save(Path.Combine(rec.Folder, AppIni.FileName));
                if (BuildVersion.Parse(build) > BuildVersion.Parse(customer.Build))
                {
                    await t.RunAsync($"copy build {build} from share", () => Task.Run(() => Catalog.CopyDirectory(catalog.SharedBuild(build), rec.Folder), ct));
                    await t.RunAsync($"FakeUpdater {customer.Build} -> {build}",
                        () => GoldenStore.RunUpdaterAsync(rec.Folder, Path.Combine(rec.Folder, AppIni.FileName), build, ct));
                }
                buildFolder = rec.Folder;
            }

            await t.RunAsync("take snapshots", () => Task.WhenAll(names.Select(async db =>
            {
                await using var c = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
                await SqlOps.CreateSnapshotAsync(c, db, Snapshot(db), _o.SqlDataDirForSql, ct);
            })));
            await t.RunAsync("start app and wait for /health", async () =>
            {
                rec.Pid = apps.Start(buildFolder, rec.Folder);
                await apps.WaitHealthyAsync(rec.Pid.Value, rec.Port, rec.Folder, HealthTimeout, ct);
            });

            rec.Status = "running";
            rec.Timings = t.Steps;
            await state.SaveAsync(rec, ct);
            log.LogInformation("Environment {Id} ({Customer} {Build}, {Method}) ready in {Seconds}s on port {Port}",
                id, customer.Name, build, method, t.TotalSeconds, rec.Port);
            return new CreateResult(id, Url(rec.Port), customer.Name, build, appBuild, method, rec.Databases, t.TotalSeconds, t.Steps, rec.ExpiresUtc, cache);
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Creating {Id} failed; cleaning up", id);
            var steps = string.Join(", ", t.Steps.Select(s => $"{s.Step} {s.Seconds}s"));
            try { await DeleteCoreAsync(rec, CancellationToken.None); }
            catch (Exception cleanup) { log.LogError(cleanup, "Cleanup of {Id} failed", id); }
            throw new InvalidOperationException($"Couldn't create the environment: {e.Message} (steps done: {steps}; cleaned up)", e);
        }
        finally { Lock(id).Release(); }
    }

    private async Task CreateFastAsync(EnvironmentRecord rec, GoldenManifest golden, StepTimer t, CancellationToken ct)
    {
        rec.Databases = golden.Databases.ToDictionary(d => d.Name, d => $"{d.Name}_{rec.Id}", StringComparer.OrdinalIgnoreCase);
        rec.SystemDatabase = rec.Databases[golden.SystemDatabase];
        await state.SaveAsync(rec, ct);
        var dirForSql = catalog.GoldenDirForSql(golden.Customer, golden.Build);
        await t.RunAsync("restore from golden store", () => Task.WhenAll(golden.Databases.Select(async d =>
        {
            await using var c = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
            await SqlOps.RestoreAsAsync(c, SqlOps.JoinSqlPath(dirForSql, d.File), rec.Databases[d.Name], _o.SqlDataDirForSql, ct);
        })));
    }

    /// <summary>
    /// Attach copies of the ready-made database files. "clone" block-clones them on ReFS (near-instant, whatever the
    /// size); "attach" copies them byte for byte. Either way SQL Server only has to attach, not restore.
    /// </summary>
    private async Task CreateAttachAsync(EnvironmentRecord rec, AttachManifest m, string src, bool clone, StepTimer t, CancellationToken ct)
    {
        rec.Databases = m.Databases.ToDictionary(d => d.Name, d => $"{d.Name}_{rec.Id}", StringComparer.OrdinalIgnoreCase);
        rec.SystemDatabase = rec.Databases[m.SystemDatabase];
        await state.SaveAsync(rec, ct);
        var cloned = 0; var copied = 0;
        var jobs = m.Databases.SelectMany(d => d.Files.Select(f => (Db: d.Name, File: f))).ToList();
        string Target(string db, AttachFile f) => $"{rec.Databases[db]}_{f.Logical}{Path.GetExtension(f.File)}";
        await t.RunAsync(clone ? "clone database files" : "copy database files", () => Task.WhenAll(jobs.Select(j => Task.Run(() =>
        {
            var to = Path.Combine(_o.AttachDataRoot, Target(j.Db, j.File));
            if (clone && BlockClone.CloneOrCopy(Path.Combine(src, j.File.File), to)) Interlocked.Increment(ref cloned);
            else { if (!clone) File.Copy(Path.Combine(src, j.File.File), to, overwrite: true); Interlocked.Increment(ref copied); }
        }, ct))));
        if (clone && copied > 0) log.LogWarning("Block clone unavailable for {Copied} of {Total} files; they were copied", copied, jobs.Count);
        await t.RunAsync("attach databases", () => Task.WhenAll(m.Databases.Select(async d =>
        {
            await using var c = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
            await SqlOps.AttachAsync(c, rec.Databases[d.Name], d.Files.Select(f => SqlOps.JoinSqlPath(_o.AttachDataForSql, Target(d.Name, f))), ct);
            await SqlOps.ExecAsync(c, $"ALTER DATABASE {SqlOps.Q(rec.Databases[d.Name])} SET RECOVERY SIMPLE", ct);
        })));
    }

    /// <summary>Baseline: back up on the source server, copy across, restore, copy the test system folder, upgrade.</summary>
    private async Task CreateBaselineAsync(EnvironmentRecord rec, CustomerInfo customer, StepTimer t, CancellationToken ct)
    {
        var sourceIni = AppIni.Load(Path.Combine(customer.Folder, AppIni.FileName));
        List<string> dbs;
        await using (var sys = await SqlOps.OpenAsync(_o.SourceSqlConnectionString, sourceIni.Database, ct))
        {
            var companies = await SimSchema.ReadCompaniesAsync(sys, ct);
            dbs = new List<string> { sourceIni.Database }.Concat(companies.Select(x => x.CompanyDatabase)).Concat(companies.Select(x => x.DocsDatabase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        rec.Databases = dbs.ToDictionary(d => d, d => $"{d}_{rec.Id}", StringComparer.OrdinalIgnoreCase);
        rec.SystemDatabase = rec.Databases[sourceIni.Database];
        await state.SaveAsync(rec, ct);

        var staging = Path.Combine(_o.StagingRoot, rec.Id);
        var stagingForSql = SqlOps.JoinSqlPath(_o.StagingForSql, rec.Id);
        Directory.CreateDirectory(staging);
        try
        {
            await t.RunAsync("backup on sim-source", () => Task.WhenAll(dbs.Select(async db =>
            {
                await using var src = await SqlOps.OpenAsync(_o.SourceSqlConnectionString, "master", ct);
                await SqlOps.BackupAsync(src, db, SqlOps.JoinSqlPath(_o.SourceBackupDirForSql, $"{rec.Id}_{db}.bak"), compress: false, ct);
            })));
            await t.RunAsync("copy backups to host", () => Task.WhenAll(dbs.Select(db => Task.Run(() =>
            {
                var from = Path.Combine(_o.SourceBackupShare, $"{rec.Id}_{db}.bak");
                File.Copy(from, Path.Combine(staging, $"{db}.bak"), overwrite: true);
                File.Delete(from);
            }, ct))));
            await t.RunAsync("restore", () => Task.WhenAll(dbs.Select(async db =>
            {
                await using var c = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
                await SqlOps.RestoreAsAsync(c, SqlOps.JoinSqlPath(stagingForSql, $"{db}.bak"), rec.Databases[db], _o.SqlDataDirForSql, ct);
            })));
        }
        finally { Directory.Delete(staging, true); }
        await t.RunAsync("copy test system folder", () => Task.Run(() => Catalog.CopyDirectory(customer.Folder, rec.Folder), ct));
    }

    /// <summary>Point the copied system database's company rows at this environment's copies.</summary>
    private async Task RepointCompaniesAsync(EnvironmentRecord rec, CancellationToken ct)
    {
        await using var c = await SqlOps.OpenAsync(_o.HostSqlConnectionString, rec.SystemDatabase, ct);
        foreach (var (orig, copy) in rec.Databases)
        {
            await using var cmd = new SqlCommand(
                "UPDATE dbo.companies SET compdb = @copy WHERE compdb = @orig; UPDATE dbo.companies SET docsdb = @copy WHERE docsdb = @orig;", c);
            cmd.Parameters.AddWithValue("@copy", copy);
            cmd.Parameters.AddWithValue("@orig", orig);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// A customer copy still names the customer's real printers. Point the default printer and every label print
    /// destination at this environment's capture printers, so a print can't reach anything else on the host.
    /// </summary>
    private async Task RepointPrintersAsync(EnvironmentRecord rec, CancellationToken ct)
    {
        await using var sys = await SqlOps.OpenAsync(_o.HostSqlConnectionString, rec.SystemDatabase, ct);
        foreach (var company in await SimSchema.ReadCompaniesAsync(sys, ct))
        {
            await using var c = await SqlOps.OpenAsync(_o.HostSqlConnectionString, company.CompanyDatabase, ct);
            await using var cmd = new SqlCommand("""
                IF OBJECT_ID('dbo.settings') IS NOT NULL UPDATE dbo.settings SET value = @pdf WHERE name = 'default_printer';
                IF OBJECT_ID('dbo.print_destinations') IS NOT NULL UPDATE dbo.print_destinations SET printer = @zpl;
                """, c);
            cmd.Parameters.AddWithValue("@pdf", PrintCapture.PdfPrinter(rec.Id));
            cmd.Parameters.AddWithValue("@zpl", PrintCapture.ZplPrinter(rec.Id));
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public List<CapturedPrint> ListPrints(string id) => prints.List(id);

    public async Task<object> GetPrintAsync(string id, string file, CancellationToken ct = default)
    {
        await GetLiveAsync(id, ct);
        var bytes = prints.Read(id, file);
        return file.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            ? new { file, kind = "pdf", bytes = bytes.Length, pdf_base64 = Convert.ToBase64String(bytes) }
            : ZplResult(file, bytes);
    }

    /// <summary>A label: its ZPL code, and a rendered image of the first label in it (made here, never sent anywhere).</summary>
    private object ZplResult(string file, byte[] bytes)
    {
        var text = System.Text.Encoding.ASCII.GetString(bytes);
        string? png = null, renderError = null;
        try { png = LabelRenderer.Render(text).Select(Convert.ToBase64String).FirstOrDefault(); }
        catch (Exception e) { renderError = e.Message; log.LogWarning(e, "Couldn't render {File}", file); }
        return new { file, kind = "zpl", bytes = bytes.Length, text, png_base64 = png, render_error = renderError };
    }

    public async Task<List<EnvironmentSummary>> ListAsync(CancellationToken ct = default) =>
        (await state.ListLiveAsync(ct)).Select(Summarize).ToList();

    private EnvironmentSummary Summarize(EnvironmentRecord r) => new(
        r.Id, Url(r.Port), r.Customer, r.Build, r.AppBuild, r.Owner, r.Method, r.Status, AppHost.IsRunning(r.Pid),
        Math.Round((DateTime.UtcNow - r.CreatedUtc).TotalMinutes, 1), r.ExpiresUtc, r.Databases);

    private async Task<EnvironmentRecord> GetLiveAsync(string id, CancellationToken ct) =>
        await state.GetAsync(id, ct) ?? throw new InvalidOperationException($"No environment '{id}'. list_environments shows the live ones.");

    /// <summary>Roll every database back to its snapshot from creation time, then restart the app.</summary>
    public async Task<object> ResetAsync(string id, CancellationToken ct = default)
    {
        var rec = await GetLiveAsync(id, ct);
        await Lock(id).WaitAsync(ct);
        try
        {
            var t = new StepTimer();
            t.Run("stop app", () => apps.Stop(rec.Pid));
            await t.RunAsync("revert to snapshots", async () =>
            {
                await using var c = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
                foreach (var db in rec.Databases.Values) await SqlOps.RevertToSnapshotAsync(c, db, Snapshot(db), ct);
            });
            await t.RunAsync("start app and wait for /health", () => StartAsync(rec, ct));
            await state.SaveAsync(rec, ct);
            return new { id, url = Url(rec.Port), seconds_taken = t.TotalSeconds, steps = t.Steps };
        }
        finally { Lock(id).Release(); }
    }

    public async Task<object> DeleteAsync(string id, CancellationToken ct = default)
    {
        var rec = await GetLiveAsync(id, ct);
        await Lock(id).WaitAsync(ct);
        try
        {
            var t = new StepTimer();
            await t.RunAsync("delete", () => DeleteCoreAsync(rec, ct));
            return new { id, deleted = true, seconds_taken = t.TotalSeconds };
        }
        finally { Lock(id).Release(); _locks.TryRemove(id, out _); }
    }

    private async Task DeleteCoreAsync(EnvironmentRecord rec, CancellationToken ct)
    {
        apps.Stop(rec.Pid);
        try { await prints.RemoveAsync(rec.Id, ct); } catch (Exception e) { log.LogWarning(e, "Couldn't remove printers for {Id}", rec.Id); }
        await using (var c = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct))
        {
            foreach (var db in rec.Databases.Values) await SqlOps.DropDatabaseIfExistsAsync(c, Snapshot(db), ct);
            foreach (var db in rec.Databases.Values) await SqlOps.DropDatabaseIfExistsAsync(c, db, ct);
            await SqlOps.DropLoginIfExistsAsync(c, rec.Login, ct);
        }
        for (var i = 0; i < 10 && Directory.Exists(rec.Folder); i++)
        {
            try { Directory.Delete(rec.Folder, true); }
            catch (IOException) { await Task.Delay(500, ct); }
            catch (UnauthorizedAccessException) { await Task.Delay(500, ct); }
        }
        await state.MarkDeletedAsync(rec.Id, ct);
    }

    private async Task StartAsync(EnvironmentRecord rec, CancellationToken ct)
    {
        var buildFolder = rec.Method != "baseline" ? catalog.EnsureCached(rec.AppBuild) : rec.Folder;
        rec.Pid = apps.Start(buildFolder, rec.Folder);
        await apps.WaitHealthyAsync(rec.Pid.Value, rec.Port, rec.Folder, HealthTimeout, ct);
    }

    /// <summary>
    /// Run SQL as the environment's own login, so it can reach only that environment's databases: not another
    /// environment's, not the orchestrator's, and not sim-source (no linked servers).
    /// </summary>
    public async Task<SqlResult> RunSqlAsync(string id, string sql, string? database, CancellationToken ct = default)
    {
        var rec = await GetLiveAsync(id, ct);
        var ini = AppIni.Load(Path.Combine(rec.Folder, AppIni.FileName));
        var target = await ResolveDatabaseAsync(rec, database, ct);
        var b = new SqlConnectionStringBuilder(_o.HostSqlConnectionString)
        {
            UserID = ini["USERID"], Password = ini["PASSWORD"], InitialCatalog = target, IntegratedSecurity = false,
            ApplicationName = $"run_sql:{rec.Id}", Pooling = false,
        };
        await using var c = new SqlConnection(b.ConnectionString);
        var messages = new List<string>();
        c.InfoMessage += (_, e) => messages.Add(e.Message);
        await c.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
        var sets = new List<SqlResultSet>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        do
        {
            if (r.FieldCount == 0) continue;
            var cols = Enumerable.Range(0, r.FieldCount).Select(r.GetName).ToList();
            var rows = new List<object?[]>();
            var truncated = false;
            while (await r.ReadAsync(ct))
            {
                if (rows.Count == MaxRows) { truncated = true; break; }
                var row = new object?[r.FieldCount];
                for (var i = 0; i < r.FieldCount; i++) row[i] = r.IsDBNull(i) ? null : Jsonable(r.GetValue(i));
                rows.Add(row);
            }
            sets.Add(new SqlResultSet(cols, rows, truncated));
        } while (sets.Count < 10 && await r.NextResultAsync(ct));
        await r.CloseAsync();
        return new SqlResult(target, sets, r.RecordsAffected, messages);
    }

    private static object Jsonable(object v) => v switch
    {
        byte[] bytes => bytes.Length <= 64 ? Convert.ToHexString(bytes) : $"<{bytes.Length} bytes>",
        string s when s.Length > 2000 => s[..2000] + "…",
        _ => v,
    };

    /// <summary>"company" (default), "system", "docs", or one of the environment's database names, original or copy.</summary>
    private async Task<string> ResolveDatabaseAsync(EnvironmentRecord rec, string? database, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(database) ? "company" : database.Trim();
        if (key.Equals("system", StringComparison.OrdinalIgnoreCase)) return rec.SystemDatabase;
        if (rec.Databases.TryGetValue(key, out var copy)) return copy;
        if (rec.Databases.Values.FirstOrDefault(v => v.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } exact) return exact;
        if (key.Equals("company", StringComparison.OrdinalIgnoreCase) || key.Equals("docs", StringComparison.OrdinalIgnoreCase))
        {
            await using var c = await SqlOps.OpenAsync(_o.HostSqlConnectionString, rec.SystemDatabase, ct);
            var first = (await SimSchema.ReadCompaniesAsync(c, ct)).First();
            return key.Equals("company", StringComparison.OrdinalIgnoreCase) ? first.CompanyDatabase : first.DocsDatabase;
        }
        throw new InvalidOperationException(
            $"'{database}' isn't one of environment {rec.Id}'s databases. Use company, system, docs, or one of: {string.Join(", ", rec.Databases.Values)}.");
    }

    /// <summary>After an orchestrator restart: restart apps that should be running, clear half-made environments.</summary>
    public async Task ReconcileAsync(CancellationToken ct = default)
    {
        foreach (var rec in await state.ListLiveAsync(ct)) prints.Watch(rec.Id, rec.Port);
        foreach (var rec in await state.ListLiveAsync(ct))
        {
            try
            {
                if (rec.Status != "running") { await DeleteCoreAsync(rec, ct); continue; }
                if (AppHost.IsRunning(rec.Pid)) continue;
                await StartAsync(rec, ct);
                await state.SaveAsync(rec, ct);
                log.LogInformation("Restarted the app for {Id}", rec.Id);
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Environment {Id} can't be restarted (its files may have been on the wiped local drive); deleting it", rec.Id);
                try { await DeleteCoreAsync(rec, ct); } catch (Exception d) { log.LogError(d, "Couldn't delete {Id}", rec.Id); }
            }
        }
        await RemoveLeftoverPrintersAsync(ct);
    }

    /// <summary>Capture printers whose environment is gone (crash, reboot, nightly stop) come off the host.</summary>
    public async Task RemoveLeftoverPrintersAsync(CancellationToken ct = default)
    {
        try { await prints.RemoveOrphansAsync((await state.ListLiveAsync(ct)).Select(r => r.Id), ct); }
        catch (Exception e) { log.LogWarning(e, "Leftover printer cleanup failed"); }
    }

    public async Task<int> DeleteExpiredAsync(CancellationToken ct = default)
    {
        var n = 0;
        foreach (var rec in (await state.ListLiveAsync(ct)).Where(r => r.ExpiresUtc < DateTime.UtcNow && r.Status == "running"))
        {
            try { await DeleteAsync(rec.Id, ct); n++; log.LogInformation("Expired {Id}", rec.Id); }
            catch (Exception e) { log.LogError(e, "Couldn't expire {Id}", rec.Id); }
        }
        return n;
    }

    private static string Snapshot(string db) => db + "_snap";
    private static string NewId() => "e" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
    private static string NewPassword() => "Pw1!" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', 'x').Replace('/', 'y');
}

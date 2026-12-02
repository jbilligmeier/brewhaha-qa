using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Sim.Common;

namespace Orchestrator;

public sealed record GoldenResult(string Customer, IReadOnlyList<string> Builds, double Seconds, IReadOnlyList<StepTiming> Steps);

/// <summary>
/// The nightly job (run on demand in the proof of concept). For each customer: take compressed backups on
/// sim-source, copy them into the golden store on this host, then restore them here, run FakeUpdater, and store a
/// second golden set for each newer build. Environments are then created from local disk with no upgrade wait.
/// </summary>
public sealed class GoldenStore(IOptions<OrchestratorOptions> options, Catalog catalog, ILogger<GoldenStore> log)
{
    private readonly OrchestratorOptions _o = options.Value;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<List<GoldenResult>> RefreshAsync(string? customer, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) throw new InvalidOperationException("The golden job is already running.");
        try
        {
            var customers = customer is null ? catalog.ListCustomers() : [catalog.FindCustomer(customer)];
            foreach (var b in SimSchema.Builds) catalog.EnsureCached(b);
            var results = new List<GoldenResult>();
            foreach (var c in customers) results.Add(await RefreshOneAsync(c, ct));
            return results;
        }
        finally { _gate.Release(); }
    }

    private async Task<GoldenResult> RefreshOneAsync(CustomerInfo customer, CancellationToken ct)
    {
        var t = new StepTimer();
        var ini = AppIni.Load(Path.Combine(customer.Folder, AppIni.FileName));

        // 1. What the customer's database set is, and what build it's on, read from sim-source.
        string baseBuild;
        List<string> databases;
        await using (var sys = await SqlOps.OpenAsync(_o.SourceSqlConnectionString, ini.Database, ct))
        {
            baseBuild = await SimSchema.ReadBuildAsync(sys, ct);
            var companies = await SimSchema.ReadCompaniesAsync(sys, ct);
            databases = [ini.Database, .. companies.Select(x => x.CompanyDatabase), .. companies.Select(x => x.DocsDatabase)];
        }
        databases = databases.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // 2. Compressed backups on sim-source, copied into the golden store.
        var dir = catalog.GoldenDir(customer.Name, baseBuild);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var files = new List<GoldenDatabase>();
        await t.RunAsync($"backup on sim-source ({baseBuild})", () => Task.WhenAll(databases.Select(async db =>
        {
            await using var src = await SqlOps.OpenAsync(_o.SourceSqlConnectionString, "master", ct);
            await SqlOps.BackupAsync(src, db, SqlOps.JoinSqlPath(_o.SourceBackupDirForSql, $"golden_{db}.bak"), compress: true, ct);
        })));
        await t.RunAsync($"copy to golden store ({baseBuild})", () => Task.WhenAll(databases.Select(db => Task.Run(() =>
        {
            var from = Path.Combine(_o.SourceBackupShare, $"golden_{db}.bak");
            var to = Path.Combine(dir, $"{db}.bak");
            File.Copy(from, to, overwrite: true);
            File.Delete(from);
            lock (files) files.Add(new GoldenDatabase(db, $"{db}.bak", new FileInfo(to).Length));
        }, ct))));
        catalog.WriteManifest(new GoldenManifest
        {
            Customer = customer.Name, Build = baseBuild, SystemDatabase = ini.Database,
            Databases = files.OrderBy(f => databases.IndexOf(f.Name)).ToList(), CreatedUtc = DateTime.UtcNow,
        });
        var builds = new List<string> { baseBuild };

        // 3. Each newer build: restore here under the original names (nothing else on this host uses them),
        //    run that build's FakeUpdater, back up compressed into the golden store, drop.
        var previous = baseBuild;
        foreach (var next in SimSchema.Builds.Where(b => BuildVersion.Parse(b) > BuildVersion.Parse(baseBuild)))
        {
            var prevDirForSql = catalog.GoldenDirForSql(customer.Name, previous);
            await t.RunAsync($"restore for upgrade ({previous})", () => Task.WhenAll(databases.Select(async db =>
            {
                await using var host = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
                await SqlOps.RestoreAsAsync(host, SqlOps.JoinSqlPath(prevDirForSql, $"{db}.bak"), db, _o.SqlDataDirForSql, ct);
            })));
            try
            {
                var work = Path.Combine(_o.StagingRoot, $"golden-{customer.Name}-{next}");
                Directory.CreateDirectory(work);
                var tempIni = new AppIni { ["SERVER"] = _o.HostSqlServerForApps, ["DATABASE"] = ini.Database, ["PORT"] = "0" };
                var admin = new SqlConnectionStringBuilder(_o.HostSqlConnectionString);
                tempIni["USERID"] = admin.UserID;
                tempIni["PASSWORD"] = admin.Password;
                var iniPath = Path.Combine(work, AppIni.FileName);
                tempIni.Save(iniPath);
                try { await t.RunAsync($"FakeUpdater {previous} -> {next}", () => RunUpdaterAsync(catalog.CachedBuild(next), iniPath, next, ct)); }
                finally { Directory.Delete(work, true); }

                var nextDir = catalog.GoldenDir(customer.Name, next);
                if (Directory.Exists(nextDir)) Directory.Delete(nextDir, true);
                Directory.CreateDirectory(nextDir);
                var nextDirForSql = catalog.GoldenDirForSql(customer.Name, next);
                await t.RunAsync($"backup to golden store ({next})", () => Task.WhenAll(databases.Select(async db =>
                {
                    await using var host = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
                    await SqlOps.BackupAsync(host, db, SqlOps.JoinSqlPath(nextDirForSql, $"{db}.bak"), compress: true, ct);
                })));
                catalog.WriteManifest(new GoldenManifest
                {
                    Customer = customer.Name, Build = next, SystemDatabase = ini.Database, CreatedUtc = DateTime.UtcNow,
                    Databases = databases.Select(db => new GoldenDatabase(db, $"{db}.bak", new FileInfo(Path.Combine(nextDir, $"{db}.bak")).Length)).ToList(),
                });
                builds.Add(next);
            }
            finally
            {
                await using var host = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
                foreach (var db in databases) await SqlOps.DropDatabaseIfExistsAsync(host, db, ct);
            }
            previous = next;
        }
        // 4. Ready-to-attach database files for each build, for the "attach" and "clone" methods: restore each
        //    golden backup straight into the attach store, take it offline and drop it, which leaves its files.
        if (_o.AttachEnabled)
            foreach (var b in builds)
                await t.RunAsync($"attach files ({b})", () => BuildAttachSetAsync(customer.Name, b, ini.Database, databases, ct));

        log.LogInformation("Golden store refreshed for {Customer}: {Builds} in {Seconds}s", customer.Name, string.Join(", ", builds), t.TotalSeconds);
        return new GoldenResult(customer.Name, builds, t.TotalSeconds, t.Steps);
    }

    private async Task BuildAttachSetAsync(string customer, string build, string systemDb, List<string> databases, CancellationToken ct)
    {
        var dir = catalog.AttachDir(customer, build);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var dirForSql = catalog.AttachDirForSql(customer, build);
        var bakDirForSql = catalog.GoldenDirForSql(customer, build);
        var sets = new List<AttachDatabase>();
        await Task.WhenAll(databases.Select(async db =>
        {
            var temp = $"attachprep_{Guid.NewGuid():N}"[..24];
            await using var host = await SqlOps.OpenAsync(_o.HostSqlConnectionString, "master", ct);
            var files = await SqlOps.RestoreToFilesAsync(host, SqlOps.JoinSqlPath(bakDirForSql, $"{db}.bak"), temp, dirForSql, db, ct);
            await SqlOps.ExecAsync(host, $"ALTER DATABASE {SqlOps.Q(temp)} SET OFFLINE WITH ROLLBACK IMMEDIATE; DROP DATABASE {SqlOps.Q(temp)};", ct);
            lock (sets) sets.Add(new AttachDatabase(db, files));
        }));
        catalog.WriteAttachManifest(new AttachManifest
        {
            Customer = customer, Build = build, SystemDatabase = systemDb, CreatedUtc = DateTime.UtcNow,
            Databases = sets.OrderBy(d => databases.IndexOf(d.Name)).ToList(),
        });
    }

    public static async Task RunUpdaterAsync(string buildFolder, string iniPath, string target, CancellationToken ct)
    {
        var exe = Path.Combine(buildFolder, AppHost.ExeName("FakeUpdater"));
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        psi.ArgumentList.Add("--ini"); psi.ArgumentList.Add(iniPath);
        psi.ArgumentList.Add("--to"); psi.ArgumentList.Add(target);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Couldn't start {exe}.");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new InvalidOperationException($"FakeUpdater failed ({p.ExitCode}): {(await stderr).Trim()} {(await stdout).Trim()}");
    }
}

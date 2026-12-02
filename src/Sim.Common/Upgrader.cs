using Microsoft.Data.SqlClient;

namespace Sim.Common;

/// <summary>What FakeUpdater does: moves a database set (system plus its companies) up to a newer build.</summary>
public static class Upgrader
{
    public sealed record Result(string From, string To, IReadOnlyList<string> UpgradedDatabases);

    public static async Task<Result> UpgradeAsync(AppIni ini, string targetBuild, CancellationToken ct = default)
    {
        var target = BuildVersion.Parse(targetBuild);
        await using var system = new SqlConnection(ini.ConnectionString());
        await system.OpenAsync(ct);
        var currentText = await SimSchema.ReadBuildAsync(system, ct);
        var current = BuildVersion.Parse(currentText);
        if (target < current)
            throw new InvalidOperationException($"Refusing to downgrade {ini.Database} from {current} to {target}.");
        if (target == current) return new Result(current.ToString(), target.ToString(), []);
        if (!SimSchema.Builds.Contains(target.ToString()))
            throw new InvalidOperationException($"Unknown build {target}. Known builds: {string.Join(", ", SimSchema.Builds)}.");

        var steps = SimSchema.Upgrades.Where(u => BuildVersion.Parse(u.Build) > current && BuildVersion.Parse(u.Build) <= target).ToList();
        var touched = new List<string>();
        foreach (var company in await SimSchema.ReadCompaniesAsync(system, ct))
        {
            await using var conn = new SqlConnection(ini.ConnectionString(company.CompanyDatabase));
            await conn.OpenAsync(ct);
            foreach (var step in steps)
            {
                await using var cmd = new SqlCommand(step.CompanySql, conn) { CommandTimeout = 0 };
                await cmd.ExecuteNonQueryAsync(ct);
            }
            touched.Add(company.CompanyDatabase);
        }
        await using (var set = new SqlCommand("UPDATE dbo.sysinfo SET buildnum = @b", system))
        {
            set.Parameters.AddWithValue("@b", target.ToString());
            await set.ExecuteNonQueryAsync(ct);
        }
        return new Result(current.ToString(), target.ToString(), touched);
    }
}

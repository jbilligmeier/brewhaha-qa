using System.Text.Json;
using Microsoft.Extensions.Options;
using Sim.Common;

namespace Orchestrator;

public sealed record CustomerInfo(string Name, string Group, string Build, string Folder, IReadOnlyList<string> GoldenBuilds);

public sealed class GoldenManifest
{
    public required string Customer { get; init; }
    public required string Build { get; init; }
    public required string SystemDatabase { get; init; }
    public required List<GoldenDatabase> Databases { get; init; }
    public DateTime CreatedUtc { get; init; }
}

public sealed record GoldenDatabase(string Name, string File, long Bytes);



/// <summary>What's on the share (customers' test system folders, builds) and in the golden store and build cache.</summary>
public sealed class Catalog(IOptions<OrchestratorOptions> options, S3Golden s3)
{
    private readonly OrchestratorOptions _o = options.Value;
    public static readonly string[] Groups = ["Support", "Implementation"];
    public const string ManifestFile = "manifest.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string TestSystemsRoot => Path.Combine(_o.ShareRoot, "Test Systems");
    public string SharedBuild(string build) => Path.Combine(_o.ShareRoot, "Builds", build);
    public string CachedBuild(string build) => Path.Combine(_o.BuildCacheRoot, build);
    public string GoldenDir(string customer, string build) => Path.Combine(_o.GoldenRoot, customer, build);
    public string GoldenDirForSql(string customer, string build) => SqlOps.JoinSqlPath(SqlOps.JoinSqlPath(_o.GoldenForSql, customer), build);

    public string AttachDir(string customer, string build) => Path.Combine(_o.AttachGoldenRoot, customer, build);
    public string AttachDirForSql(string customer, string build) => SqlOps.JoinSqlPath(SqlOps.JoinSqlPath(_o.AttachGoldenForSql, customer), build);

    public AttachManifest? ReadAttachManifest(string customer, string build)
    {
        var f = Path.Combine(AttachDir(customer, build), ManifestFile);
        return File.Exists(f) ? JsonSerializer.Deserialize<AttachManifest>(File.ReadAllText(f), Json) : null;
    }

    public void WriteAttachManifest(AttachManifest m) =>
        File.WriteAllText(Path.Combine(AttachDir(m.Customer, m.Build), ManifestFile), JsonSerializer.Serialize(m, Json));

    public List<CustomerInfo> ListCustomers()
    {
        if (s3.Enabled) return s3.ListCustomersAsync().GetAwaiter().GetResult();
        var list = new List<CustomerInfo>();
        foreach (var group in Groups)
        {
            var dir = Path.Combine(TestSystemsRoot, group);
            if (!Directory.Exists(dir)) continue;
            foreach (var folder in Directory.GetDirectories(dir).Order())
            {
                var name = Path.GetFileName(folder);
                list.Add(new CustomerInfo(name, group, ReadBuildFile(folder) ?? "unknown", folder, GoldenBuilds(name)));
            }
        }
        return list;
    }

    public CustomerInfo FindCustomer(string name) =>
        ListCustomers().FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"No customer '{name}'. Known: {string.Join(", ", ListCustomers().Select(c => c.Name))}.");

    public static string? ReadBuildFile(string folder)
    {
        var f = Path.Combine(folder, "build.txt");
        return File.Exists(f) ? File.ReadAllText(f).Trim() : null;
    }

    public List<string> GoldenBuilds(string customer)
    {
        var dir = Path.Combine(_o.GoldenRoot, customer);
        if (!Directory.Exists(dir)) return [];
        return Directory.GetDirectories(dir)
            .Where(d => File.Exists(Path.Combine(d, ManifestFile)))
            .Select(Path.GetFileName).OfType<string>()
            .OrderBy(b => BuildVersion.TryParse(b, out var v) ? v : default).ToList();
    }

    public GoldenManifest? ReadManifest(string customer, string build)
    {
        var f = Path.Combine(GoldenDir(customer, build), ManifestFile);
        return File.Exists(f) ? JsonSerializer.Deserialize<GoldenManifest>(File.ReadAllText(f), Json) : null;
    }

    public void WriteManifest(GoldenManifest m) =>
        File.WriteAllText(Path.Combine(GoldenDir(m.Customer, m.Build), ManifestFile), JsonSerializer.Serialize(m, Json));

    public List<string> SharedBuilds() =>
        Directory.Exists(Path.Combine(_o.ShareRoot, "Builds"))
            ? Directory.GetDirectories(Path.Combine(_o.ShareRoot, "Builds")).Select(Path.GetFileName).OfType<string>().Order().ToList()
            : [];

    /// <summary>Copy a build from the share into the local cache once; environments then run straight from the cache.</summary>
    public string EnsureCached(string build)
    {
        var target = CachedBuild(build);
        var marker = Path.Combine(target, ".cached");
        var source = SharedBuild(build);
        if (!Directory.Exists(source)) throw new InvalidOperationException($"No build {build} on the share. Builds: {string.Join(", ", SharedBuilds())}.");
        // Re-copy when the build on the share was republished (same version number, new files).
        var app = new FileInfo(Path.Combine(source, "Brewhaha.dll"));
        var stamp = app.Exists ? $"{app.Length}:{app.LastWriteTimeUtc:O}" : "none";
        if (File.Exists(marker) && File.ReadAllText(marker) == stamp) return target;
        var temp = target + ".partial";
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        CopyDirectory(source, temp);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        Directory.Move(temp, target);
        File.WriteAllText(marker, stamp);
        return target;
    }

    public static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        Parallel.ForEach(Directory.GetFiles(source, "*", SearchOption.AllDirectories), new ParallelOptions { MaxDegreeOfParallelism = 8 },
            f => File.Copy(f, Path.Combine(target, Path.GetRelativePath(source, f)), overwrite: true));
    }
}

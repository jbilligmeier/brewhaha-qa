using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using Sim.Common;

namespace Orchestrator;

public sealed record CacheResult(string Directory, AttachManifest Manifest, bool Downloaded, double Seconds, long Bytes);

/// <summary>
/// Golden database files in S3 (golden/&lt;customer&gt;/&lt;build&gt;/: cleanly detached .mdf/.ldf files plus
/// manifest.json), cached on the host's ReFS drive so environments can be block-cloned from them. A cached set is
/// used as long as its manifest's ETag still matches S3; otherwise it's downloaded again, in parallel byte ranges.
/// </summary>
public sealed class S3Golden(IOptions<OrchestratorOptions> options, ILogger<S3Golden> log)
{
    private readonly OrchestratorOptions _o = options.Value;
    private readonly IAmazonS3 _s3 = new AmazonS3Client(Amazon.RegionEndpoint.GetBySystemName(options.Value.AwsRegion));
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const string Prefix = "golden/";
    private const long PartSize = 64L << 20;
    private const int Parallel = 16;

    public bool Enabled => _o.GoldenBucket.Length > 0;

    public async Task<List<CustomerInfo>> ListCustomersAsync(CancellationToken ct = default)
    {
        var byCustomer = new SortedDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? token = null;
        do
        {
            var page = await _s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _o.GoldenBucket, Prefix = Prefix, ContinuationToken = token }, ct);
            foreach (var o in page.S3Objects ?? [])
            {
                var parts = o.Key[Prefix.Length..].Split('/');
                if (parts is not [var customer, var build, "manifest.json"]) continue;
                if (!byCustomer.TryGetValue(customer, out var builds)) byCustomer[customer] = builds = [];
                builds.Add(build);
            }
            token = page.IsTruncated == true ? page.NextContinuationToken : null;
        } while (token is not null);
        foreach (var c in byCustomer.Keys)
            groups[c] = (await TryReadLocalManifestAsync(c, byCustomer[c][0]))?.Group ?? "";
        return byCustomer.Select(kv =>
        {
            var builds = kv.Value.OrderBy(b => BuildVersion.TryParse(b, out var v) ? v : default).ToList();
            return new CustomerInfo(kv.Key, groups[kv.Key], builds[0], "", builds);
        }).ToList();
    }

    public string CacheDir(string customer, string build) => Path.Combine(_o.CacheRoot, customer, build);

    /// <summary>Make sure the customer's files at this build are in the local cache; download them if not.</summary>
    public async Task<CacheResult> EnsureCachedAsync(string customer, string build, CancellationToken ct = default)
    {
        var gate = _locks.GetOrAdd($"{customer}/{build}".ToLowerInvariant(), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var sw = Stopwatch.StartNew();
            var key = $"{Prefix}{customer}/{build}/manifest.json";
            GetObjectMetadataResponse head;
            try { head = await _s3.GetObjectMetadataAsync(_o.GoldenBucket, key, ct); }
            catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new InvalidOperationException($"No golden files for {customer} at {build} in S3. Customers: {string.Join(", ", (await ListCustomersAsync(ct)).Select(c => $"{c.Name} ({string.Join("/", c.GoldenBuilds)})"))}.");
            }
            var dir = CacheDir(customer, build);
            var marker = Path.Combine(dir, ".etag");
            if (File.Exists(marker) && File.ReadAllText(marker) == head.ETag && await TryReadLocalManifestAsync(customer, build) is { } cached)
                return new CacheResult(dir, cached, false, Math.Round(sw.Elapsed.TotalSeconds, 2), 0);

            var temp = dir + ".partial";
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            Directory.CreateDirectory(temp);
            using (var m = await _s3.GetObjectAsync(_o.GoldenBucket, key, ct))
            await using (var f = File.Create(Path.Combine(temp, "manifest.json")))
                await m.ResponseStream.CopyToAsync(f, ct);
            var manifest = JsonSerializer.Deserialize<AttachManifest>(await File.ReadAllTextAsync(Path.Combine(temp, "manifest.json"), ct), Json)!;
            var files = manifest.Databases.SelectMany(d => d.Files).Select(f => f.File).ToList();
            long bytes = 0;
            await System.Threading.Tasks.Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (file, c) =>
                Interlocked.Add(ref bytes, await DownloadAsync($"{Prefix}{customer}/{build}/{file}", Path.Combine(temp, file), c)));
            await File.WriteAllTextAsync(Path.Combine(temp, ".etag"), head.ETag, ct);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.Move(temp, dir);
            var secs = Math.Round(sw.Elapsed.TotalSeconds, 2);
            log.LogInformation("Cached {Customer} {Build}: {GB:0.00} GB in {Seconds}s ({MBps:0} MB/s)", customer, build, bytes / 1e9, secs, bytes / 1e6 / Math.Max(secs, 0.01));
            return new CacheResult(dir, manifest, true, secs, bytes);
        }
        finally { gate.Release(); }
    }

    /// <summary>One object, fetched as parallel 64 MB byte ranges written straight into place.</summary>
    private async Task<long> DownloadAsync(string key, string path, CancellationToken ct)
    {
        var size = (await _s3.GetObjectMetadataAsync(_o.GoldenBucket, key, ct)).ContentLength;
        using var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous, preallocationSize: size);
        var ranges = Enumerable.Range(0, (int)((size + PartSize - 1) / PartSize)).Select(i => (Start: i * PartSize, End: Math.Min(size, (i + 1) * PartSize) - 1));
        await System.Threading.Tasks.Parallel.ForEachAsync(ranges, new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct }, async (r, c) =>
        {
            using var resp = await _s3.GetObjectAsync(new GetObjectRequest { BucketName = _o.GoldenBucket, Key = key, ByteRange = new ByteRange(r.Start, r.End) }, c);
            var buffer = new byte[1 << 20];
            long offset = r.Start;
            int n;
            while ((n = await resp.ResponseStream.ReadAsync(buffer, c)) > 0)
            {
                await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, n), offset, c);
                offset += n;
            }
        });
        return size;
    }

    private async Task<AttachManifest?> TryReadLocalManifestAsync(string customer, string build)
    {
        var f = Path.Combine(CacheDir(customer, build), "manifest.json");
        if (File.Exists(f)) return JsonSerializer.Deserialize<AttachManifest>(await File.ReadAllTextAsync(f), Json);
        try
        {
            using var m = await _s3.GetObjectAsync(_o.GoldenBucket, $"{Prefix}{customer}/{build}/manifest.json");
            return await JsonSerializer.DeserializeAsync<AttachManifest>(m.ResponseStream, Json);
        }
        catch (AmazonS3Exception) { return null; }
    }

    /// <summary>Warm the cache for these customers (all, if none named) at every build they have.</summary>
    public async Task<List<object>> PrefetchAsync(string? customer, CancellationToken ct = default)
    {
        var results = new List<object>();
        foreach (var c in (await ListCustomersAsync(ct)).Where(c => customer is null || c.Name.Equals(customer, StringComparison.OrdinalIgnoreCase)))
            foreach (var b in c.GoldenBuilds)
            {
                var r = await EnsureCachedAsync(c.Name, b, ct);
                results.Add(new { customer = c.Name, build = b, downloaded = r.Downloaded, seconds = r.Seconds, gb = Math.Round(r.Bytes / 1e9, 2) });
            }
        return results;
    }
}

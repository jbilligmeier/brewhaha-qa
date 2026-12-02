using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Transfer;
using Microsoft.Data.SqlClient;
using Sim.Common;

/// <summary>
/// Publish a seeded customer to S3 as cleanly detached database files, once per build: take the databases offline
/// (a clean shutdown), copy their files, bring them back, upload files + manifest to golden/&lt;customer&gt;/&lt;build&gt;/,
/// then run the updater and repeat for the next build. The databases are dropped at the end.
/// </summary>
public static class Publish
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task CustomerAsync(string conn, FakeCustomer c, string bucket, string stagingRoot, CancellationToken ct)
    {
        var dbs = new[] { $"{c.Name}System", c.Name, $"{c.Name}Docs" };
        var b = new SqlConnectionStringBuilder(conn);
        var ini = new AppIni { ["SERVER"] = b.DataSource, ["DATABASE"] = dbs[0], ["PORT"] = "0", ["USERID"] = b.UserID, ["PASSWORD"] = b.Password };
        using var s3 = new AmazonS3Client(Amazon.RegionEndpoint.USEast1);
        using var transfer = new TransferUtility(s3, new TransferUtilityConfig { ConcurrentServiceRequests = 16 });

        foreach (var build in SimSchema.Builds)
        {
            if (build != SimSchema.BaseBuild) await Upgrader.UpgradeAsync(ini, build, ct);
            var staging = Path.Combine(stagingRoot, c.Name, build);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);

            var databases = new List<AttachDatabase>();
            await using (var master = new SqlConnection(new SqlConnectionStringBuilder(conn) { InitialCatalog = "master" }.ConnectionString))
            {
                await master.OpenAsync(ct);
                foreach (var db in dbs)
                {
                    var files = new List<(string Logical, string Type, string Physical)>();
                    await using (var q = new SqlCommand("SELECT name, type_desc, physical_name FROM sys.master_files WHERE database_id = DB_ID(@d) ORDER BY file_id", master))
                    {
                        q.Parameters.AddWithValue("@d", db);
                        await using var r = await q.ExecuteReaderAsync(ct);
                        while (await r.ReadAsync(ct)) files.Add((r.GetString(0), r.GetString(1) == "LOG" ? "L" : "D", r.GetString(2)));
                    }
                    await Exec(master, $"ALTER DATABASE [{db}] SET OFFLINE WITH ROLLBACK IMMEDIATE", ct);
                    var entries = new List<AttachFile>();
                    foreach (var f in files)
                    {
                        var name = $"{db}_{f.Logical}{(f.Type == "L" ? ".ldf" : ".mdf")}";
                        File.Copy(f.Physical, Path.Combine(staging, name), overwrite: true);
                        entries.Add(new AttachFile(f.Logical, f.Type, name));
                    }
                    await Exec(master, $"ALTER DATABASE [{db}] SET ONLINE", ct);
                    databases.Add(new AttachDatabase(db, entries));
                }
            }

            var prefix = $"golden/{c.Name}/{build}/";
            long bytes = 0;
            foreach (var f in Directory.GetFiles(staging))
            {
                bytes += new FileInfo(f).Length;
                await transfer.UploadAsync(new TransferUtilityUploadRequest { BucketName = bucket, Key = prefix + Path.GetFileName(f), FilePath = f, PartSize = 64L << 20 }, ct);
            }
            // The manifest goes last: the orchestrator only sees a customer/build once its manifest exists.
            var manifest = new AttachManifest
            {
                Customer = c.Name, Group = c.Group, Build = build, SystemDatabase = dbs[0], Databases = databases,
                Bytes = bytes, CreatedUtc = DateTime.UtcNow,
            };
            await s3.PutObjectAsync(new Amazon.S3.Model.PutObjectRequest
            {
                BucketName = bucket, Key = prefix + "manifest.json", ContentBody = JsonSerializer.Serialize(manifest, Json), ContentType = "application/json",
            }, ct);
            Directory.Delete(staging, true);
            Console.WriteLine($"  {c.Name} {build}: {bytes / 1e9:0.00} GB -> s3://{bucket}/{prefix}");
        }

        await using var m = new SqlConnection(new SqlConnectionStringBuilder(conn) { InitialCatalog = "master" }.ConnectionString);
        await m.OpenAsync(ct);
        foreach (var db in dbs) await Exec(m, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];", ct);
    }

    private static async Task Exec(SqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

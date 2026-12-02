using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Sim.Common;

// Seeder: creates the fake customers on sim-source and their test system folders on the share.
//   Seeder --sql "<connection string to sim-source SQL>" --share <share root> [--builds <folder holding 3.14.0\ ...>]
//          [--ini-server <SQL name written into test system brewhaha.ini, default sim-source>] [--customers 6] [--size-gb 1.5]
//          [--data-dir <SQL data folder on sim-source>] [--only <name>]
var opts = ParseArgs(args);
opts.TryGetValue("share", out var share);
opts.TryGetValue("publish-bucket", out var publishBucket);
if (!opts.TryGetValue("sql", out var sql) || (share is null && publishBucket is null))
{
    Console.Error.WriteLine("S3 mode: Seeder --sql <conn> --data-dir <path> --publish-bucket <bucket> --staging <path> [--size-gb 1.5] [--big Grove=10] [--only <name>]");
    Console.Error.WriteLine("usage: Seeder --sql <conn> --share <path> [--builds <path>] [--ini-server sim-source] [--customers 6] [--size-gb 1.5] [--data-dir <path>] [--only <name>]");
    return 2;
}
var customersWanted = int.Parse(opts.GetValueOrDefault("customers", Customers.All.Length.ToString()));
// Customers seeded larger than --size-gb, e.g. --big Grove=10.
var big = opts.GetValueOrDefault("big", "").Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Select(x => x.Split('=')).ToDictionary(x => x[0], x => double.Parse(x[1], System.Globalization.CultureInfo.InvariantCulture), StringComparer.OrdinalIgnoreCase);
var sizeGb = double.Parse(opts.GetValueOrDefault("size-gb", "1.5"), System.Globalization.CultureInfo.InvariantCulture);
var iniServer = opts.GetValueOrDefault("ini-server", "sim-source");
opts.TryGetValue("data-dir", out var dataDir);
opts.TryGetValue("only", out var only);

var all = Customers.All.Take(customersWanted).Where(c => only is null || c.Name.Equals(only, StringComparison.OrdinalIgnoreCase)).ToList();

if (share is not null && opts.TryGetValue("builds", out var builds))
{
    foreach (var b in SimSchema.Builds)
    {
        var from = Path.Combine(builds, b);
        if (!Directory.Exists(from)) { Console.Error.WriteLine($"No build {b} in {builds}"); return 2; }
        var to = Path.Combine(share, "Builds", b);
        if (Directory.Exists(to)) Directory.Delete(to, true);
        CopyDirectory(from, to);
        Console.WriteLine($"Build {b} -> {to}");
    }
}

var total = Stopwatch.StartNew();
await Parallel.ForEachAsync(all, new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (c, ct) =>
{
    var sw = Stopwatch.StartNew();
    var gb = big.GetValueOrDefault(c.Name, sizeGb);
    await Seed.CustomerAsync(sql, c, (long)(gb * 1024 * 1024 * 1024), dataDir, ct);
    if (share is not null) Seed.CtsFolder(share, iniServer, c);
    Console.WriteLine($"{c.Name} ({c.Group}, {gb} GB): seeded in {sw.Elapsed.TotalSeconds:0}s");
    if (publishBucket is not null)
    {
        await Publish.CustomerAsync(sql, c, publishBucket, opts.GetValueOrDefault("staging", Path.GetTempPath()), ct);
        Console.WriteLine($"{c.Name}: published in {sw.Elapsed.TotalSeconds:0}s total");
    }
});
Console.WriteLine($"Seeded {all.Count} customers in {total.Elapsed.TotalMinutes:0.0} min.");
return 0;

static Dictionary<string, string> ParseArgs(string[] a)
{
    var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < a.Length - 1; i++) if (a[i].StartsWith("--")) d[a[i][2..]] = a[++i];
    return d;
}

static void CopyDirectory(string source, string target)
{
    Directory.CreateDirectory(target);
    foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
    foreach (var f in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        File.Copy(f, Path.Combine(target, Path.GetRelativePath(source, f)), true);
}

public sealed record FakeCustomer(string Name, string Group, string Company, string PartPrefix, string Currency, string Warehouse, int Parts);

public static class Customers
{
    public static readonly FakeCustomer[] All =
    [
        new("Acme", "Support", "Acme Coatings", "ACM", "USD", "Main", 8),
        new("Birch", "Support", "Birch Foods", "BRC", "USD", "Cold Storage", 5),
        new("Cobalt", "Support", "Cobalt Chemicals", "COB", "USD", "Plant 2", 11),
        new("Delta", "Implementation", "Delta Adhesives", "DLT", "USD", "East", 6),
        new("Ember", "Implementation", "Ember Candles", "EMB", "USD", "Tacoma", 9),
        new("Fjord", "Implementation", "Fjord Seafood", "FJD", "USD", "Astoria", 7),
        new("Grove", "Support", "Grove Industrial", "GRV", "USD", "Plant 1", 10),   // the large one (--big Grove=10)
    ];

    /// <summary>Every company's sales tax table. Texas, New York and Washington tax shipping; the others don't.</summary>
    public static readonly (string State, decimal Rate, bool TaxShipping)[] TaxRates =
    [
        ("AZ", 0.0560m, false), ("CA", 0.0725m, false), ("NY", 0.0400m, true),
        ("OR", 0.0000m, false), ("TX", 0.0625m, true), ("WA", 0.0650m, true),
    ];

    /// <summary>Per-company changes to the tax table (Acme collects local tax on top of Texas's rate).</summary>
    public static readonly Dictionary<string, (string State, decimal Rate)[]> RateOverrides = new()
    {
        ["Acme"] = [("TX", 0.0825m)],
    };

    /// <summary>
    /// Each company's customers. Acme, Cobalt and Ember sell into states that tax shipping, so they hit the 3.14.0
    /// tax bug on discounted orders; Birch, Delta and Fjord never do.
    /// </summary>
    public static readonly Dictionary<string, (string No, string Name, string State, bool Exempt)[]> Buyers = new()
    {
        ["Acme"] = [("C100", "Lone Star Paint Supply", "TX", false), ("C101", "Golden Coast Hardware", "CA", false),
                    ("C102", "Austin Public Schools", "TX", true), ("C103", "Hill Country Builders", "TX", false)],
        ["Birch"] = [("C200", "Portland Grocers Co-op", "OR", false), ("C201", "Sonoran Markets", "AZ", false),
                     ("C202", "Bay Area Bistro Group", "CA", false)],
        ["Cobalt"] = [("C300", "Empire Labs", "NY", false), ("C301", "Cascade Plastics", "WA", false),
                      ("C302", "State University Chemistry", "NY", true)],
        ["Delta"] = [("C400", "Mesa Packaging", "AZ", false), ("C401", "Valley Box Co", "CA", false)],
        ["Ember"] = [("C500", "Puget Gift Shops", "WA", false), ("C501", "Harbor Home Goods", "OR", false)],
        ["Fjord"] = [("C600", "Coastal Fish Market", "OR", false), ("C601", "Pacific Sushi Supply", "CA", false)],
        ["Grove"] = [("C700", "Gulf Coast Fabricators", "TX", false), ("C701", "Inland Empire Supply", "CA", false)],
    };
}

public static class Seed
{
    public static async Task CustomerAsync(string conn, FakeCustomer c, long companyBytes, string? dataDir, CancellationToken ct)
    {
        var system = $"{c.Name}System";
        var company = c.Name;
        var docs = $"{c.Name}Docs";
        await using (var master = new SqlConnection(With(conn, "master")))
        {
            await master.OpenAsync(ct);
            foreach (var db in new[] { system, company, docs })
                await Exec(master, $"""
                    IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END
                    """, ct);
            var sizeMb = Math.Max(64, companyBytes / (1024 * 1024) + 64);
            await Exec(master, CreateDb(system, 16, dataDir), ct);
            await Exec(master, CreateDb(company, sizeMb, dataDir), ct);
            await Exec(master, CreateDb(docs, 16, dataDir), ct);
        }

        await using (var s = new SqlConnection(With(conn, system)))
        {
            await s.OpenAsync(ct);
            await Exec(s, SimSchema.CreateSystemTables, ct);
            await Exec(s, $"""
                INSERT dbo.sysinfo (sysname, buildnum) VALUES (N'{c.Name}', '{SimSchema.BaseBuild}');
                INSERT dbo.companies (compid, compname, compdb, docsdb) VALUES (1, N'{c.Company}', N'{company}', N'{docs}');
                """, ct);
        }

        await using (var co = new SqlConnection(With(conn, company)))
        {
            await co.OpenAsync(ct);
            await Exec(co, SimSchema.CreateCompanyTables, ct);
            var parts = string.Join(",\n", Enumerable.Range(1, c.Parts).Select(i =>
                $"(N'{c.PartPrefix}-{i:000}', N'{c.Company} item {i}', {(i * 7.25m + c.Parts):0.00})"));
            await Exec(co, $"""
                INSERT dbo.parts (partno, descr, price) VALUES {parts};
                INSERT dbo.settings (name, value) VALUES (N'company', N'{c.Company}'), (N'currency', N'{c.Currency}'),
                    (N'warehouse', N'{c.Warehouse}'), (N'group', N'{c.Group}'),
                    (N'default_printer', N'HP LaserJet {c.Warehouse} Office');
                INSERT dbo.print_destinations (dest_name, printer) VALUES (N'Shipping labels', N'Zebra ZT410 {c.Warehouse} Dock');
                """, ct);
            await SalesAsync(co, c, ct);
            var rows = companyBytes / SimSchema.FillerRowBytes;
            const int batch = 20_000;
            for (long done = 0; done < rows; done += batch)
            {
                await using var cmd = new SqlCommand(SimSchema.FillerBatch, co) { CommandTimeout = 0 };
                cmd.Parameters.AddWithValue("@n", (int)Math.Min(batch, rows - done));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await Exec(co, "CHECKPOINT;", ct);
        }

        await using (var d = new SqlConnection(With(conn, docs)))
        {
            await d.OpenAsync(ct);
            await Exec(d, SimSchema.CreateDocsTables, ct);
            await Exec(d, $"INSERT dbo.docs (partno, filename, content) VALUES (N'{c.PartPrefix}-001', N'spec-sheet.pdf', CRYPT_GEN_RANDOM(2000));", ct);
        }
    }

    /// <summary>
    /// Tax table, customers, and three past orders entered on 3.14.0: one with no discount, one discounted, one to
    /// the first customer with 2 lines. Where the first customer's state taxes shipping, the discounted order carries
    /// the bug's over-charge, like the order behind a customer's complaint.
    /// </summary>
    private static async Task SalesAsync(SqlConnection co, FakeCustomer c, CancellationToken ct)
    {
        var overrides = Customers.RateOverrides.GetValueOrDefault(c.Name, []);
        var rates = Customers.TaxRates.Select(r => (r.State, Rate: overrides.FirstOrDefault(o => o.State == r.State).Rate is var o && o > 0 ? o : r.Rate, r.TaxShipping)).ToList();
        foreach (var r in rates)
        {
            await using var cmd = new SqlCommand("INSERT dbo.taxrates (state, rate, tax_shipping) VALUES (@s, @r, @t)", co);
            cmd.Parameters.AddWithValue("@s", r.State); cmd.Parameters.AddWithValue("@r", r.Rate); cmd.Parameters.AddWithValue("@t", r.TaxShipping);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        var buyers = Customers.Buyers[c.Name];
        foreach (var b in buyers)
        {
            await using var cmd = new SqlCommand("INSERT dbo.customers (custno, name, ship_state, tax_exempt) VALUES (@n, @m, @s, @e)", co);
            cmd.Parameters.AddWithValue("@n", b.No); cmd.Parameters.AddWithValue("@m", b.Name);
            cmd.Parameters.AddWithValue("@s", b.State); cmd.Parameters.AddWithValue("@e", b.Exempt);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        var build = BuildVersion.Parse(SimSchema.BaseBuild);
        var orders = new (int Cust, (int Part, int Qty)[] Lines, decimal DiscountPct, decimal Shipping)[]
        {
            (1, [(1, 10)], 0m, 25m),
            (1, [(2, 12), (3, 4)], 10m, 40m),
            (2, [(1, 5), (4, 2)], 5m, 15m),
        };
        foreach (var o in orders)
        {
            var buyer = buyers[(o.Cust - 1) % buyers.Length];
            var rate = rates.First(r => r.State == buyer.State);
            var lines = new List<OrderLineInput>();
            foreach (var (part, qty) in o.Lines)
            {
                await using var p = new SqlCommand("SELECT price FROM dbo.parts WHERE partid = @p", co);
                p.Parameters.AddWithValue("@p", part);
                lines.Add(new OrderLineInput(part, qty, (decimal)(await p.ExecuteScalarAsync(ct))!));
            }
            var t = TaxCalculator.Calculate(lines, o.DiscountPct, o.Shipping, new TaxRule(rate.State, rate.Rate, rate.TaxShipping), buyer.Exempt, build);
            await using var ins = new SqlCommand("""
                INSERT dbo.orders (custid, ship_state, discount_pct, subtotal, discount, shipping, taxable, tax_rate, tax, total, build, created)
                OUTPUT inserted.orderid
                VALUES ((SELECT custid FROM dbo.customers WHERE custno = @c), @s, @dp, @sub, @d, @sh, @tx, @r, @t, @tot, @b, DATEADD(day, -@age, sysutcdatetime()))
                """, co);
            ins.Parameters.AddWithValue("@c", buyer.No); ins.Parameters.AddWithValue("@s", buyer.State);
            ins.Parameters.AddWithValue("@dp", o.DiscountPct); ins.Parameters.AddWithValue("@sub", t.Subtotal);
            ins.Parameters.AddWithValue("@d", t.Discount); ins.Parameters.AddWithValue("@sh", t.Shipping);
            ins.Parameters.AddWithValue("@tx", t.Taxable); ins.Parameters.AddWithValue("@r", t.Rate);
            ins.Parameters.AddWithValue("@t", t.Tax); ins.Parameters.AddWithValue("@tot", t.Total);
            ins.Parameters.AddWithValue("@b", build.ToString()); ins.Parameters.AddWithValue("@age", 10 - o.Cust * 3);
            var id = (int)(await ins.ExecuteScalarAsync(ct))!;
            foreach (var l in lines)
            {
                await using var li = new SqlCommand("INSERT dbo.orderlines (orderid, partid, qty, price) VALUES (@o, @p, @q, @x)", co);
                li.Parameters.AddWithValue("@o", id); li.Parameters.AddWithValue("@p", l.PartId);
                li.Parameters.AddWithValue("@q", l.Qty); li.Parameters.AddWithValue("@x", l.Price);
                await li.ExecuteNonQueryAsync(ct);
            }
        }
    }

    /// <summary>The customer's test system folder: the 3.14.0 build plus a brewhaha.ini pointing at sim-source.</summary>
    public static void CtsFolder(string share, string iniServer, FakeCustomer c)
    {
        var folder = Path.Combine(share, "Test Systems", c.Group, c.Name);
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        var build = Path.Combine(share, "Builds", SimSchema.BaseBuild);
        Directory.CreateDirectory(folder);
        if (Directory.Exists(build))
            foreach (var f in Directory.GetFiles(build, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(folder, Path.GetRelativePath(build, f));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(f, to, true);
            }
        File.WriteAllText(Path.Combine(folder, "build.txt"), SimSchema.BaseBuild);
        new AppIni { ["SERVER"] = iniServer, ["DATABASE"] = $"{c.Name}System", ["PORT"] = "8080" }
            .Save(Path.Combine(folder, AppIni.FileName));
    }

    private static string CreateDb(string name, long sizeMb, string? dataDir)
    {
        if (dataDir is null) return $"CREATE DATABASE [{name}]; ALTER DATABASE [{name}] SET RECOVERY SIMPLE;";
        var sep = dataDir.Contains('\\') ? "\\" : "/";
        var d = dataDir.TrimEnd('\\', '/');
        return $"""
            CREATE DATABASE [{name}]
                ON (NAME = N'{name}', FILENAME = N'{d}{sep}{name}.mdf', SIZE = {sizeMb}MB, FILEGROWTH = 256MB)
                LOG ON (NAME = N'{name}_log', FILENAME = N'{d}{sep}{name}_log.ldf', SIZE = 64MB, FILEGROWTH = 128MB);
            ALTER DATABASE [{name}] SET RECOVERY SIMPLE;
            """;
    }

    private static string With(string conn, string db) => new SqlConnectionStringBuilder(conn) { InitialCatalog = db }.ConnectionString;

    private static async Task Exec(SqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

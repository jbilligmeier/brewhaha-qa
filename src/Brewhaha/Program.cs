using System.Net;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Sim.Common;

// Brewhaha: a stand-in for the Brewhaha web server. A published folder is a "build"; its version is baked in at
// publish time (-p:AppBuild=3.14.1). It reads brewhaha.ini from the working directory, then from beside the exe,
// and refuses to start when the system database's build number doesn't match its own.
var build = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .FirstOrDefault(a => a.Key == "AppBuild")?.Value ?? SimSchema.BaseBuild;
var hasFix = BuildVersion.Parse(build) >= BuildVersion.Parse("3.14.1");

var iniPath = AppIni.Locate(Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
if (iniPath is null)
{
    Log($"Brewhaha {build}: no {AppIni.FileName} in {Directory.GetCurrentDirectory()} or {AppContext.BaseDirectory}.");
    return 2;
}
var ini = AppIni.Load(iniPath);

List<Company> companies;
try
{
    await using var system = new SqlConnection(ini.ConnectionString());
    await system.OpenAsync();
    var dbBuild = await SimSchema.ReadBuildAsync(system);
    if (dbBuild != build)
    {
        Log(
            $"VERSION MISMATCH: this is Brewhaha build {build} but system database {ini.Database} is at build {dbBuild}. " +
            $"Run build {dbBuild}, or run FakeUpdater on the databases first.");
        return 3;
    }
    companies = await SimSchema.ReadCompaniesAsync(system);
    if (companies.Count == 0)
    {
        Log($"Brewhaha {build}: {ini.Database}.companies lists no companies.");
        return 4;
    }
}
catch (SqlException e)
{
    Log($"Brewhaha {build}: can't read system database {ini.Database} on {ini.Server}: {e.Message}");
    return 5;
}

var builder = WebApplication.CreateBuilder(args);
// HTTPS when the ini names a certificate (CERTFILE, CERTPASSWORD): browsers refuse plain http on some domains,
// .app among them.
if (ini["CERTFILE"] is { Length: > 0 } certFile)
    builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(ini.WebServicePort, l => l.UseHttps(certFile, ini["CERTPASSWORD"])));
else
    builder.WebHost.UseUrls($"http://0.0.0.0:{ini.WebServicePort}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();

Company Pick(int? id) => companies.FirstOrDefault(c => c.Id == id) ?? companies[0];
string H(object? s) => WebUtility.HtmlEncode(s?.ToString() ?? "");

string Page(string title, string body) => $$"""
    <!doctype html><html><head><meta charset="utf-8"><title>{{H(title)}}</title>
    <style>body{font-family:system-ui,sans-serif;margin:2rem;max-width:60rem}table{border-collapse:collapse}
    td,th{border:1px solid #ccc;padding:.3rem .6rem;text-align:left}.fixed{background:#1a7f37;color:#fff;
    padding:.1rem .5rem;border-radius:.3rem;font-size:.8em;margin-left:.5rem}nav a{margin-right:1rem}</style></head>
    <body><nav><a href="/">Home</a><a href="/parts">Parts</a><a href="/orders">Orders</a><a href="/customers">Customers</a><a href="/taxrates">Tax rates</a></nav>{{body}}
    <p style="color:#666;font-size:.8em">Brewhaha build {{H(build)}} &middot; {{H(ini.Server)}} / {{H(ini.Database)}}</p></body></html>
    """;

app.MapGet("/", () => Results.Content(Page($"Brewhaha {build}", $"""
    <h1>Hello from Brewhaha</h1>
    <p>Build <strong id="build">{H(build)}</strong> on SQL server <strong id="server">{H(ini.Server)}</strong>,
    system database <strong id="systemdb">{H(ini.Database)}</strong>.</p>
    <h2>Companies</h2><table><tr><th>ID</th><th>Name</th><th>Company database</th><th>Docs database</th></tr>
    {string.Join("", companies.Select(c => $"<tr><td>{c.Id}</td><td>{H(c.Name)}</td><td>{H(c.CompanyDatabase)}</td><td>{H(c.DocsDatabase)}</td></tr>"))}
    </table>
    """), "text/html"));

app.MapGet("/parts", async (int? company, string? error) =>
{
    var c = Pick(company);
    var rows = new List<string>();
    await using (var conn = new SqlConnection(ini.ConnectionString(c.CompanyDatabase)))
    {
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT partid, partno, descr, price FROM dbo.parts ORDER BY partid", conn);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            rows.Add($"<tr><td>{r.GetInt32(0)}</td><td class=\"partno\">{H(r.GetString(1))}</td><td>{H(r.GetString(2))}</td><td>{r.GetDecimal(3):0.00}</td></tr>");
    }
    var label = hasFix ? "<span class=\"fixed\" id=\"fixed-label\">fixed</span>" : "";
    return Results.Content(Page($"Parts: {c.Name}", $"""
        <h1>Parts: {H(c.Name)}{label}</h1>
        {(error is null ? "" : $"<p style=\"color:#b00\" id=\"error\">{H(error)}</p>")}
        <table id="parts"><tr><th>ID</th><th>Part number</th><th>Description</th><th>Price</th></tr>{string.Join("", rows)}</table>
        <h2>Add a part</h2>
        <form method="post" action="/parts?company={c.Id}">
          <label>Part number <input name="partno" required maxlength="30"></label>
          <label>Description <input name="descr" required maxlength="200"></label>
          <label>Price <input name="price" type="number" step="0.01" value="0"></label>
          <button type="submit">Add</button>
        </form>
        """), "text/html");
});

app.MapPost("/parts", async (int? company, HttpRequest req) =>
{
    var c = Pick(company);
    var form = await req.ReadFormAsync();
    try
    {
        await using var conn = new SqlConnection(ini.ConnectionString(c.CompanyDatabase));
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("INSERT dbo.parts (partno, descr, price) VALUES (@p, @d, @x)", conn);
        cmd.Parameters.AddWithValue("@p", form["partno"].ToString());
        cmd.Parameters.AddWithValue("@d", form["descr"].ToString());
        cmd.Parameters.AddWithValue("@x", decimal.TryParse(form["price"], out var price) ? price : 0m);
        await cmd.ExecuteNonQueryAsync();
        return Results.Redirect($"/parts?company={c.Id}");
    }
    catch (SqlException e)
    {
        return Results.Redirect($"/parts?company={c.Id}&error={Uri.EscapeDataString(e.Message)}");
    }
}).DisableAntiforgery();

OrderPages.Map(app, Pick, Page, ini, BuildVersion.Parse(build));

app.MapGet("/health", async () =>
{
    try
    {
        await using var conn = new SqlConnection(ini.ConnectionString());
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT 1", conn);
        await cmd.ExecuteScalarAsync();
        return Results.Ok(new { status = "ok", build, system = ini.Database });
    }
    catch (Exception e)
    {
        return Results.Json(new { status = "unhealthy", build, error = e.Message }, statusCode: 503);
    }
});

Log($"Brewhaha {build} listening on port {ini.WebServicePort} ({ini.Server}/{ini.Database}).");
await app.RunAsync();
return 0;

// Startup messages and errors go to the console and to brewhaha.log in the working directory, so whoever
// started the app (the orchestrator) can read why it stopped.
static void Log(string message)
{
    Console.Error.WriteLine(message);
    try { File.AppendAllText(Path.Combine(Directory.GetCurrentDirectory(), "brewhaha.log"), $"{DateTime.UtcNow:O} {message}{Environment.NewLine}"); }
    catch (IOException) { }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Orchestrator;

/// <summary>The MCP tools. Every call is logged (caller, arguments, duration, outcome) in the state database.</summary>
[McpServerToolType]
public sealed class EnvTools(EnvironmentService envs, Catalog catalog, GoldenStore golden, S3Golden s3, StateStore state, IHttpContextAccessor http, ILogger<EnvTools> log)
{
    private string Caller => http.HttpContext?.Items[ApiKeyMiddleware.OwnerKey] as string ?? "unknown";

    private async Task<T> Logged<T>(string tool, object args, Func<Task<T>> work)
    {
        var sw = Stopwatch.StartNew();
        var argJson = JsonSerializer.Serialize(args);
        try
        {
            var result = await work();
            await state.LogCallAsync(Caller, tool, argJson, sw.ElapsedMilliseconds, null);
            log.LogInformation("{Caller} {Tool} {Args} ok in {Ms} ms", Caller, tool, argJson, sw.ElapsedMilliseconds);
            return result;
        }
        catch (Exception e)
        {
            await state.LogCallAsync(Caller, tool, argJson, sw.ElapsedMilliseconds, e.Message);
            log.LogWarning("{Caller} {Tool} {Args} failed in {Ms} ms: {Error}", Caller, tool, argJson, sw.ElapsedMilliseconds, e.Message);
            throw new McpException(e.Message, e);
        }
    }

    [McpServerTool(Name = "list_customers", ReadOnly = true)]
    [Description("Lists the customers' test systems (folders) on the share, with each one's build and the builds ready in the golden store for fast environments.")]
    public Task<object> ListCustomers() => Logged("list_customers", new { }, () => Task.FromResult<object>(new
    {
        customers = catalog.ListCustomers().Select(c => new { c.Name, c.Group, c.Build, golden_builds = c.GoldenBuilds }),
        builds_on_share = catalog.SharedBuilds(),
    }));

    [McpServerTool(Name = "create_environment")]
    [Description("Creates a private test environment for a customer at a build: copies of the customer's databases plus a running Brewhaha. Returns its id, url, databases and per-step timings. Takes about a minute on the fast path.")]
    public Task<CreateResult> CreateEnvironment(
        [Description("Customer name, as list_customers shows it.")] string customer,
        [Description("Build number, e.g. 3.14.0 or 3.14.1.")] string build,
        [Description("Leave out for this host's default. On S3 hosts: 'clone' (default) or 'attach'. Otherwise 'fast' (default): restore from the golden store on this host. 'attach': copy ready-made database files and attach them. 'clone': like attach, but block-clones the files (near-instant). 'baseline': back up on the source server, copy, restore and upgrade, for timing comparison.")] string? method = null,
        [Description("Testing only: run a different app build than the databases' build, to check the version mismatch error.")] string? app_build = null)
        => Logged("create_environment", new { customer, build, method, app_build },
            () => envs.CreateAsync(customer, build, Caller, method, app_build));

    [McpServerTool(Name = "list_environments", ReadOnly = true)]
    [Description("Lists live environments with their url, owner, age, expiry and whether the app is running.")]
    public Task<List<EnvironmentSummary>> ListEnvironments() =>
        Logged("list_environments", new { }, () => envs.ListAsync());

    [McpServerTool(Name = "run_sql")]
    [Description("Runs SQL in one environment's databases only, as that environment's own SQL login. Returns up to 200 rows per result set.")]
    public Task<SqlResult> RunSql(
        [Description("Environment id from create_environment.")] string id,
        [Description("The SQL to run.")] string sql,
        [Description("'company' (default), 'system', 'docs', or one of the environment's database names.")] string? database = null)
        => Logged("run_sql", new { id, sql, database }, () => envs.RunSqlAsync(id, sql, database));

    [McpServerTool(Name = "list_print_output", ReadOnly = true)]
    [Description("Lists what the environment has printed so far: invoices as PDFs and shipping labels as raw ZPL, oldest first. Each print appears within a few seconds.")]
    public Task<List<CapturedPrint>> ListPrintOutput([Description("Environment id.")] string id) =>
        Logged("list_print_output", new { id }, () => Task.FromResult(envs.ListPrints(id)));

    [McpServerTool(Name = "get_print_output", ReadOnly = true)]
    [Description("Gets one captured print by file name (from list_print_output): a PDF as base64, a ZPL label as text. Prints are kept until the environment is deleted.")]
    public Task<object> GetPrintOutput([Description("Environment id.")] string id, [Description("File name from list_print_output.")] string file) =>
        Logged("get_print_output", new { id, file }, () => envs.GetPrintAsync(id, file));

    [McpServerTool(Name = "reset_environment", Destructive = true)]
    [Description("Rolls the environment's databases back to how they were when it was created (from snapshots) and restarts the app.")]
    public Task<object> ResetEnvironment([Description("Environment id.")] string id) =>
        Logged("reset_environment", new { id }, () => envs.ResetAsync(id));

    [McpServerTool(Name = "delete_environment", Destructive = true)]
    [Description("Stops the app, drops the environment's databases and login, removes its folder and frees its port.")]
    public Task<object> DeleteEnvironment([Description("Environment id.")] string id) =>
        Logged("delete_environment", new { id }, () => envs.DeleteAsync(id));

    [McpServerTool(Name = "refresh_golden_store")]
    [Description("Gets customers ready ahead of time. On S3 hosts: downloads every customer's (or one customer's) database files into the local cache, so the next create is a pure clone. Otherwise: the nightly backup-and-upgrade job.")]
    public Task<object> RefreshGoldenStore([Description("One customer, or omit for all.")] string? customer = null) =>
        Logged("refresh_golden_store", new { customer }, async () => s3.Enabled ? (object)await s3.PrefetchAsync(customer) : await golden.RefreshAsync(customer));
}

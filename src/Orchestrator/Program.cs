using System.Text.Json;
using Orchestrator;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<OrchestratorOptions>(builder.Configuration.GetSection("Orchestrator"));
builder.Services.AddHttpContextAccessor();
// The health check calls each app on localhost, where its certificate's name never matches: skip that check here only.
builder.Services.AddHttpClient("health", c => c.Timeout = TimeSpan.FromSeconds(3))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
builder.Services.AddSingleton<StateStore>();
builder.Services.AddSingleton<S3Golden>();
builder.Services.AddSingleton<PrintCapture>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PrintCapture>());
builder.Services.AddSingleton<Catalog>();
builder.Services.AddSingleton<AppHost>();
builder.Services.AddSingleton<GoldenStore>();
builder.Services.AddSingleton<EnvironmentService>();
builder.Services.AddHostedService<Housekeeping>();
builder.Services.AddMcpServer()
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<EnvTools>(new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() });

var app = builder.Build();
app.UseMiddleware<ApiKeyMiddleware>();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapMcp("/mcp");
await app.Services.GetRequiredService<StateStore>().EnsureCreatedAsync();
app.Run();

/// <summary>On start, bring environments back in line; then every minute, delete the ones past their time limit.</summary>
public sealed class Housekeeping(EnvironmentService envs, S3Golden s3, Microsoft.Extensions.Options.IOptions<OrchestratorOptions> options, ILogger<Housekeeping> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await envs.ReconcileAsync(stoppingToken); }
        catch (Exception e) { log.LogError(e, "Reconcile failed"); }
        if (s3.Enabled && options.Value.PrefetchOnStart)
            _ = Task.Run(async () =>
            {
                try { log.LogInformation("Prefetched: {Result}", System.Text.Json.JsonSerializer.Serialize(await s3.PrefetchAsync(null, stoppingToken))); }
                catch (Exception e) { log.LogError(e, "Prefetch failed"); }
            }, stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        var ticks = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await envs.DeleteExpiredAsync(stoppingToken); if (++ticks % 10 == 0) await envs.RemoveLeftoverPrintersAsync(stoppingToken); }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested) { log.LogError(e, "Expiry sweep failed"); }
        }
    }
}

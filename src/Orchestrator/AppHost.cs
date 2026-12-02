using System.Diagnostics;

namespace Orchestrator;

/// <summary>Starts, health-checks and stops Brewhaha processes. Each runs from a build folder with its own working folder.</summary>
public sealed class AppHost(IHttpClientFactory http, Microsoft.Extensions.Options.IOptions<OrchestratorOptions> options, ILogger<AppHost> log)
{
    public const string LogFile = "brewhaha.log";

    public static string ExeName(string app) => OperatingSystem.IsWindows() ? app + ".exe" : app;

    public int Start(string buildFolder, string workingFolder)
    {
        var exe = Path.Combine(buildFolder, ExeName("Brewhaha"));
        if (!File.Exists(exe)) throw new InvalidOperationException($"No Brewhaha in {buildFolder}.");
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingFolder,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Not redirected: the app must outlive an orchestrator restart, and it writes its own log file.
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        var p = Process.Start(psi) ?? throw new InvalidOperationException($"Couldn't start {exe}.");
        log.LogInformation("Started Brewhaha pid {Pid} from {Build} in {Folder}", p.Id, buildFolder, workingFolder);
        return p.Id;
    }

    /// <summary>Wait until /health answers 200. Fails fast, with the app's own message, if the process exits.</summary>
    public async Task WaitHealthyAsync(int pid, int port, string workingFolder, TimeSpan timeout, CancellationToken ct = default)
    {
        var client = http.CreateClient("health");
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsRunning(pid))
                throw new InvalidOperationException($"Brewhaha stopped during startup. {LastLines(workingFolder)}");
            try
            {
                using var resp = await client.GetAsync($"{(options.Value.AppsUseHttps ? "https" : "http")}://localhost:{port}/health", ct);
                if (resp.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(100, ct);
        }
        throw new TimeoutException($"Brewhaha didn't become healthy within {timeout.TotalSeconds:0}s. {LastLines(workingFolder)}");
    }

    public static bool IsRunning(int? pid)
    {
        if (pid is null) return false;
        try
        {
            using var p = Process.GetProcessById(pid.Value);
            return !p.HasExited && p.ProcessName.StartsWith("Brewhaha", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    public void Stop(int? pid)
    {
        if (!IsRunning(pid)) return;
        try
        {
            using var p = Process.GetProcessById(pid!.Value);
            p.Kill(entireProcessTree: true);
            p.WaitForExit(10_000);
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    public static string LastLines(string workingFolder, int n = 5)
    {
        var path = Path.Combine(workingFolder, LogFile);
        if (!File.Exists(path)) return "(no app log)";
        try { return "App log: " + string.Join(" | ", File.ReadAllLines(path).TakeLast(n)); }
        catch (IOException) { return "(app log unreadable)"; }
    }
}

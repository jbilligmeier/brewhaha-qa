using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;

namespace Orchestrator;

public sealed record CapturedPrint(string File, string Kind, long Bytes, DateTime CapturedUtc);

/// <summary>
/// Capture printers: each environment gets two Windows printers on this host, ENV-&lt;id&gt;-PDF (Microsoft Print to
/// PDF) and ENV-&lt;id&gt;-ZPL (Generic / Text Only, raw). Windows Server refuses to let the spooler write to local file
/// ports, so each printer sends its jobs over TCP, like a network printer, to a listener here on 127.0.0.1 that saves
/// every job as its own file in print\captured\ (one connection per job, so quick prints can't overwrite each other).
/// Off Windows (local tests) there are no printers: Brewhaha writes the files into the print folder and a poller
/// moves them into captured\.
/// </summary>
public sealed class PrintCapture(IOptions<OrchestratorOptions> options, ILogger<PrintCapture> log) : BackgroundService
{
    private readonly OrchestratorOptions _o = options.Value;
    private readonly HashSet<string> _watched = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _listeners = new(StringComparer.OrdinalIgnoreCase);
    public static string PdfPrinter(string id) => $"ENV-{id}-PDF";
    public static string ZplPrinter(string id) => $"ENV-{id}-ZPL";
    private static string PortName(string id, string kind) => $"ENVTCP_{id}_{kind}";
    private static int PdfTcp(int appPort) => 20000 + appPort;
    private static int ZplTcp(int appPort) => 21000 + appPort;
    public bool UsesPrinters => OperatingSystem.IsWindows() && _o.CapturePrinters;

    public string PrintDir(string id) => Path.Combine(_o.EnvironmentsRoot, id, "print");
    private string CapturedDir(string id) => Path.Combine(PrintDir(id), "captured");

    public async Task AddAsync(string id, int appPort, CancellationToken ct = default)
    {
        Directory.CreateDirectory(CapturedDir(id));
        Watch(id, appPort);
        if (!UsesPrinters) return;
        await PowerShellAsync($"""
            Add-PrinterPort -Name '{PortName(id, "PDF")}' -PrinterHostAddress '127.0.0.1' -PortNumber {PdfTcp(appPort)}
            Add-Printer -Name '{PdfPrinter(id)}' -DriverName 'Microsoft Print To PDF' -PortName '{PortName(id, "PDF")}'
            Add-PrinterPort -Name '{PortName(id, "ZPL")}' -PrinterHostAddress '127.0.0.1' -PortNumber {ZplTcp(appPort)}
            Add-Printer -Name '{ZplPrinter(id)}' -DriverName 'Generic / Text Only' -PortName '{PortName(id, "ZPL")}'
            """, ct);
    }

    public async Task RemoveAsync(string id, CancellationToken ct = default)
    {
        lock (_watched) _watched.Remove(id);
        lock (_listeners) if (_listeners.Remove(id, out var cts)) cts.Cancel();
        if (!UsesPrinters) return;
        await PowerShellAsync($"""
            Remove-Printer -Name '{PdfPrinter(id)}' -ErrorAction SilentlyContinue
            Remove-Printer -Name '{ZplPrinter(id)}' -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 500
            Remove-PrinterPort -Name '{PortName(id, "PDF")}' -ErrorAction SilentlyContinue
            Remove-PrinterPort -Name '{PortName(id, "ZPL")}' -ErrorAction SilentlyContinue
            """, ct, failOk: true);
    }

    /// <summary>Start capturing for an environment (on create, and again after an orchestrator restart).</summary>
    public void Watch(string id, int appPort)
    {
        lock (_watched) _watched.Add(id);
        if (!UsesPrinters) return;
        lock (_listeners)
        {
            if (_listeners.ContainsKey(id)) return;
            var cts = new CancellationTokenSource();
            _listeners[id] = cts;
            _ = ListenAsync(id, PdfTcp(appPort), "invoice.pdf", cts.Token);
            _ = ListenAsync(id, ZplTcp(appPort), "label.zpl", cts.Token);
        }
    }

    private async Task ListenAsync(string id, int port, string kind, CancellationToken ct)
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
        try
        {
            listener.Start();
            using var reg = ct.Register(() => listener.Stop());
            while (!ct.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                using var job = new MemoryStream();
                using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
                read.CancelAfter(TimeSpan.FromMinutes(2));
                await client.GetStream().CopyToAsync(job, read.Token);
                if (job.Length == 0) continue;
                Directory.CreateDirectory(CapturedDir(id));
                var target = Path.Combine(CapturedDir(id), $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{kind}");
                await File.WriteAllBytesAsync(target + ".part", job.ToArray(), ct);
                File.Move(target + ".part", target);
                log.LogInformation("Captured {File} for {Id} ({Bytes} bytes)", Path.GetFileName(target), id, job.Length);
            }
        }
        catch (OperationCanceledException) { }
        catch (System.Net.Sockets.SocketException e) when (ct.IsCancellationRequested || e.SocketErrorCode == System.Net.Sockets.SocketError.OperationAborted) { }
        catch (Exception e) { log.LogError(e, "Print capture for {Id} on port {Port} stopped", id, port); }
        finally { listener.Stop(); }
    }

    /// <summary>Remove capture printers and ports whose environment no longer exists (after a crash, reboot or stop).</summary>
    public async Task RemoveOrphansAsync(IEnumerable<string> liveIds, CancellationToken ct = default)
    {
        if (!UsesPrinters) return;
        var keep = string.Join(",", liveIds.Select(i => $"'{i}'"));
        var removed = await PowerShellAsync($$"""
            $keep = @({{keep}})
            $n = 0
            foreach ($p in Get-Printer -Name 'ENV-*' -ErrorAction SilentlyContinue) {
                if ($keep -notcontains ($p.Name -split '-')[1]) { Remove-Printer -Name $p.Name; $n++ }
            }
            Start-Sleep -Milliseconds 500
            foreach ($port in Get-PrinterPort -Name 'ENVTCP_*' -ErrorAction SilentlyContinue) {
                if ($keep -notcontains ($port.Name -split '_')[1]) { Remove-PrinterPort -Name $port.Name -ErrorAction SilentlyContinue }
            }
            $n
            """, ct, failOk: true);
        if (removed.Trim() is { Length: > 0 } n && n != "0") log.LogInformation("Removed {Count} leftover capture printers", n);
    }

    public List<CapturedPrint> List(string id)
    {
        var dir = CapturedDir(id);
        if (!Directory.Exists(dir)) return [];
        return new DirectoryInfo(dir).GetFiles().OrderBy(f => f.Name)
            .Select(f => new CapturedPrint(f.Name, f.Extension == ".pdf" ? "pdf" : "zpl", f.Length, f.LastWriteTimeUtc)).ToList();
    }

    public byte[] Read(string id, string file)
    {
        var path = Path.Combine(CapturedDir(id), Path.GetFileName(file));
        if (!File.Exists(path)) throw new InvalidOperationException($"No captured print '{file}' in environment {id}. list_print_output shows what there is.");
        return File.ReadAllBytes(path);
    }

    /// <summary>Off Windows: every second, move each finished print file into captured\.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (UsesPrinters) continue;   // on Windows, jobs arrive over TCP (ListenAsync)
            string[] ids;
            lock (_watched) ids = _watched.ToArray();
            foreach (var id in ids)
                foreach (var (name, kind) in new[] { ("out.pdf", "invoice.pdf"), ("label.zpl", "label.zpl") })
                {
                    var path = Path.Combine(PrintDir(id), name);
                    try
                    {
                        var fi = new FileInfo(path);
                        if (!fi.Exists || fi.Length == 0 || DateTime.UtcNow - fi.LastWriteTimeUtc < TimeSpan.FromMilliseconds(800)) continue;
                        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }   // still being written?
                        Directory.CreateDirectory(CapturedDir(id));
                        var target = Path.Combine(CapturedDir(id), $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{kind}");
                        File.Move(path, target);
                        log.LogInformation("Captured {File} for {Id} ({Bytes} bytes)", Path.GetFileName(target), id, fi.Length);
                    }
                    catch (IOException) { /* the spooler is still writing; next tick */ }
                    catch (UnauthorizedAccessException) { }
                }
        }
    }

    private async Task<string> PowerShellAsync(string script, CancellationToken ct, bool failOk = false)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", "$ErrorActionPreference='Stop'\n" + script })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start PowerShell");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0 && !failOk) throw new InvalidOperationException($"Printer setup failed: {(await stderr).Trim()}");
        return await stdout;
    }
}

using System.Diagnostics;

namespace Orchestrator;

/// <summary>Times each named step of a job; the list goes back to the caller and into the results write-up.</summary>
public sealed class StepTimer
{
    private readonly Stopwatch _total = Stopwatch.StartNew();
    public List<StepTiming> Steps { get; } = new();
    public double TotalSeconds => Math.Round(_total.Elapsed.TotalSeconds, 2);

    public async Task<T> RunAsync<T>(string step, Func<Task<T>> work)
    {
        var sw = Stopwatch.StartNew();
        try { return await work(); }
        finally { Steps.Add(new StepTiming(step, Math.Round(sw.Elapsed.TotalSeconds, 2))); }
    }

    public Task RunAsync(string step, Func<Task> work) => RunAsync<bool>(step, async () => { await work(); return true; });

    public void Run(string step, Action work) => RunAsync(step, () => { work(); return Task.CompletedTask; }).GetAwaiter().GetResult();
}

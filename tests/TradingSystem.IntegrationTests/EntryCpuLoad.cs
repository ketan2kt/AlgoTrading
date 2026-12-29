using System.Diagnostics;

namespace TradingSystem.IntegrationTests;

// Opt in only in an isolated testhost, one decision test per process. Contend
// inside two logical CPUs, never load every CPU on the developer's machine.
internal sealed class EntryCpuLoad : IDisposable
{
    private readonly Process process = Process.GetCurrentProcess();
    private readonly CancellationTokenSource stop = new();
    private readonly Thread[] threads = [];
    private readonly nint original;
    private readonly Stopwatch timer = new();
    private readonly TimeSpan startCpu;
    internal bool Enabled { get; } = Environment.GetEnvironmentVariable("SARTHICO_ENTRY_CPU_TEST") == "1";

    internal EntryCpuLoad()
    {
        if (!Enabled) return;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        original = process.ProcessorAffinity;
        var available = (ulong)original;
        if (System.Numerics.BitOperations.PopCount(available) < 4) throw new InvalidOperationException("Need four CPUs.");
        var two = available & (available - 1);
        process.ProcessorAffinity = (nint)(available ^ (two & (two - 1)));
        try
        {
            using var started = new CountdownEvent(2);
            threads = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
            {
                var limit = Stopwatch.StartNew();
                started.Signal();
                while (!stop.IsCancellationRequested && limit.Elapsed < TimeSpan.FromSeconds(15))
                    Thread.SpinWait(10000);
            }) { IsBackground = true }).ToArray();
            foreach (var thread in threads) thread.Start();
            started.Wait();
            startCpu = process.TotalProcessorTime;
            timer.Start();
        }
        catch
        {
            stop.Cancel();
            process.ProcessorAffinity = original;
            throw;
        }
    }

    internal void Stop()
    {
        if (!Enabled || stop.IsCancellationRequested) return;
        timer.Stop();
        stop.Cancel();
        foreach (var thread in threads) thread.Join();
        if (OperatingSystem.IsWindows()) process.ProcessorAffinity = original;
        Console.WriteLine($"CLOCK load: 2 competing threads / 2 CPUs, process CPU={(process.TotalProcessorTime - startCpu).TotalMilliseconds * 50 / timer.Elapsed.TotalMilliseconds:F0}%");
    }

    public void Dispose()
    {
        Stop();
        stop.Dispose();
        process.Dispose();
    }
}

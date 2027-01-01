using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Client;
using InfiniteGPU.Contracts.Models;

internal static class Measurements
{
    private const int Warmup = 128, Samples = 2048, LongTurns = 1024;

    [Conditional("DEBUG")]
    private static void RejectDebug() => throw new InvalidOperationException("Run --measure in Release mode.");

    public static async Task RunAsync(ToolDefinition tool)
    {
        RejectDebug();
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.ProcessArchitecture} " +
            $"logicalCPUs={Environment.ProcessorCount} serverGC={GCSettings.IsServerGC} tiered={Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "default"}");
        Console.WriteLine($"Warmup={Warmup}, samples={Samples}, concurrency=1, in-memory JSON, no journal.");
        Console.WriteLine("case first_us p50_us p95_us p99_us exchanges/s B/exchange GC0/1/2 CPU_ms max_request_B");
        await ShortAsync("empty", null, 0, process);
        await ShortAsync("declared", tool, 0, process);
        await ShortAsync("single", tool, 1, process);
        await ShortAsync("batch4", tool, 4, process);

        // Keep the full replay fixture and reusable HTTP buffer alive at every memory checkpoint.
        using var longRun = new Workload(tool, 1, LongTurns);
        await longRun.ExchangeAsync();
        Console.WriteLine($"Long conversation with {LongTurns} actions. Managed live bytes after full GC.");
        Console.WriteLine($"baseline={GC.GetTotalMemory(forceFullCollection: true)}");
        for (int i = 1; i <= 2; ++i)
        {
            long start = Stopwatch.GetTimestamp();
            await longRun.ExchangeAsync();
            var elapsed = Stopwatch.GetElapsedTime(start);
            long live = GC.GetTotalMemory(forceFullCollection: true);
            Console.WriteLine($"pass={i} elapsed_ms={elapsed.TotalMilliseconds:F2} live_B={live} max_request_B={longRun.MaxRequestBytes}");
        }
        process.Refresh();
        Console.WriteLine($"peak_process_working_set_B={process.PeakWorkingSet64}");
    }

    private static async Task ShortAsync(string label, ToolDefinition? tool, int calls, Process process)
    {
        using var run = new Workload(tool, calls, calls == 0 ? 0 : 1);
        long first = Stopwatch.GetTimestamp();
        await run.ExchangeAsync();
        double firstUs = Stopwatch.GetElapsedTime(first).TotalMicroseconds;
        for (int i = 0; i < Warmup; ++i) await run.ExchangeAsync();
        var times = new long[Samples];
        _ = GC.GetTotalMemory(forceFullCollection: true);
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        var cpu = process.TotalProcessorTime;
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long begin = Stopwatch.GetTimestamp();
        for (int i = 0; i < times.Length; ++i)
        {
            long start = Stopwatch.GetTimestamp();
            await run.ExchangeAsync();
            times[i] = Stopwatch.GetTimestamp() - start;
        }
        var elapsed = Stopwatch.GetElapsedTime(begin);
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        cpu = process.TotalProcessorTime - cpu;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;
        gen2 = GC.CollectionCount(2) - gen2;
        Array.Sort(times);
        double Percentile(int p) => times[(Samples * p + 99) / 100 - 1] * (1_000_000d / Stopwatch.Frequency);
        Console.WriteLine($"{label} {firstUs:F2} {Percentile(50):F2} {Percentile(95):F2} {Percentile(99):F2} " +
            $"{Samples / elapsed.TotalSeconds:F0} {allocated / Samples} {gen0}/{gen1}/{gen2} {cpu.TotalMilliseconds:F2} {run.MaxRequestBytes}");
    }

    // Exercise the real chat orchestration, HTTP content serialization and validation. Only
    // external model/service execution is replaced. Responses are built outside measurement.
    private sealed class Workload : IDisposable
    {
        private readonly InferenceClient _client;
        private readonly Replay _replay;
        private readonly int _expected;
        private int _calls;
        internal long MaxRequestBytes => _replay.MaxRequestBytes;

        internal Workload(ToolDefinition? tool, int calls, int rounds)
        {
            _expected = calls * rounds;
            var kit = new ToolKit();
            if (tool != null) kit.Register(tool, (call, _) =>
            {
                ++_calls;
                return Task.FromResult(new ToolResult(call.Id, "42"));
            });
            _replay = new Replay(calls, rounds);
            _client = new InferenceClient(new Uri("https://example.invalid/v1"), "synthetic-measurement-key", kit,
                (_, _) => ValueTask.FromResult(true), _replay);
        }

        internal async Task ExchangeAsync()
        {
            _calls = 0;
            _replay.Index = 0;
            var answer = await _client.ChatAsync("fixture", "Double 21", 0.125m);
            if (answer != "42" || _calls != _expected || !_replay.Complete)
                throw new InvalidOperationException("Unexpected replay sequence.");
        }

        public void Dispose() => _client.Dispose();
    }

    private sealed class Replay : HttpMessageHandler
    {
        private readonly MemoryStream _sink = new();
        private readonly byte[][] _bodies;
        internal int Index;
        internal long MaxRequestBytes;
        internal bool Complete => Index == _bodies.Length;

        internal Replay(int calls, int rounds)
        {
            _bodies = new byte[rounds + 1][];
            for (int i = 0; i < rounds; ++i)
            {
                var batch = new ToolCall[calls];
                for (int j = 0; j < calls; ++j)
                    batch[j] = new ToolCall($"call_{i:D4}_{j}", "function", new ToolInvocation("twice", """{"value":21}"""));
                _bodies[i] = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    choices = new[] { new { finish_reason = "tool_calls", message = new { role = "assistant", tool_calls = batch } } }
                }, JsonSerializerOptions.Web);
            }
            _bodies[^1] = """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"42"}}]}"""u8.ToArray();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            _sink.SetLength(0);
            await request.Content!.CopyToAsync(_sink, ct);
            MaxRequestBytes = Math.Max(MaxRequestBytes, _sink.Length);
            return new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_bodies[Index++]) { Headers = { ContentType = new("application/json") } }
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _sink.Dispose();
            base.Dispose(disposing);
        }
    }
}

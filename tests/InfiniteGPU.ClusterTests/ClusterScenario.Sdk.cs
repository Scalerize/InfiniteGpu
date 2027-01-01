using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.ClusterTests;

internal sealed partial class ClusterScenario
{
    private async Task SdkAsync(string python, string secret, bool chat)
    {
        if (!address.IsLoopback || address.Scheme != "http")
            throw new InvalidOperationException("SDK checks require an isolated server.");
        var start = new ProcessStartInfo(python)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-I", Path.Combine(AppContext.BaseDirectory, "openai_client.py"), new Uri(address, "/v1/").AbsoluteUri }
        };
        if (chat) start.ArgumentList.Add("--chat");
        if (_tools) start.ArgumentList.Add("--tools");
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        using var sdk = Process.Start(start) ?? throw new InvalidOperationException("Failed to start the SDK client.");
        var output = sdk.StandardOutput.ReadToEndAsync(ct);
        var errors = sdk.StandardError.ReadToEndAsync(ct);
        var exit = sdk.WaitForExitAsync(ct);
        var seen = new HashSet<Guid>();
        bool accelerated = false;
        try
        {
            await sdk.StandardInput.WriteLineAsync(secret.AsMemory(), ct);
            sdk.StandardInput.Close();
            int jobs = _tools ? 3 : chat ? 4 : 2;
            int seats = _tools ? 1 : 3;
            for (int i = 0; i < jobs; ++i)
            {
                var workers = new List<(string User, ExecutionRequestedDto Grant)>();
                for (int n = 0; n < seats; ++n)
                {
                    var take = _grants.Reader.ReadAsync(ct).AsTask();
                    if (await Task.WhenAny(take, exit).WaitAsync(TimeSpan.FromSeconds(110), ct) == exit)
                        throw new InvalidOperationException($"SDK exited before assignment {i + 1}.");
                    var assignment = await take;
                    TestHost.ComputeLeaseProbe.Verify(assignment.Grant);
                    workers.Add(assignment);
                }
                Guid job = workers.Select(x => x.Grant.Subtask.TaskId).Distinct().Single();
                Check(seen.Add(job) && workers.Select(x => x.User).Distinct().Count() == seats, "one fresh group per SDK request");
                var receipts = await Task.WhenAll(workers.Select(w => RunWorkerAsync(w.User, w.Grant)));
                accelerated |= receipts.Any(r => r.GpuForwardCalls > 0);
                Check(receipts.Select(r => r.ProcessId).Distinct().Count() == seats, "one native process per worker");
                Check(receipts.Select(r => r.Positions).Distinct().Count() == 1 && receipts.All(r => r.Positions > 0),
                    "consistent position counters");
                if (direct) Check(receipts.Sum(r => r.DirectLinks) == (seats - 1) * 2, "direct paths");
                var subtasks = await ApiAsync<SubtaskDto[]>($"/api/tasks/{job:D}/subtasks", null);
                Check(subtasks.Length == seats && subtasks.All(s => s.Status == SubtaskStatus.Completed), "SDK atomic settlement");
                if (!_tools && i >= 2)
                {
                    var reports = subtasks.OrderBy(s => s.ExecutionSpec!.Language!.Index)
                        .Select(s => JsonSerializer.Deserialize<JsonElement>(
                            s.OutputArtifacts.Single(a => a.TensorName == "stage").Payload!)).ToArray();
                    var usage = reports[0].GetProperty("usage");
                    int prompt = usage.GetProperty("promptTokens").GetInt32();
                    int generated = usage.GetProperty("generatedTokens")[0].GetInt32();
                    int terminal = usage.GetProperty("endTokenIds")[0].GetInt32();
                    Check(usage.GetProperty("finishReasons")[0].GetString() == "stop" && terminal == 2,
                        "SmolLM2-Instruct generated the configured turn terminator");
                    Check(prompt == usage.GetProperty("promptTokensBySequence")[0].GetInt32() &&
                        reports.All(r => r.GetProperty("tokenCount").GetInt32() == prompt + generated - 1),
                        "the EOS prediction did not initiate another forward pass");
                    // This test uses one prefill chunk and tied input/output embeddings.
                    Check(prompt <= 128 && reports[0].GetProperty("calls").GetInt32() == 1 + 2 * generated &&
                        reports.Skip(1).All(r => r.GetProperty("calls").GetInt32() == 1 + generated),
                        "per-stage calls include one release and stop at EOS");
                    Console.WriteLine($"PASS EOS id {terminal}, {prompt} prompt tokens, {generated} generated, " +
                        $"{prompt + generated - 1} positions on every stage.");
                }
                Console.WriteLine($"PASS SDK group {i + 1}, PIDs {string.Join(",", receipts.Select(x => x.ProcessId))}, " +
                    $"{receipts.Sum(x => x.Bytes)} weight bytes, {receipts.Sum(x => x.Transferred)} fetched.");
                for (int n = 0; n < workers.Count; ++n)
                {
                    var stage = workers[n].Grant.Subtask.ExecutionSpec!.Language!;
                    Console.WriteLine($"SDK stage {stage.Index} on PID {receipts[n].ProcessId}, " +
                        $"layers {stage.FirstLayer}+{stage.LayerCount}, planned {stage.PeakBytes / 1048576d:F1} MiB.");
                }
            }
            await exit.WaitAsync(TimeSpan.FromSeconds(20), ct);
            Check(sdk.ExitCode == 0 && !_grants.Reader.TryPeek(out _), "SDK response and no duplicate work");
            if (_gpu) Check(accelerated, "SDK ran a GPU stage");
        }
        finally
        {
            if (!sdk.HasExited) sdk.Kill(entireProcessTree: true);
            await sdk.WaitForExitAsync(CancellationToken.None);
            await errors;
            Console.WriteLine(await output);
        }
    }
}

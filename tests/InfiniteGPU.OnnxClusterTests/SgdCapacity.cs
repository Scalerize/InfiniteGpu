using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.SignalR;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Simulate the first PC running out of spare RAM immediately after producing its first
/// activation. The regular desktop capacity report will advertise free memory again when idle.</summary>
internal sealed class SgdCapacity : IHubFilter
{
    private static readonly object LastMeasurement = new();
    private int _active;
    private sealed record Replay(bool Commit, TaskCompletionSource<Guid> Signal);
    private Replay? _retry;

    internal void LowerFirstStageCapacity() => Interlocked.Exchange(ref _active, 1);

    internal Task<Guid> RepeatFirstStageReceipt(bool commit = false)
    {
        var source = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _retry, new(commit, source), null) != null)
            throw new InvalidOperationException("The previous receipt has not been retried.");
        return source.Task;
    }

    private static bool IsUpdate(SubmitResultDto receipt) =>
        receipt.Outputs is JsonElement { ValueKind: JsonValueKind.Array } outputs && outputs.GetArrayLength() == 1 &&
        outputs[0].TryGetProperty("training", out var report) && report.ValueKind == JsonValueKind.Object;

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext call,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (call.HubMethodName == nameof(TaskHub.ReportCapacity))
            call.Context.Items[LastMeasurement] = Stopwatch.GetTimestamp();
        if (call.HubMethodName == nameof(TaskHub.SubmitResult) && call.Hub is TaskHub endpoint &&
            call.HubMethodArguments is [SubmitResultDto { Metrics.Device: "cpu" } receipt] &&
            Volatile.Read(ref _retry) is { } retry && (!retry.Commit || IsUpdate(receipt)) &&
            ReferenceEquals(Interlocked.CompareExchange(ref _retry, null, retry), retry))
        {
            // Repeat the exact authenticated result after commit, before returning the
            // acknowledgement. The second call must observe the previous receipt.
            var answer = await next(call);
            await endpoint.SubmitResult(receipt);
            retry.Signal.SetResult(receipt.SubtaskId);
            return answer;
        }
        if (call.HubMethodName == nameof(TaskHub.SubmitResult) && call.Hub is TaskHub hub &&
            call.HubMethodArguments is [SubmitResultDto { Metrics.Device: "cpu" }] &&
            Interlocked.Exchange(ref _active, 0) != 0)
        {
            // The server accepts at most one measurement every 15 seconds per connection.
            if (call.Context.Items.TryGetValue(LastMeasurement, out var seen) && seen is long stamp)
            {
                var delay = TimeSpan.FromSeconds(16) - Stopwatch.GetElapsedTime(stamp);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, call.Context.ConnectionAborted);
            }
            await hub.ReportCapacity(new AvailableCapacityDto(0, 0, 32L << 30, 100, 50, 5));
        }
        return await next(call);
    }
}

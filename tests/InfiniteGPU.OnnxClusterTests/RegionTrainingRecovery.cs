using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.SignalR;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Only the loopback test host can install these transport faults. No change
/// to the application's authorization, deadlines, lease state or payment code.</summary>
internal sealed class RegionTrainingRecovery : DelegatingHandler, IHubFilter
{
    private static readonly string[] Paths = ["/api/tasks/region", "/api/personal/tasks/region", "/api/mixed/tasks/region"];
    private readonly TaskCompletionSource<Guid> _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Guid> _repeated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _verified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<Guid, CancellationToken, Task>? _verifyHold;
    private int _cut, _replay, _submissions;
    private string? _path;
    private byte[]? _digest;

    internal void Arm(RunTarget target, Func<Guid, CancellationToken, Task> verifyHold)
    {
        _verifyHold = verifyHold;
        _path = target switch
        {
            RunTarget.Network => Paths[0],
            RunTarget.Personal => Paths[1],
            RunTarget.Mixed => Paths[2],
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        Interlocked.Exchange(ref _cut, 1);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (_path == null || request.Method != HttpMethod.Post || request.RequestUri is not { } address ||
            !Paths.Contains(address.AbsolutePath))
            return await base.SendAsync(request, ct);
        if (address.AbsolutePath != _path || request.Content == null || !address.IsLoopback)
            throw new InvalidDataException("A recovery call crossed execution destinations.");
        int ordinal = Interlocked.Increment(ref _submissions);
        if (ordinal > 2) return await base.SendAsync(request, ct);
        await request.Content.LoadIntoBufferAsync(1 << 20, ct);
        var body = await request.Content.ReadAsByteArrayAsync(ct);
        var digest = SHA256.HashData(body);
        if (ordinal == 2)
        {
            if (!digest.AsSpan().SequenceEqual(_digest))
                throw new InvalidDataException("The retried admission changed its task, scope or workload.");
            var replay = await base.SendAsync(request, ct);
            try
            {
                replay.EnsureSuccessStatusCode();
                await VerifyAsync(replay);
                _verified.TrySetResult();
                return replay;
            }
            catch
            {
                replay.Dispose();
                _verified.TrySetCanceled();
                throw;
            }
        }

        using var accepted = await base.SendAsync(request, ct);
        accepted.EnsureSuccessStatusCode();
        await VerifyAsync(accepted);
        _digest = digest;
        // The same authenticated request on either other destination must be
        // rejected before an idempotent response or a new hold is issued.
        foreach (var other in Paths.Where(path => path != _path))
        {
            using var changed = new HttpRequestMessage(HttpMethod.Post, new Uri(address, other));
            changed.Headers.Authorization = request.Headers.Authorization;
            changed.Content = new ByteArrayContent(body);
            changed.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var reply = await base.SendAsync(changed, ct);
            if (reply.StatusCode != HttpStatusCode.Conflict)
                throw new InvalidDataException("A submitted region could be replayed on a different target.");
        }
        throw new HttpRequestException(HttpRequestError.ResponseEnded, "Lost the first accepted region response.");

        async Task VerifyAsync(HttpResponseMessage response)
        {
            await response.Content.LoadIntoBufferAsync(1 << 20, ct);
            using var bodyDoc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            await _verifyHold!(bodyDoc.RootElement.GetProperty("id").GetGuid(), ct);
        }
    }

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext call,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (call.HubMethodName == nameof(TaskHub.ReportLeaseProgress) &&
            call.HubMethodArguments is [Guid, Guid lease, 5] && Interlocked.Exchange(ref _cut, 0) != 0)
        {
            await next(call);
            await _verified.Task.WaitAsync(TimeSpan.FromSeconds(15), call.Context.ConnectionAborted);
            _disconnected.SetResult(lease);
            Interlocked.Exchange(ref _replay, 1);
            // Disconnect after the execution has been durably acknowledged, before
            // sending the provider its confirmation. Recovery uses the normal sweep.
            call.Context.Abort();
            throw new HubException("Interrupted the provider connection.");
        }
        if (call.HubMethodName == nameof(TaskHub.SubmitResult) && call.Hub is TaskHub hub &&
            call.HubMethodArguments is [SubmitResultDto result] && Interlocked.Exchange(ref _replay, 0) != 0)
        {
            var answer = await next(call);
            await hub.SubmitResult(result);
            _repeated.SetResult(result.SubtaskId);
            return answer;
        }
        return await next(call);
    }

    internal async Task<(Guid LostLease, Guid RepeatedJob)> ProofAsync(CancellationToken ct)
    {
        if (_submissions != 4 || !_disconnected.Task.IsCompletedSuccessfully)
            throw new InvalidDataException("Expected one retransmission and one interrupted provider.");
        return (await _disconnected.Task, await _repeated.Task.WaitAsync(TimeSpan.FromSeconds(10), ct));
    }
}

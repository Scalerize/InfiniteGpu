using InfiniteGPU.Desktop.Services.Partitioning;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class CaptureConcurrencyTests
{
    private readonly CaptureCache _cache = new(8, TimeSpan.FromMinutes(30), TimeProvider.System);

    private Task<ValidatedExport> Request(Func<Task<ValidatedExport>> load, long limit = 8, string key = "a",
        CancellationToken ct = default) => _cache.GetOrCreateAsync(key, _cache.Generation, limit, load, ct);

    [Theory]
    [InlineData(3)]
    [InlineData(9)]
    public async Task OnlyOneOwnerPerKeyEvenWhenResultTooLargeToRetain(int bytes)
    {
        int launches = 0;
        var ready = new TaskCompletionSource<ValidatedExport>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ValidatedExport> Load()
        {
            Interlocked.Increment(ref launches);
            return ready.Task;
        }
        var group = Enumerable.Range(0, 9).Select(_ => Request(Load, bytes)).ToArray();
        using var cts = new CancellationTokenSource();
        var canceled = Request(Load, bytes, ct: cts.Token);
        var strict = Request(Load, 2);
        var other = await Request(() => Task.FromResult(new ValidatedExport([4])), key: "b");
        Assert.Equal(4, other.Graph[0]);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.All(group, call => Assert.False(call.IsCompleted));
        var result = new ValidatedExport(new byte[bytes]);
        ready.SetResult(result);
        Assert.All(await Task.WhenAll(group), item => Assert.Same(result, item));
        await Assert.ThrowsAsync<InvalidDataException>(() => strict);
        Assert.Equal(1, launches);
        if (bytes <= 8)
        {
            Assert.Same(result, await Request(Load));
            await Assert.ThrowsAsync<InvalidDataException>(() => Request(Load, 1));
            Assert.Equal(1, launches);
        }
        else
            Assert.Null(_cache.Find("a", bytes));
    }

    [Fact]
    public async Task AReplacementCanStartAfterCancellationOfTheFirstOwner()
    {
        using var cts = new CancellationTokenSource();
        var ready = new TaskCompletionSource<ValidatedExport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Request(() => ready.Task, ct: cts.Token);
        var next = Request(() => Task.FromResult(new ValidatedExport([2])));
        cts.Cancel();
        ready.SetResult(new([1]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(2, (await next).Graph[0]);
        Assert.Same(await next, _cache.Find("a", 8));
    }

    [Fact]
    public async Task ErrorsAreSharedOnlyWithinTheAttemptAndANewerBudgetCanRetry()
    {
        var ready = new TaskCompletionSource<ValidatedExport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Request(() => ready.Task, 1);
        var same = Request(() => throw new InvalidOperationException(), 1);
        var wider = Request(() => Task.FromResult(new ValidatedExport([2, 3])), 2);
        ready.SetResult(new([1, 2]));
        await Assert.ThrowsAsync<InvalidDataException>(() => first);
        await Assert.ThrowsAsync<InvalidDataException>(() => same);
        Assert.Equal(2, (await wider).Graph[0]);
        await Assert.ThrowsAsync<IOException>(() => Request(() => throw new IOException(), key: "b"));
        Assert.Null(_cache.Find("b", 8));
        Assert.Single((await Request(() => Task.FromResult(new ValidatedExport([1])), key: "b")).Graph);
    }

    [Fact]
    public async Task LogoutDiscardsWaitersLateExportsAndSnapshotsThatWereStillFetching()
    {
        long original = _cache.Generation;
        var ready = new TaskCompletionSource<ValidatedExport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Request(() => ready.Task);
        var waiting = Request(() => throw new InvalidOperationException());
        _cache.Clear();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _cache.GetOrCreateAsync("b", original,
            1, () => throw new InvalidOperationException(), CancellationToken.None));
        var fresh = await Request(() => Task.FromResult(new ValidatedExport([2])));
        ready.SetResult(new([1]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Same(fresh, _cache.Find("a", 8));
        Assert.Equal(2, fresh.Graph[0]);
    }
}

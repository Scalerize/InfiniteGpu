using InfiniteGPU.TestHost;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class NativeBatchTests
{
    private static readonly (bool, string, int)[] Cases =
        [(true, "One", 1), (false, "Two", 2), (true, "Three", 3), (false, "Four", 4)];

    [Fact]
    public async Task RunsTheWholeBatchThenOnlyTheFailures()
    {
        using var output = new StringWriter();
        var seen = new List<int>();
        int status = await NativeBatch.ExecuteAsync(Cases, true, null, (name, count) =>
        {
            seen.Add(count);
            if (name == "Three") throw new InvalidDataException();
            return Task.FromResult(name == "Two" ? 9 : 0);
        }, output, default);
        Assert.Equal(9, status);
        Assert.Equal([1, 2, 3, 4], seen.ToArray());
        Assert.Contains("Retry --oracles=Two,Three", output.ToString());
        seen.Clear();
        status = await NativeBatch.ExecuteAsync(Cases, true, "Two,Three", Record, output, default);
        Assert.Equal(0, status);
        Assert.Equal([2, 3], seen.ToArray());
        seen.Clear();
        Assert.Equal(0, await NativeBatch.ExecuteAsync(Cases, false, null, Record, output, default));
        Assert.Equal([1, 3], seen.ToArray());

        Task<int> Record(string _, int count)
        {
            seen.Add(count);
            return Task.FromResult(0);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("One,")]
    [InlineData("One,One")]
    [InlineData("One,Missing")]
    public async Task RejectsUnknownAndRepeatedNamesBeforeAnyWork(string input)
    {
        int calls = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeBatch.ExecuteAsync(Cases, true, input,
            (_, _) => Task.FromResult(++calls), TextWriter.Null, default));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ACancelledRunNeverStartsTheNextWorker()
    {
        using var stop = new CancellationTokenSource();
        int calls = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(() => NativeBatch.ExecuteAsync(Cases, true, null, (_, _) =>
        {
            ++calls;
            stop.Cancel();
            return Task.FromResult(0);
        }, TextWriter.Null, stop.Token));
        Assert.Equal(1, calls);
    }
}

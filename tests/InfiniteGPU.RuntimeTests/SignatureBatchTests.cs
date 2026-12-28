using InfiniteGPU.Compute.Operators;
using InfiniteGPU.TestHost;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class SignatureBatchTests
{
    [Fact]
    public void OneFailureDoesNotHideTheOtherSignaturesAndOnlyFailuresAreRetried()
    {
        var cases = OperationCatalog.Standard.Enumerate().Where(c => !c.IsExtension && c.Id.Domain == "aten")
            .Take(4).ToArray();
        using var root = new TestFolder();
        string first = Path.Combine(root.Path, "first");
        string second = Path.Combine(root.Path, "second");
        var proof = new SignatureEvidence(null, first, null);
        var visited = new List<int>();
        for (int i = 0; i < cases.Length; ++i)
        {
            proof.Verify(cases[i].Schema!, () =>
            {
                visited.Add(i);
                if (i is 0 or 2) throw new InvalidDataException("Mismatch in synthetic fixture.");
            });
        }
        var error = Assert.Throws<AggregateException>(() => proof.Complete("First"));
        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.Equal([0, 1, 2, 3], visited);
        Assert.Equal(4, proof.CasesRun);
        var records = File.ReadAllLines(Path.Combine(first, "First.tsv"));
        Assert.Equal(6, records.Length);
        Assert.StartsWith("Revision\t", records[0]);
        Assert.Equal("Signature\tStatus", records[1]);
        string retry = Path.Combine(root.Path, "retry.txt");
        File.WriteAllLines(retry, records.Skip(2).Select(row => row.Split('\t'))
            .Where(fields => fields[1] == "Failed").Select(fields => fields[0]));
        var again = new SignatureEvidence(null, second, retry);
        Assert.True(again.IsRetry);
        visited.Clear();
        for (int i = 0; i < cases.Length; ++i)
            again.Verify(cases[i].Schema!, () => visited.Add(i));
        again.Complete("Second");
        Assert.Equal([0, 2], visited);
        Assert.Equal(2, again.CasesRun);
        Assert.Empty(Directory.GetFiles(second, "*.json"));
        Assert.All(File.ReadAllLines(Path.Combine(second, "Second.tsv")).Skip(2),
            line => Assert.EndsWith("\tPassed", line));
        Assert.Throws<IOException>(() => again.Complete("Second"));
    }

    [Fact]
    public void APartialSelectionCannotMasqueradeAsThePublishedReport()
    {
        using var root = new TestFolder();
        var contract = OperationCatalog.Standard.Enumerate().First(c => !c.IsExtension);
        string retry = Path.Combine(root.Path, "selection.txt");
        foreach (var lines in new string[][] { [], ["unknown"], [contract.Id.ToString(), contract.Id.ToString()] })
        {
            File.WriteAllLines(retry, lines);
            Assert.Throws<InvalidDataException>(() => new SignatureEvidence(null, null, retry));
        }
        var batch = new SignatureEvidence(null, null, null);
        Assert.Throws<OperationCanceledException>(() =>
            batch.Verify(contract.Schema!, () => throw new OperationCanceledException()));
        Assert.Throws<InvalidDataException>(() => batch.Verify(contract.Schema!, () => { }));
    }

    private sealed class TestFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("InfiniteGPU-SignatureBatch-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}

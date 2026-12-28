using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.TestHost;

/// <summary>Collect all failures in one pass. Each exact revision/overload is retried as a unit,
/// including its reference, device executions, mutations, rejected forms and all input shapes.</summary>
public sealed partial class SignatureEvidence
{
    private static readonly Lazy<Dictionary<LibrarySchema, string>> Catalog = new(() =>
    {
        var ids = new Dictionary<LibrarySchema, string>(ReferenceEqualityComparer.Instance);
        foreach (var item in OperationCatalog.Standard.Enumerate())
            if (item.Schema != null) ids.Add(item.Schema, item.Id.ToString());
        return ids;
    });

    private static readonly Lazy<string> Revision = new(() =>
    {
        var mappings = Catalog.Value.Select(entry =>
        {
            var schema = entry.Key;
            var kind = schema.Domain == "aten" ? AtenOperations.AdapterName(schema) : OnnxOperations.AdapterName(schema);
            return $"{entry.Value}={kind}";
        }).Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', mappings))));
    });

    private readonly string? _batch;
    private readonly HashSet<string>? _selection;
    private readonly HashSet<string> _covered = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Exception> _failures = new(StringComparer.Ordinal);

    public bool IsRetry => _selection != null;
    public int CasesRun => _covered.Count;

    private static HashSet<string>? ReadSelection(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var known = Catalog.Value.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var id in File.ReadLines(path))
            if (!known.Contains(id) || !ids.Add(id))
                throw new InvalidDataException($"Unknown or repeated signature in the retry list: {id}.");
        if (ids.Count == 0) throw new InvalidDataException("A retry requires at least one signature.");
        return ids;
    }

    public void Verify(LibrarySchema schema, Action execute)
    {
        string id = Catalog.Value[schema];
        if (_selection != null && !_selection.Contains(id)) return;
        if (!_covered.Add(id)) throw new InvalidDataException($"Duplicate signature case: {id}.");
        int begin = _rows.Count;
        try
        {
            execute();
            if (_ids.Count == 0) return;
            CheckPrevious();
            if (_rows.Count == begin) throw new InvalidDataException("Missing execution evidence.");
            for (int i = begin; i < _rows.Count; ++i)
            {
                if (_rows[i].Signature != id) throw new InvalidDataException("Evidence for a different signature.");
                if (_rows[i].Status == "Mismatch")
                    throw new InvalidDataException($"Numerical mismatch in {_rows[i].Provider}, sample {_rows[i].Sample}.");
            }
        }
        catch (Exception ex) when (MayContinue(ex))
        {
            _failures.Add(id, new InvalidDataException($"{id}: {ex.Message}", ex));
            _rows.RemoveRange(begin, _rows.Count - begin);
            _timings?.RemoveAll(sample => sample.Row.Signature == id);
            _start = begin;
            _signature = null;
            _sample = 0;
        }
    }

    public static bool MayContinue(Exception error) => error is not
        (OperationCanceledException or OutOfMemoryException or StackOverflowException or AccessViolationException);

    private void FinishBatch(string suite)
    {
        if (suite.Length is < 1 or > 100 || !suite.All(char.IsAsciiLetterOrDigit))
            throw new InvalidDataException("Invalid signature evidence suite name.");
        WriteTimings(suite);
        if (!string.IsNullOrEmpty(_batch) && _covered.Count > 0)
        {
            Directory.CreateDirectory(_batch);
            string file = Path.Combine(_batch, suite + ".tsv");
            using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream);
            writer.WriteLine("Revision\t" + Revision.Value);
            writer.WriteLine("Signature\tStatus");
            foreach (string id in _covered.Order(StringComparer.Ordinal))
                writer.WriteLine(id + (_failures.ContainsKey(id) ? "\tFailed" : "\tPassed"));
        }
        if (_failures.Count != 0)
            throw new AggregateException($"{suite}: {_failures.Count} failed of {_covered.Count} executed.",
                _failures.Values);
    }
}

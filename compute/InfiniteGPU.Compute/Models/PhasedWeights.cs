using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.Compute.Models;

/// <summary>Private decoder-side view. A phase is identified only by its ordinal.
/// All opened handles are released before asking the host to replace the file.</summary>
public sealed partial class PhasedWeights : IWeights, IDisposable
{
    private readonly string _directory;
    private readonly WeightPhasePlan _plan;
    private readonly Action<int, CancellationToken> _replace;
    private readonly SafeTensorArchive _fixed;
    private readonly string? _sharedEmbedding;
    private readonly Dictionary<string, IMatrixRows> _readers = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private SafeTensorArchive? _current;
    private int _index = -1;
    private bool _disposed;

    public PhasedWeights(string directory, StageDefinition definition, long capacity,
        Action<int, CancellationToken> replace)
    {
        ArgumentNullException.ThrowIfNull(replace);
        _directory = Path.GetFullPath(directory);
        _plan = new(definition, capacity);
        if (definition.First && definition.Projects && definition.Config.TieWordEmbeddings)
            _sharedEmbedding = WeightLayout.Tokens(definition.Config.Shape);
        _replace = replace;
        _fixed = new SafeTensorArchive(_directory);
        if (_fixed.Tensors.Count != _plan.Permanent.Length)
            throw new InvalidDataException("Invalid fixed weight assignment.");
        foreach (var t in _plan.Permanent) _fixed.Resolve(t.Name).Validate(t);
    }

    public WeightSlice Resolve(string name) => _fixed.Resolve(name);
    public bool Deferred(string name) => _plan.Part(name) != WeightPhasePlan.Fixed;

    public IMatrixRows? Projection(TensorShape t, GgmlProjectionWorkspace? workspace)
    {
        if (!_plan.IsMatrix(t.Name)) return null;
        var source = new ProjectionRows(this, t, _plan.Part(t.Name), workspace);
        return _plan.RowsFor(t.Name) is { } rows ? new IntervalRows(source, rows, t.Name == _sharedEmbedding) : source;
    }

    internal IMatrixRows Expert(TensorShape t, int index)
    {
        var rows = _plan.RowsFor(t.Name);
        if (rows == null) return new ProjectionRows(this, t, _plan.Part(t.Name), null, index);
        return new ProjectionRows(this, t, rows.Part(index), null, index % rows.Height);
    }

    internal int ExpertPart(string gate, int expert) =>
        _plan.RowsFor(gate)?.Part(expert) ?? _plan.Part(gate);

    /// <summary>Visit every group, even when the router selected none of its experts.</summary>
    internal void VisitExpert(string gate, int expert, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int index = ExpertPart(gate, expert);
        if (index == WeightPhasePlan.Fixed) return;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Activate(index, ct);
        }
    }

    // Acquiring once per operation retains SIMD, direct BF16 and the calibrated
    // activation scale of the real reader. Autograd may replay on a different thread.
    public static Lease Open(IMatrixRows source, CancellationToken ct) =>
        source is ProjectionRows rows ? rows.Owner.Acquire(rows, ct) : new(source, null);

    public readonly ref struct Lease
    {
        private readonly Lock? _gate;
        private readonly bool _temporary;
        public IMatrixRows Rows { get; }
        internal Lease(IMatrixRows rows, Lock? gate, bool temporary = false) =>
            (Rows, _gate, _temporary) = (rows, gate, temporary);
        public void Dispose()
        {
            try { if (_temporary) Rows.Dispose(); }
            finally { _gate?.Exit(); }
        }
    }

    private Lease Acquire(ProjectionRows projection, CancellationToken ct,
        WeightPhasePlan.RowPlan? interval = null, int phase = -1)
    {
        ct.ThrowIfCancellationRequested();
        _gate.Enter();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            int index = interval == null ? projection.Index : phase;
            Activate(index, ct);
            bool temporary = projection.Expert >= 0;
            if (temporary || !_readers.TryGetValue(projection.Name, out var matrix))
            {
                matrix = projection.Create(_current!);
                int height = interval == null ? projection.Rows : interval.HeightAt(index);
                if (matrix.Rows != height || matrix.Columns != projection.Columns ||
                    matrix.Transposed != projection.Transposed)
                {
                    matrix.Dispose();
                    throw new InvalidDataException("The phase changed a projection's logical shape.");
                }
                if (!temporary) _readers.Add(projection.Name, matrix);
            }
            return new(matrix, _gate, temporary);
        }
        catch
        {
            _gate.Exit();
            throw;
        }
    }

    private void Activate(int index, CancellationToken ct)
    {
        if (_index == index) return;
        CloseCurrent();
        var expected = index < _plan.Groups.Length ? _plan.Groups[index] : _plan.Find(index).Shapes(index);
        _replace(index, ct);
        ct.ThrowIfCancellationRequested();
        _current = SafeTensorArchive.ReadPhase(_directory, expected);
        _index = index;
    }

    private void CloseCurrent()
    {
        foreach (var reader in _readers.Values) reader.Dispose();
        _readers.Clear();
        _current = null;
        _index = -1;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CloseCurrent();
        }
    }
}

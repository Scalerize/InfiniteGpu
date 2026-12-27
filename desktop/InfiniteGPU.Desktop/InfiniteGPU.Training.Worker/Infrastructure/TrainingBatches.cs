using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniteGPU.Training.Infrastructure;

/// <summary>Reads one local mini-batch from disk directly into contiguous ORT tensors in model input order.</summary>
internal sealed class TrainingBatches : IDisposable
{
    private readonly FileStream[] _sources;
    private readonly TrainingTensor[] _tensors;
    private readonly OrtValue[] _values;
    private int _currentCount;

    // Targets are graph inputs when the objective needs them. A scalar objective
    // computed from a single input is a valid training graph.
    internal static bool ValidInputCount(TrainingJob job, int maximum) => job.ShardIndex == -1
        ? job.Tensors.Length == 0 && job.Round.Workers.Count == job.ShardCount
        : job.Tensors.Length > 0 && job.Tensors.Length <= maximum && job.Round.Workers.Count == 0;

    public TrainingBatches(string workspace, TrainingJob job, IReadOnlyList<string> modelNames,
        int samples, int maxBatchBytes)
    {
        if (job.Tensors.Length != modelNames.Count)
            throw new InvalidDataException("Input and label tensors must match the graph inputs.");

        _sources = new FileStream[modelNames.Count];
        _tensors = new TrainingTensor[modelNames.Count];
        _values = new OrtValue[modelNames.Count];
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < job.Tensors.Length; ++i)
        {
            var name = job.Tensors[i].Name;
            if (string.IsNullOrWhiteSpace(name) || !positions.TryAdd(name, i))
                throw new InvalidDataException("Every training input must have a unique name.");
        }

        try
        {
            VerifyBudget(job, samples, maxBatchBytes);
            for (var i = 0; i < modelNames.Count; ++i)
            {
                if (!positions.TryGetValue(modelNames[i], out var index))
                    throw new InvalidDataException("The graph requires a named input that was not supplied.");

                var spec = _tensors[i] = job.Tensors[index];
                long bytes = TensorBytes(spec);
                var path = Path.Combine(workspace, TrainingFiles.Tensor(index));
                _sources[i] = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 1, FileOptions.SequentialScan);
                if (_sources[i].Length != bytes)
                    throw new InvalidDataException("Training data is truncated or contains extra rows.");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static void VerifyBudget(TrainingJob job, int samples, int maxBatchBytes)
    {
        if (samples < 1 || job.BatchSize < 0 || !job.Tensors.Any(t => t is { Shared: false }))
            throw new InvalidDataException("A training batch requires examples.");
        long batchBytes = 0;
        int rows = job.BatchSize == 0 ? samples : Math.Min(samples, job.BatchSize);
        foreach (var spec in job.Tensors)
        {
            long bytes = TensorBytes(spec);
            if (!spec.Shared && spec.Dimensions[0] != samples)
                throw new InvalidDataException("Training tensor does not match the shard.");
            batchBytes = checked(batchBytes + (spec.Shared ? bytes : bytes / samples * rows));
            if (batchBytes > maxBatchBytes)
                throw new InvalidOperationException("Training batch exceeds Training:MaxBatchBytes.");
        }
    }

    internal static long TensorBytes(TrainingTensor tensor)
    {
        if (tensor?.Dimensions is not { Length: <= 32 } shape || !tensor.Shared && shape.Length == 0)
            throw new InvalidDataException("Invalid training tensor rank.");
        long elements = 1;
        foreach (long axis in shape)
        {
            if (axis < 1) throw new InvalidDataException("Invalid training tensor dimension.");
            elements = checked(elements * axis);
        }
        if (elements > Array.MaxLength) throw new InvalidDataException("Training tensor is too large.");
        return checked(elements * GetElementSize((TensorElementType)tensor.ElementType));
    }

    internal static int GetElementSize(TensorElementType type) => type switch
    {
        TensorElementType.Float or TensorElementType.Int32 or TensorElementType.UInt32 => 4,
        TensorElementType.Int64 or TensorElementType.Double or TensorElementType.UInt64 => 8,
        TensorElementType.Int16 or TensorElementType.UInt16 or TensorElementType.Float16 or TensorElementType.BFloat16 => 2,
        TensorElementType.Int8 or TensorElementType.UInt8 or TensorElementType.Bool => 1,
        _ => throw new NotSupportedException("Unsupported training tensor type.")
    };

    internal void Rewind()
    {
        for (int i = 0; i < _sources.Length; ++i)
            if (!_tensors[i].Shared) _sources[i].Position = 0;
    }

    internal IReadOnlyCollection<OrtValue> Read(int count)
    {
        if (count != _currentCount)
        {
            for (var i = 0; i < _tensors.Length; ++i)
            {
                var tensor = _tensors[i];
                if (tensor.Shared && _values[i] != null) continue;
                _values[i]?.Dispose();
                var shape = tensor.Dimensions.ToArray();
                if (!tensor.Shared) shape[0] = count;
                _values[i] = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance,
                    (TensorElementType)tensor.ElementType, shape);
                if (tensor.Shared) _sources[i].ReadExactly(_values[i].GetTensorMutableRawData());
            }
            _currentCount = count;
        }
        for (var i = 0; i < _sources.Length; ++i)
            if (!_tensors[i].Shared) _sources[i].ReadExactly(_values[i].GetTensorMutableRawData());
        return _values;
    }

    public void Dispose()
    {
        foreach (var value in _values) value?.Dispose();
        foreach (var stream in _sources) stream?.Dispose();
    }
}

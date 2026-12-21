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
            long batchBytes = 0;
            var rows = job.BatchSize == 0 ? samples : Math.Min(samples, job.BatchSize);
            for (var i = 0; i < modelNames.Count; ++i)
            {
                if (!positions.TryGetValue(modelNames[i], out var index))
                    throw new InvalidDataException("The graph requires a named input that was not supplied.");

                var spec = _tensors[i] = job.Tensors[index];
                var dimensions = spec.Dimensions;
                if (dimensions is not { Length: > 0 and <= 32 } || dimensions[0] != samples)
                    throw new InvalidDataException("Training tensor does not match the shard.");

                long rowBytes = GetElementSize((TensorElementType)spec.ElementType);
                for (var axis = 1; axis < dimensions.Length; ++axis)
                {
                    if (dimensions[axis] < 1)
                        throw new InvalidDataException("Empty tensor dimension.");
                    rowBytes = checked(rowBytes * dimensions[axis]);
                }
                batchBytes = checked(batchBytes + rowBytes * rows);
                if (batchBytes > maxBatchBytes)
                    throw new InvalidOperationException("Training batch exceeds Training:MaxBatchBytes.");

                var path = Path.Combine(workspace, TrainingFiles.Tensor(index));
                _sources[i] = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 1, FileOptions.SequentialScan);
                if (_sources[i].Length != checked(rowBytes * samples))
                    throw new InvalidDataException("Training data is truncated or contains extra rows.");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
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
        foreach (var source in _sources)
            source.Position = 0;
    }

    internal IReadOnlyCollection<OrtValue> Read(int count)
    {
        if (count != _currentCount)
        {
            for (var i = 0; i < _tensors.Length; ++i)
            {
                _values[i]?.Dispose();
                var tensor = _tensors[i];
                var shape = tensor.Dimensions.ToArray();
                shape[0] = count;
                _values[i] = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance,
                    (TensorElementType)tensor.ElementType, shape);
            }
            _currentCount = count;
        }
        for (var i = 0; i < _sources.Length; ++i)
            _sources[i].ReadExactly(_values[i].GetTensorMutableRawData());
        return _values;
    }

    public void Dispose()
    {
        foreach (var value in _values) value?.Dispose();
        foreach (var stream in _sources) stream?.Dispose();
    }
}

using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal sealed partial class AdapterSet
{
    // Private pipe only. A failed initialization closes the entire stage before it becomes ready.
    // Split even a single factor into bounded device copies. CPU tensors need no second buffer.
    internal void Transfer(StageDefinition stage, Stream pipe, bool restore, CancellationToken ct)
    {
        using var disabled = no_grad();
        var layout = new AdapterCheckpoint(stage);
        if (layout.Matrices.Length != _parameters.Count) throw new InvalidDataException("Unexpected adapter factors.");
        if (restore) layout.ReadHeader(pipe);
        else layout.WriteHeader(pipe);
        float bound = 0;
        const int elements = PipelinePlanner.ConversionBufferBytes / sizeof(float);
        foreach (var matrix in layout.Matrices)
        {
            using var scope = NewDisposeScope();
            var parameter = _parameters[matrix.Name];
            if (parameter.size(0) != matrix.Rows || parameter.size(1) != matrix.Columns || !parameter.is_contiguous())
                throw new InvalidDataException("Unexpected adapter layout.");
            var values = parameter.view(-1);
            long count = parameter.numel();
            for (long first = 0; first < count; first += elements)
            {
                ct.ThrowIfCancellationRequested();
                using var tile = NewDisposeScope();
                long length = Math.Min(elements, count - first);
                var part = values.narrow(0, first, length);
                var data = part.is_cpu() ? part : restore ? empty(length, ScalarType.Float32, CPU) : part.cpu();
                if (restore)
                {
                    pipe.ReadExactly(data.bytes);
                    bound = Math.Max(bound, Magnitude(data.bytes));
                    if (!part.is_cpu()) part.copy_(data);
                }
                else pipe.Write(data.bytes);
            }
            if (restore) parameter.grad = null;
        }
        if (restore)
        {
            _parameterBound = bound;
            _preparedNorm = 0;
        }
        else pipe.Flush();
    }

    private static float Magnitude(ReadOnlySpan<byte> bytes)
    {
        var values = MemoryMarshal.Cast<byte, float>(bytes);
        var maximum = Vector<float>.Zero;
        var batches = MemoryMarshal.Cast<float, Vector<float>>(values);
        foreach (var batch in batches)
        {
            if (!Vector.EqualsAll(Vector.AsVectorInt32(Vector.IsFinite(batch)), Vector<int>.AllBitsSet))
                throw new InvalidDataException("Non-finite adapter parameter.");
            maximum = Vector.Max(maximum, Vector.Abs(batch));
        }
        float bound = 0;
        for (int j = 0; j < Vector<float>.Count; j++) bound = Math.Max(bound, maximum[j]);
        foreach (float x in values[(batches.Length * Vector<float>.Count)..])
        {
            if (!float.IsFinite(x)) throw new InvalidDataException("Non-finite adapter parameter.");
            bound = Math.Max(bound, Math.Abs(x));
        }
        return bound;
    }
}

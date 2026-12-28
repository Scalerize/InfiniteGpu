using System.Security.Cryptography;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Concrete argument descriptors valid only for this callback. The cache keeps a digest
/// of the descriptors, never a borrowed Python handle, tensor value or user payload.</summary>
internal sealed class FxArguments
{
    internal string Signature { get; }
    internal ModelEnvironment? Environment { get; }
    internal int[]? TensorKeys { get; }
    internal TensorMetadata?[] Metadata { get; }
    internal DimensionNames?[] Dimensions { get; }
    internal nint[] Scalars { get; }
    internal Dictionary<int, byte[]>? Predicates { get; }

    internal FxArguments(Frame frame, nint torch, nint args, ScalarDispatcher numbers, CancellationToken token,
        ReadOnlySpan<TensorInspection> inspect = default, EnvironmentRead observations = EnvironmentRead.None)
    {
        int count = Frame.Count(args);
        if (count > Runtime.TensorRegion.MaximumInputs) throw new InvalidDataException("Too many FX parameters.");
        var codec = new Tensors(frame, torch);
        if (!inspect.IsEmpty && inspect.Length != count) throw new InvalidDataException("Incorrect input descriptor count.");
        Dictionary<nint, int>? storage = null;
        int remaining = TensorPredicates.MaximumInputBytes;
        Metadata = new TensorMetadata?[count];
        Dimensions = new DimensionNames?[count];
        Scalars = new nint[count];
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        // Wrapped numeric scalars follow the sender's live default dtype. A cached plan
        // specialized for a different default cannot be reused for identical tensor shapes.
        writer.Write((int)numbers.DefaultType(frame));
        Dictionary<nint, int>? aliases = null;
        if ((observations & EnvironmentRead.TensorKeys) != 0)
        {
            aliases = [];
            TensorKeys = new int[count];
        }
        if (observations != EnvironmentRead.None)
        {
            var current = numbers.Capture(frame, observations);
            Environment = current;
            writer.Write((int)current.Observed);
            writer.Write((int)current.Enabled);
            writer.Write(current.CpuCapability ?? "");
            writer.Write((int?)current.CpuAutocast ?? -1);
            writer.Write((int?)current.DeviceAutocast ?? -1);
        }
        writer.Write(count);
        for (int i = 0; i < count; ++i)
        {
            token.ThrowIfCancellationRequested();
            var value = frame.Item(args, i);
            if (codec.IsTensor(value))
            {
                if (aliases != null)
                {
                    if (!aliases.TryGetValue(value, out int first)) aliases.Add(value, first = i);
                    TensorKeys![i] = first;
                    writer.Write(first);
                }
                var required = inspect.IsEmpty ? TensorInspection.None : inspect[i];
                if (required.HasFlag(TensorInspection.Storage)) storage ??= [];
                var layout = Metadata[i] = codec.Metadata(value, required, storage);
                if (required.HasFlag(TensorInspection.Predicate))
                {
                    if (layout.IsCoo || layout.Conjugated || layout.Specification.IsAffineQuantized)
                        throw new NotSupportedException("Unsupported predicate storage.");
                    var data = codec.Read(value, ref remaining).Data;
                    (Predicates ??= []).Add(i, data);
                    writer.Write(SHA256.HashData(data));
                }
                writer.Write(true);
                writer.Write((int)layout.Specification.Type);
                writer.Write(layout.Conjugated);
                writer.Write(layout.Specification.IsAffineQuantized);
                if (layout.Specification.IsAffineQuantized) writer.Write(layout.Specification.ChannelAxis ?? -1);
                if (layout.Quantization is { } affine)
                {
                    writer.Write(affine.Scale);
                    writer.Write(affine.ZeroPoint);
                }
                writer.Write(layout.StorageOffset);
                writer.Write((ushort)required);
                if (layout.Status is { } status)
                {
                    if (status.Pinned.HasValue) writer.Write(status.Pinned.Value);
                    if (status.Leaf.HasValue) writer.Write(status.Leaf.Value);
                    if (status.OutputNumber.HasValue) writer.Write(status.OutputNumber.Value);
                    if (status.Inference.HasValue) writer.Write(status.Inference.Value);
                    if (status.ZeroTensor.HasValue) writer.Write(status.ZeroTensor.Value);
                    if (status.Version.HasValue) writer.Write(status.Version.Value);
                    if (status.RetainsGradient.HasValue) writer.Write(status.RetainsGradient.Value);
                    if (status.RequiresGradient.HasValue) writer.Write(status.RequiresGradient.Value);
                }
                if (layout.StorageGroup is int group)
                {
                    writer.Write(group);
                    writer.Write(layout.StorageElements!.Value);
                }
                if (layout.Coalesced.HasValue) writer.Write(layout.Coalesced.Value);
                if (required.HasFlag(TensorInspection.Negative)) writer.Write(layout.Negative);
                if (layout.Element is { } element)
                {
                    // Specializations may contain this value as a typed literal.
                    // Preserve integer precision and signed zero in the local key.
                    if (element.Type == ScalarType.Int64) writer.Write(element.Integer);
                    else
                    {
                        writer.Write(element.Number.Real);
                        writer.Write(element.Number.Imaginary);
                    }
                }
                writer.Write(layout.SparseAxes);
                if (layout.IsCoo) writer.Write(layout.StoredEntries);
                writer.Write(layout.Specification.Dimensions.Length);
                foreach (long axis in layout.Specification.Dimensions) writer.Write(axis);
                foreach (long stride in layout.Strides) writer.Write(stride);
                var shape = layout.Specification.Dimensions.AsSpan();
                var axes = Dimensions[i] = layout.IsCoo || layout.Specification.IsAffineQuantized
                    ? new DimensionNames(new string?[shape.Length], shape)
                    : FxDimensions.Read(frame, value, shape);
                writer.Write(axes.Named);
                if (axes.Named)
                    foreach (var name in axes.Labels) writer.Write(name ?? "");
            }
            else
            {
                var scalar = numbers.Read(frame, value);
                Scalars[i] = value;
                writer.Write(false);
                writer.Write((int)scalar.Type);
                switch (scalar.Type)
                {
                    case ScalarType.Int64: writer.Write(scalar.Integer); break;
                    case ScalarType.Bool: writer.Write(scalar.Boolean); break;
                    case ScalarType.Float64: writer.Write(scalar.Real); break;
                    default: throw new NotSupportedException("Unsupported FX parameter.");
                }
            }
        }
        writer.Flush();
        Signature = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }
}

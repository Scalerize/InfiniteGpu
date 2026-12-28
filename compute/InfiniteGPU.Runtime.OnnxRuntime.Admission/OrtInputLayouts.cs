using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using global::Onnx;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

/// <summary>Read bounded planning metadata from runtime tensors. The graph library owns no runtime objects.</summary>
internal static class OrtInputLayouts
{
    extension(TensorLayout)
    {
        internal static Dictionary<string, TensorLayout> ReadInputs(IReadOnlyList<NamedOnnxValue> inputs)
        {
            ArgumentNullException.ThrowIfNull(inputs);
            var result = new Dictionary<string, TensorLayout>(inputs.Count, StringComparer.Ordinal);
            foreach (var item in inputs)
            {
                var value = item.Value switch
                {
                    Tensor<float> t => Read(1, t),
                    Tensor<byte> t => Read(2, t),
                    Tensor<sbyte> t => Read(3, t),
                    Tensor<ushort> t => Read(4, t),
                    Tensor<short> t => Read(5, t),
                    Tensor<int> t => Read(6, t),
                    Tensor<long> t => Read(7, t),
                    Tensor<bool> t => Read(9, t),
                    Tensor<Float16> t => Read(10, t),
                    Tensor<double> t => Read(11, t),
                    Tensor<uint> t => Read(12, t),
                    Tensor<ulong> t => Read(13, t),
                    Tensor<BFloat16> t => Read(16, t),
                    _ => throw new NotSupportedException("Only fixed-width ONNX numeric and boolean input tensors can be partitioned.")
                };
                if (string.IsNullOrWhiteSpace(item.Name) || !result.TryAdd(item.Name, value))
                    throw new ArgumentException("Input names must be nonempty and unique.", nameof(inputs));
            }
            return result;

            static TensorLayout Read<T>(int type, Tensor<T> tensor)
            {
                var shape = tensor.Dimensions;
                var dimensions = new long[shape.Length];
                for (int i = 0; i < shape.Length; i++) dimensions[i] = shape[i];
                long[]? integers = null;
                if (shape.Length <= 1 && type is 6 or 7 or 9 && tensor.Length <= TensorLayout.MaxRank)
                {
                    integers = new long[(int)tensor.Length];
                    for (int i = 0; i < integers.Length; i++)
                        integers[i] = tensor switch
                        {
                            Tensor<int> ints => ints.GetValue(i),
                            Tensor<bool> flags => flags.GetValue(i) ? 1 : 0,
                            _ => ((Tensor<long>)(object)tensor).GetValue(i)
                        };
                }
                double[]? reals = null;
                if (shape.Length <= 1 && type is 1 or 11 && tensor.Length <= TensorLayout.MaxRank)
                {
                    reals = new double[(int)tensor.Length];
                    for (int i = 0; i < reals.Length; i++)
                        reals[i] = tensor is Tensor<float> values ? values.GetValue(i) : ((Tensor<double>)(object)tensor).GetValue(i);
                }
                // Only a short vector can prove a common quantization zero point.
                // Keep the predicate separate from shape/axis constants.
                bool uniform = shape.Length == 1 && tensor.Length is > 1 and <= TensorLayout.MaxMetadataVectorBytes &&
                    (tensor switch
                    {
                        Tensor<byte> bytes => Uniform(bytes),
                        Tensor<sbyte> signed => Uniform(signed),
                        _ => false
                    });
                return new(type, dimensions, integers, reals)
                    { UniformByteVector = uniform, Regions = Inspect(tensor) };
            }

            static bool Uniform<T>(Tensor<T> vector) where T : IEquatable<T>
            {
                T first = vector.GetValue(0);
                for (int i = 1; i < vector.Length; ++i)
                    if (!first.Equals(vector.GetValue(i))) return false;
                return true;
            }
        }
    }

    private static RegionBounds? Inspect<T>(Tensor<T> tensor)
    {
        if (tensor.Dimensions is not [> 0 and <= RegionBounds.MaximumRegions, 4]) return null;
        return tensor switch
        {
            Tensor<float> values => RegionBounds.Read((int)values.Length, values, static (data, i) => data.GetValue(i)),
            Tensor<double> values => RegionBounds.Read((int)values.Length, values, static (data, i) => data.GetValue(i)),
            _ => null
        };
    }

    extension(ImageDecoderPlan)
    {
        internal static Dictionary<string, TensorLayout> ReadInputs(ModelProto model, IReadOnlyList<NamedOnnxValue> inputs,
            CancellationToken token)
        {
            var layouts = TensorLayout.ReadInputs(inputs);
            ImageDecoderPlan.Create(model, token)?.Describe(inputs, layouts);
            return layouts;
        }
    }

    internal static void Describe(this ImageDecoderPlan plan, IReadOnlyList<NamedOnnxValue> inputs, Dictionary<string, TensorLayout> layouts,
        IReadOnlySet<string>? undecodable = null)
    {
        foreach (var input in inputs)
        {
            if (!plan.Streams.Contains(input.Name)) continue;
            if (input.Value is not DenseTensor<byte> { Rank: 1, IsReversedStride: false } stream) throw ImageDecoderPlan.Unsupported();
            var size = ImageBounds.Encoded(stream.Buffer.Span);
            layouts[input.Name] = layouts[input.Name] with
            {
                EncodedImage = undecodable?.Contains(input.Name) == true ? default(RasterExtent) : size
            };
        }
    }
}

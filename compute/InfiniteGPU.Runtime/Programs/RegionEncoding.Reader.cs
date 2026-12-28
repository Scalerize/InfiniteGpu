using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class RegionEncoding
{
    private sealed partial class Reader(BinaryReader data, int maxSteps, int maxPorts, long memory, CancellationToken token)
    {
        private int _remaining = maxSteps;
        private int _depth;
        private int _nesting;

        internal TensorRegion Graph(int implicitInputs = 0)
        {
            token.ThrowIfCancellationRequested();
            if (++_depth > MaximumDepth) throw Invalid();
            var phase = Choice<RegionPhase>();
            int ports = Count(maxPorts), steps = Count(_remaining), results = Count(maxPorts);
            if (!TensorRegion.ValidSize(ports, steps, results)) throw Invalid();
            _remaining -= steps;
            var inputs = new TensorSpec[ports];
            for (int i = 0; i < ports; ++i)
            {
                var type = Choice<ScalarType>();
                inputs[i] = new(type, Longs(MaximumRank), Boolean(), OptionalInt());
            }
            var body = new RegionStep[steps];
            for (int i = 0; i < steps; ++i)
            {
                token.ThrowIfCancellationRequested();
                int size = Count(TensorRegion.MaximumInputs);
                var arguments = ImmutableArray.CreateBuilder<int>(size);
                Require(size * sizeof(ushort));
                for (int n = 0; n < size; n++) arguments.Add(Count(ports + i - 1));
                var operation = Operation() ?? throw Invalid();
                body[i] = new(operation, arguments.MoveToImmutable()) { SourceIndex = i };
            }
            var outputs = new int[results];
            for (int i = 0; i < results; ++i) outputs[i] = Count(ports + steps - 1);
            var region = new TensorRegion(inputs, body, outputs, memory, token) { Phase = phase };
            if (region.Values.Any(x => x.Dimensions.Length > MaximumRank)) throw Invalid();
            region.ValidateReachability(implicitInputs);
            --_depth;
            return region;
        }

        private PortableOperation? Operation()
        {
            byte code = data.ReadByte();
            if (code == 0) return null;
            if (++_nesting > MaximumDepth + 4 || !Decoders.TryGetValue(code, out var entry)) throw Invalid();
            var operation = entry.Read(this);
            --_nesting;
            return operation;
        }

        internal T? Nested<T>() where T : PortableOperation
        {
            var op = Operation();
            return op == null ? null : op as T ?? throw Invalid();
        }

        private int Count(int maximum)
        {
            int value = data.ReadUInt16();
            return value <= maximum ? value : throw Invalid();
        }

        private void Require(int bytes)
        {
            if (bytes < 0 || bytes > data.BaseStream.Length - data.BaseStream.Position) throw Invalid();
        }

        internal bool Boolean() => data.ReadByte() switch { 0 => false, 1 => true, _ => throw Invalid() };
        internal float Single() => data.ReadSingle();
        internal double Double() => data.ReadDouble();
        internal int Int() => data.ReadInt32();
        internal long Long() => data.ReadInt64();
        internal int? OptionalInt() => Boolean() ? Int() : null;
        internal long? OptionalLong() => Boolean() ? Long() : null;
        internal float? OptionalFloat() => Boolean() ? Single() : null;
        internal ScalarType? OptionalType() => Boolean() ? Choice<ScalarType>() : null;

        internal T Choice<T>() where T : struct, Enum
        {
            int ordinal = data.ReadUInt16();
            var value = (T)Enum.ToObject(typeof(T), ordinal);
            if (typeof(T) == typeof(DetectionInputs) ? ordinal > 7 : !Enum.IsDefined(value)) throw Invalid();
            return value;
        }

        internal long[] Longs(int maximum = TensorLiteral.MaximumElements)
        {
            int size = Count(maximum);
            Require(size * sizeof(long));
            var values = new long[size];
            for (int i = 0; i < size; ++i) values[i] = Long();
            return values;
        }

        internal int[] Integers()
        {
            int size = Count(TensorLiteral.MaximumElements);
            Require(size * sizeof(int));
            var values = new int[size];
            for (int i = 0; i < size; ++i) values[i] = Int();
            return values;
        }

        internal long[] Axes() => Array.ConvertAll(Integers(), static value => (long)value);

        internal byte[] Bytes(int maximum = MaximumBytes)
        {
            int size = Count(maximum);
            Require(size);
            return data.ReadBytes(size);
        }

        internal string Text() => Utf8.GetString(Bytes(4096));

        internal RecurrentPorts Ports() => new(Boolean(), Boolean(), Boolean(), Boolean(), Boolean());
    }
}

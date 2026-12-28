using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Closed, little-endian description of an admitted compute program. Only the
/// constructors below can be called. No assembly names, runtime types, functions, object
/// references or executable payloads are accepted. Compilation always validates the IR again.</summary>
internal static partial class RegionEncoding
{
    internal const int MaximumBytes = 48 << 10;
    private const int MaximumDepth = 8;
    private const int MaximumRank = Contracts.Models.RegionProgramLimits.Rank;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Entry(byte Code, Action<Writer, PortableOperation> Write, Func<Reader, PortableOperation> Read);
    private static readonly FrozenDictionary<Type, Entry> Encoders;
    private static readonly FrozenDictionary<byte, Entry> Decoders;

    static RegionEncoding()
    {
        var entries = new Dictionary<Type, Entry>();
        RegisterLayers(entries);
        RegisterLayout(entries);
        RegisterStatistics(entries);
        RegisterMath(entries);
        RegisterSpatial(entries);
        RegisterSpecial(entries);
        Encoders = entries.ToFrozenDictionary();
        Decoders = entries.Values.ToFrozenDictionary(item => item.Code);
    }

    private static void Add<T>(Dictionary<Type, Entry> entries, byte code, Action<Writer, T> encode,
        Func<Reader, T> decode) where T : PortableOperation =>
        entries.Add(typeof(T), new(code, (w, op) => encode(w, (T)op), r => decode(r)));

    internal static byte[] Encode(TensorRegion region, int maxSteps, int maxPorts, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Utf8, true);
        new Writer(writer, maxSteps, maxPorts, token).Graph(region);
        return buffer.ToArray();
    }

    internal static TensorRegion Decode(byte[] program, int maxSteps, int maxPorts, long memory, CancellationToken token)
    {
        if (program.Length is 0 or > MaximumBytes || maxSteps < 1 || maxPorts < 1 || memory < 1) throw Invalid();
        using var buffer = new MemoryStream(program, writable: false);
        using var reader = new BinaryReader(buffer, Utf8, true);
        var graph = new Reader(reader, maxSteps, maxPorts, memory, token).Graph();
        if (buffer.Position != buffer.Length) throw Invalid();
        return graph;
    }

    internal static bool Registered(Type type) => Encoders.ContainsKey(type);

    private static InvalidDataException Invalid() => new("Invalid or oversized common region program.");

    private sealed partial class Writer(BinaryWriter data, int maxSteps, int maxPorts, CancellationToken token)
    {
        private int _remaining = maxSteps;
        private int _depth;

        internal void Graph(TensorRegion region, int implicitInputs = 0)
        {
            token.ThrowIfCancellationRequested();
            if (++_depth > MaximumDepth || region.InputCount > maxPorts || region.Outputs.Length > maxPorts ||
                region.Steps.Length > _remaining || region.Values.Any(x => x.Dimensions.Length > MaximumRank))
                throw Invalid();
            _remaining -= region.Steps.Length;
            region.ValidateReachability(implicitInputs);
            Choice(region.Phase);
            Short(region.InputCount);
            Short(region.Steps.Length);
            Short(region.Outputs.Length);
            for (int i = 0; i < region.InputCount; i++)
            {
                var value = region.Values[i];
                Choice(value.Type);
                Longs(value.Dimensions);
                Put(value.IsAffineQuantized);
                Maybe(value.ChannelAxis);
            }
            foreach (var step in region.Steps)
            {
                token.ThrowIfCancellationRequested();
                Short(step.Inputs.Length);
                foreach (int slot in step.Inputs) Short(slot);
                Operation(step.Operation);
                CheckSize();
            }
            foreach (int slot in region.Outputs) Short(slot);
            CheckSize();
            --_depth;
        }

        internal void Operation(PortableOperation? operation)
        {
            if (operation == null) { data.Write((byte)0); return; }
            if (!Encoders.TryGetValue(operation.GetType(), out var entry)) throw Invalid();
            data.Write(entry.Code);
            entry.Write(this, operation);
        }

        private void Short(int value)
        {
            if ((uint)value > ushort.MaxValue) throw Invalid();
            data.Write((ushort)value);
        }

        private void CheckSize()
        {
            if (data.BaseStream.Position > MaximumBytes) throw Invalid();
        }

        internal void Put(bool value) => data.Write(value);
        internal void Put(float value) => data.Write(value);
        internal void Put(double value) => data.Write(value);
        internal void Put(int value) => data.Write(value);
        internal void Put(long value) => data.Write(value);
        internal void Maybe(int? value) { Put(value.HasValue); if (value is int n) Put(n); }
        internal void Maybe(long? value) { Put(value.HasValue); if (value is long n) Put(n); }
        internal void Maybe(float? value) { Put(value.HasValue); if (value is float n) Put(n); }

        internal void Choice<T>(T value) where T : struct, Enum =>
            Short(Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));

        internal void MaybeType(ScalarType? value)
        {
            Put(value.HasValue);
            if (value is { } type) Choice(type);
        }

        internal void Longs(ImmutableArray<long> values)
        {
            var span = values.AsSpan();
            Short(span.Length);
            foreach (long value in span) Put(value);
        }

        internal void Integers(ImmutableArray<int> values)
        {
            var span = values.AsSpan();
            Short(span.Length);
            foreach (int value in span) Put(value);
        }

        internal void Bytes(ReadOnlySpan<byte> values)
        {
            Short(values.Length);
            data.Write(values);
        }

        internal void Text(string text)
        {
            if (text.Length > 4096) throw Invalid();
            Bytes(Utf8.GetBytes(text));
        }

        internal void Ports(RecurrentPorts ports)
        {
            Put(ports.Bias); Put(ports.Lengths); Put(ports.Hidden); Put(ports.Cell); Put(ports.Peepholes);
        }
    }
}

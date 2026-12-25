using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

internal static partial class LexicalChecks
{
    private const string Root = "model.language_model.";
    private const string Layer = Root + "layers.1.";

    private sealed class Fixture : ICodebookWeights, ILexicalTables, IDisposable
    {
        private readonly Dictionary<string, Tensor> _values = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IMatrixRows> _tables = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, float[]> Data = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, long[]> Indices = new(StringComparer.Ordinal);

        private readonly List<int> _visits = [];
        internal int IndexReads { get; private set; }

        internal Fixture(SafeTensorArchive archive, bool streamed, bool phased = false)
        {
            foreach (var t in archive.Tensors)
            {
                if (!t.Name.StartsWith(Layer + "ple.", StringComparison.Ordinal) &&
                    !t.Name.StartsWith(Layer + "attn_hyper_connection.", StringComparison.Ordinal) &&
                    !t.Name.StartsWith(Root + "hyper_connection_mixer.", StringComparison.Ordinal)) continue;
                using var file = File.OpenRead(t.File);
                file.Position = t.Offset;
                var raw = new byte[checked((int)t.Length)];
                file.ReadExactly(raw);
                if (t.DType == "I64")
                {
                    var indices = MemoryMarshal.Cast<byte, long>(raw).ToArray();
                    Indices.Add(t.Name, indices);
                    _values.Add(t.Name, tensor(indices));
                    continue;
                }
                if (t.DType != "BF16") throw new InvalidDataException("This witness expects BF16 kernels.");
                bool norm = t.Name.Contains(".hc_norm.") || t.Name.Contains(".ple.norm_");
                var values = MemoryMarshal.Cast<byte, ushort>(raw).ToArray()
                    .Select(x => BitConverter.Int32BitsToSingle(x << 16) + (norm ? 1f : 0f)).ToArray();
                Data.Add(t.Name, values);
                if (streamed && PerLayerEmbedding.IsTable(t.Name))
                {
                    var reader = new DenseMatrixRows(t);
                    _tables.Add(t.Name, phased ? new ObservedReader(reader, t.Name, _visits) : reader);
                }
                else _values.Add(t.Name, tensor(values).view(t.Dimensions));
            }
        }

        public IMatrixRows? Table(string name) => _tables.GetValueOrDefault(name + ".weight");
        public Tensor this[string name]
        {
            get
            {
                if (Indices.ContainsKey(name)) ++IndexReads;
                return _values[name];
            }
        }
        public Tensor Lookup(string name, int[] ids, CancellationToken ct) =>
            _values[name + ".weight"].index_select(0, tensor(ids, dtype: ScalarType.Int64));
        public Tensor Project(Tensor input, string name, CancellationToken ct) =>
            nn.functional.linear(input, _values[name + ".weight"]);

        internal void CheckVisits(int parts)
        {
            if (_visits.Count != parts || !_visits.SequenceEqual(Enumerable.Range(0, parts)))
                throw new InvalidDataException("The selected tokens changed the observed partition requests.");
            _visits.Clear();
        }

        private sealed class ObservedReader(IMatrixRows source, string name, List<int> visits) : IIndexedMatrixRows
        {
            private readonly int _part = int.Parse(name.Split('.')[^2]["shard_".Length..]);
            public int Columns => source.Columns;
            public int Rows => source.Rows;
            public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation) =>
                throw new InvalidOperationException("The indexed provider must receive batched queries.");
            public void Gather(ReadOnlySpan<int> indices, Span<float> target, CancellationToken cancellation)
            {
                visits.Add(_part);
                for (int i = 0; i < indices.Length; ++i)
                    source.ReadRows(indices[i], 1, target.Slice(i * Columns, Columns), cancellation);
            }
            public void Dispose() => source.Dispose();
        }

        public void Dispose()
        {
            foreach (var table in _tables.Values) table.Dispose();
            foreach (var tensor in _values.Values) tensor.Dispose();
        }
    }
}

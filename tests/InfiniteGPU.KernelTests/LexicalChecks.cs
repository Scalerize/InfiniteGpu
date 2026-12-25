using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

internal static partial class LexicalChecks
{
    internal static void Run(string directory, CancellationToken ct)
    {
        long initial = Tensor.TotalCount;
        var archive = new SafeTensorArchive(directory);
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "config.json")));
        var text = config.RootElement.GetProperty("text_config");
        int Read(string key) => text.GetProperty(key).GetInt32();
        var part = archive.Resolve(Layer + "ple.ple_embedding.ngram_embedding.shard_0.weight");
        var shape = new PerLayerEmbedding([1], Read("ngram_size"), Read("heads_per_ngram"),
            Read("ple_embed_dim"), Read("ple_conv_kernel_size"), checked((int)part.Dimensions[0]),
            Read("split_ngram_parts"), Read("eos_token_id"));
        var model = new Witness(shape, Read("hidden_size"), Read("hc_count"), text.GetProperty("rms_norm_eps").GetDouble());
        foreach (bool streamed in new[] { false, true })
        {
            using var scope = NewDisposeScope();
            using var fixture = new Fixture(archive, streamed);
            model.Verify(fixture, streamed, ct);
        }
        using (var scope = NewDisposeScope())
        using (var phased = new Fixture(archive, true, true))
            model.VerifyPhased(phased, ct);
        if (Tensor.TotalCount != initial) throw new InvalidDataException("A lexical witness leaked tensors.");
    }

    private sealed class Witness(PerLayerEmbedding shape, int hidden, int streams, double epsilon)
    {
        internal void Verify(Fixture weights, bool streamed, CancellationToken ct)
        {
            using var scope = NewDisposeScope();
            int[] ids = [12, 3, 5, 5, 5, 5, shape.EndToken, 12, 3, 5, 1124, 1024, 12, 0, 248319, 11, 12];
            var random = new Random(710);
            int width = streams * hidden;
            var raw = Enumerable.Range(0, width * ids.Length).Select(i => random.NextSingle() - .5f).ToArray();
            var reference = new Reference(weights, shape, hidden, streams, epsilon);
            var expected = reference.Run(ids, raw);
            var module = new LexicalEmbedding(weights, Layer, shape, hidden, streams, epsilon);
            var split = new ResidualMixer(weights, Layer + "attn_hyper_connection.", hidden, streams, epsilon);
            var finish = new ResidualMixer(weights, Root + "hyper_connection_mixer.", hidden, streams, epsilon);
            var remote = new LexicalEmbedding(weights, Layer, shape, hidden, streams, epsilon, indexed: true);
            var indices = new int[ids.Length * shape.Heads];
            LexicalEmbedding.ReadIndex(weights, Layer, shape).Fill(ids, [], indices, ct);
            var state = tensor(raw).view(ids.Length, width).requires_grad_(true);
            var lexical = module.Apply(state, ids, null, ct);
            var (input, injection) = split.Split(lexical, ct);
            var prediction = finish.Finish(ResidualMixer.Merge(lexical, input, injection), ct);
            double forward = Check(lexical, expected.Lexical);
            double output = Check(prediction, expected.Output);
            Check(input, expected.Input);
            Check(injection, expected.Gates);
            prediction.sum().backward();
            var derivative = state.grad ?? throw new InvalidOperationException("No residual derivative.");
            double gradient = CheckDerivative(reference, ids, raw, derivative);

            using var inference = no_grad();
            double maxChunk = 0;
            foreach (bool indexed in new[] { false, true })
            foreach (int chunk in new[] { 1, 3, 7, ids.Length })
            {
                using var cache = new LexicalState();
                for (int p = 0; p < ids.Length; p += chunk)
                {
                    using var step = NewDisposeScope();
                    int count = Math.Min(chunk, ids.Length - p);
                    var positions = indexed ? indices.AsSpan(p * shape.Heads, count * shape.Heads) : ids.AsSpan(p, count);
                    var y = (indexed ? remote : module).Apply(state.narrow(0, p, count), positions, cache, ct);
                    maxChunk = Math.Max(maxChunk, Check(y, expected.Lexical.AsSpan(width * p, width * count)));
                    if (indexed && !cache.Tokens.IsEmpty) throw new InvalidOperationException("A follower retained token history.");
                }
            }
            indices[^1] = shape.Rows;
            try
            {
                remote.Apply(state, indices, null, ct);
                throw new InvalidOperationException("An invalid index was accepted.");
            }
            catch (InvalidDataException) { }
            Console.WriteLine($"PASS {shape.Parts} parts, streamed {streamed}, lexical {forward:E3}, chunks {maxChunk:E3}, " +
                $"mixer {output:E3}, derivative {gradient:E3}");
        }

        internal void VerifyPhased(Fixture weights, CancellationToken ct)
        {
            using var inference = no_grad();
            var index = LexicalEmbedding.ReadIndex(weights, Layer, shape);
            int calls = weights.IndexReads;
            var module = new LexicalEmbedding(weights, Layer, shape, hidden, streams, epsilon, indexed: true);
            int[][] prompts = [[1], [shape.EndToken], [11, 791, 1024, 17, 0, 0], [1, 1, 1, 1, 1, 1]];
            foreach (var prompt in prompts)
            {
                using var scope = NewDisposeScope();
                var ids = new int[shape.Heads * prompt.Length];
                index.Fill(prompt, [], ids, ct);
                var raw = Enumerable.Repeat(0.1f, hidden * streams * prompt.Length).ToArray();
                var x = tensor(raw).view(prompt.Length, -1);
                var result = module.Apply(x, ids, null, ct);
                var expected = new Reference(weights, shape, hidden, streams, epsilon).Run(prompt, raw);
                Check(result, expected.Lexical);
                weights.CheckVisits(shape.Parts);
            }
            if (weights.IndexReads != calls) throw new InvalidOperationException("A follower requested raw lookup indices.");
            Console.WriteLine($"PASS {shape.Parts} ordered partitions per input for {prompts.Length} prompts.");
        }

        private static double Check(Tensor actual, ReadOnlySpan<double> expected)
        {
            using var scope = NewDisposeScope();
            var values = MemoryMarshal.Cast<byte, float>(actual.contiguous().bytes);
            if (values.Length != expected.Length) throw new InvalidDataException("Unexpected row count.");
            double max = 0;
            for (int i = 0; i < values.Length; ++i)
                max = Math.Max(max, Math.Abs(values[i] - expected[i]));
            if (!(max <= 3e-5)) throw new ArithmeticException($"Layer embedding or residual mismatch {max:E5}.");
            return max;
        }

        private static double CheckDerivative(Reference reference, int[] ids, float[] raw, Tensor derivative)
        {
            var values = MemoryMarshal.Cast<byte, float>(derivative.contiguous().bytes);
            double max = 0;
            // Each perturbation affects three later dilated taps, which are included in the sum.
            foreach (int i in new[] { 0, raw.Length / 3, raw.Length - 1 })
            {
                var copy = (float[])raw.Clone();
                copy[i] += 1e-4f;
                double left = copy[i];
                double plus = reference.Run(ids, copy).Output.Sum();
                copy[i] = raw[i] - 1e-4f;
                double minus = reference.Run(ids, copy).Output.Sum();
                double expected = (plus - minus) / (left - copy[i]);
                max = Math.Max(max, Math.Abs(values[i] - expected));
            }
            if (!(max <= 5e-4)) throw new ArithmeticException($"Residual derivative mismatch {max:E5}.");
            return max;
        }
    }
}

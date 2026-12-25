using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

internal static partial class MixedPrecisionChecks
{
    private static void MeasureStacked(string path, int batch, int repeats, int threads, bool training)
    {
        if (batch < 1 || repeats < 3 || threads <= 0) throw new ArgumentOutOfRangeException(nameof(batch));
        if (int.TryParse(path, out int width))
        {
            var fixture = Directory.CreateTempSubdirectory("InfiniteGPU-Group-");
            try
            {
                WriteModel(fixture, width: width);
                MeasureStacked(fixture.FullName, batch, repeats, threads, training);
            }
            finally { fixture.Delete(true); }
            return;
        }
        set_num_threads(threads);
        using var guard = training ? null : no_grad();
        var model = new SafeTensorArchive(path);
        var index = new BlockMatrixIndex(model.Tensors);
        var layer = model.Tensors.First(t => t.Name.EndsWith(".layers.0.self_attn.q_proj.weight", StringComparison.Ordinal)
            && index.For(t.Name) != null).Name[..^"self_attn.q_proj.weight".Length];
        Compare("self_attn.", "q_proj", "k_proj", "v_proj");
        Compare("self_attn.", "k_proj", "v_proj");
        Compare("mlp.", "gate_proj", "up_proj");

        void Compare(string path, string first, string second, string? third = null)
        {
            using var scope = NewDisposeScope();
            BlockMatrixReader Open(string name) => new(index.For(layer + path + name + ".weight")!);
            using var a = Open(first);
            using var b = Open(second);
            using var c = third == null ? null : Open(third);
            using var rows = StackedProjectionRows.Create(a, b, c);
            if (rows == null)
            {
                Console.WriteLine($"Skipping {path}{first} with different input calibrations.");
                return;
            }

            using var generator = new Generator(392, CPU);
            var input = randn([batch, a.Columns], generator: generator);
            var upstream = randn([batch, rows.Rows], generator: generator);
            long[] sections = c == null ? [a.Rows, b.Rows] : [a.Rows, b.Rows, c.Rows];
            var step = new FrozenMatrix.GradientStep();
            float[] Run(bool together, bool verify)
            {
                using var lifetime = NewDisposeScope();
                var x = input.detach().requires_grad_(training);
                Tensor Project(IMatrixRows source) =>
                    new FrozenMatrix(source, false, step).Project(x, null, default, null, null);
                Tensor[] outputs = together ? Project(rows).split(sections, 1)
                    : c == null ? [Project(a), Project(b)] : [Project(a), Project(b), Project(c)];
                if (training) cat(outputs, 1).backward([upstream]);
                step.Check();
                if (!verify) return [];
                var values = (training ? x.grad! : cat(outputs, 1)).contiguous();
                return MemoryMarshal.Cast<byte, float>(values.bytes).ToArray();
            }

            double error = GgmlBench.Relative(Run(true, true), Run(false, true));
            double[] ms = GgmlBench.MedianMilliseconds([() => Run(false, false), () => Run(true, false)], repeats);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                projections = path + first, rows.Columns, sections, batch, training, threads, repeats, error,
                separateMs = ms[0], stackedMs = ms[1], speedup = ms[0] / ms[1]
            }));
        }
    }
}

using System.Diagnostics;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

internal sealed partial class LiToWindowAudit
{
    private sealed class Branch(int[][] rows)
    {
        internal readonly Stopwatch Timer = new();
        internal Tensor? State;
        internal int[][] Rows => rows;
        internal int[] Core => rows[^1];
    }

    private sealed class Trial(string label, Branch[] parts, bool exact, int interval, bool shifted = false)
    {
        internal Branch[] Parts => parts;
        internal bool Shifted => shifted;
        private double _sum;
        private double _critical;
        private long _extraRows;
        private long _fullRows;
        private int _barriers;
        private int _contexts;

        internal bool ExchangeAfter(int step) =>
            step + 1 < parts[0].Rows.Length - 1 && (step + 1) % interval == 0;

        // A single host tensor reproduces the exact rows a remote branch would receive.
        // Count payload separately. This trial runs neither transport nor concurrent execution.
        internal void Exchange(int step, bool sendContext = true)
        {
            FinishSegment();
            using var scope = NewDisposeScope();
            int[] owner = new int[parts.Sum(p => p.Core.Length)];
            Array.Fill(owner, -1);
            var joined = empty([owner.Length, parts[0].State!.size(1)], ScalarType.Float32);
            for (int i = 0; i < parts.Length; ++i)
            {
                var part = parts[i];
                var rows = shifted ? part.Rows[step] : part.Core;
                foreach (int row in rows)
                {
                    if (owner[row] != -1) throw new InvalidDataException("A point has two owners.");
                    owner[row] = i;
                }
                var indices = tensor(Array.ConvertAll(rows, id => (long)id));
                joined.index_copy_(0, indices, part.State!);
                part.State!.Dispose();
            }
            if (owner.Contains(-1)) throw new InvalidDataException("Missing point owner.");
            for (int i = 0; i < parts.Length; ++i)
            {
                var part = parts[i];
                int[] rows = part.Rows[step + 1];
                _extraRows += rows.Count(row => owner[row] != i);
                _fullRows += rows.Length;
                part.State = LiToWindowDependency.Select(joined, rows).MoveToOuterDisposeScope();
            }
            _barriers++;
            if (sendContext) _contexts++;
        }

        private void FinishSegment()
        {
            _critical += parts.Max(p => p.Timer.Elapsed.TotalMilliseconds);
            foreach (var part in parts)
            {
                _sum += part.Timer.Elapsed.TotalMilliseconds;
                part.Timer.Reset();
            }
        }

        internal void Report(LiToConfiguration config, int count, double maximum)
        {
            FinishSegment();
            int[] processed = Enumerable.Range(0, parts[0].Rows.Length - 1).Select(i => parts.Sum(p => p.Rows[i].Length)).ToArray();
            long latent = (long)config.NumLatent * config.DimLatent * sizeof(float);
            long row = sizeof(int) + (long)config.PointWidth * sizeof(float);
            long broadcast = latent * (parts.Length - 1) + (processed[0] - count) * sizeof(int);
            long incremental = broadcast + row * _extraRows;
            long full = broadcast + row * _fullRows + _contexts * parts.Length * latent;
            Console.WriteLine($"{label}: points {string.Join(',', processed)} = " +
                $"{processed.Sum() / (double)(count * processed.Length):F3}x, sum {_sum:F1}ms, " +
                $"critical {_critical:F1}ms, PLY max error {maximum:G5}. " +
                $"Extra activation payload {incremental} bytes with reuse or {full} with full resends " +
                $"at {_barriers} internal barriers.");
            if (!double.IsFinite(maximum) || exact && maximum > 1e-4 ||
                !exact && maximum < 1e-5) throw new InvalidDataException("Unexpected window precision.");
        }
    }
}

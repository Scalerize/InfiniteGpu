using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Training.Infrastructure;

/// <summary>ORT accumulates a sum of per-batch means. Stateless SGD is linear in that
/// sum. Equal batches need a single scaled step. Only a short tail requires a second
/// candidate computed at the same parameters and weighted by its actual sample count.</summary>
internal sealed class MeanSgd(TrainingSession session, float rate, int batchSize)
{
    internal OrtValue? BeforeTail(int accumulated, int rows)
    {
        if (accumulated == 0 || rows == batchSize) return null;
        using var origin = session.ToBuffer(true);
        session.SetLearningRate(rate / accumulated);
        session.OptimizerStep();
        var full = session.ToBuffer(true);
        try
        {
            session.FromBuffer(origin, true);
            session.LazyResetGrad();
            return full;
        }
        catch
        {
            full.Dispose();
            throw;
        }
    }

    internal void Apply(int batches, int rows, OrtValue? full, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        session.SetLearningRate(full == null ? rate / batches : rate);
        session.OptimizerStep();
        if (full == null) return;

        int previous = checked((batches - 1) * batchSize);
        double total = checked(previous + rows);
        using var mixed = session.ToBuffer(true);
        var tail = mixed.GetTensorMutableDataAsSpan<float>();
        var head = full.GetTensorDataAsSpan<float>();
        if (head.Length != tail.Length) throw new InvalidDataException("Parameter count changed during accumulation.");
        for (int i = 0; i < tail.Length; ++i)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            tail[i] = (float)(((double)head[i] * previous + (double)tail[i] * rows) / total);
            if (!float.IsFinite(tail[i])) throw new ArithmeticException("Non-finite accumulated update.");
        }
        session.FromBuffer(mixed, true);
    }
}

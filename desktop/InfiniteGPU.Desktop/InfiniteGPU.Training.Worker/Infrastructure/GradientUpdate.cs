using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniteGPU.Training.Infrastructure;

/// <summary>Commit a single backward pass assembled by the terminal stage. This is the only
/// owner of the optimizer in a model-parallel plan. Native checkpoints stay in the sandbox.</summary>
internal static class GradientUpdate
{
    internal static void Validate(TrainingJob job)
    {
        if (!BitConverter.IsLittleEndian || job.ShardIndex != 0 || job.ShardCount != 1 ||
            job.Round is not { IsSynchronous: true, BaseCheckpoint: not null, ExpectedSamples: > 0,
                ExpectedSourceSha256: not null, ExpectedWorkloadSha256: not null, Workers.Count: 0 } ||
            job.Tensors is not [{ Name: "gradients", ElementType: (int)TensorElementType.Float, Dimensions: [> 0], Shared: false }] ||
            job.Step is not { Parameters.Length: > 0 and <= 4096 } step || !double.IsFinite(step.Loss) ||
            !TrainingShardPlanner.IsDigest(step.ParameterSha256))
            throw new InvalidDataException("A gradient update requires one complete, versioned backward pass.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var parameter in step.Parameters)
        {
            if (parameter == null || parameter.Shared || string.IsNullOrWhiteSpace(parameter.Name) || parameter.Name.Contains('\0') ||
                parameter.Name.Length > 4096 || !names.Add(parameter.Name) ||
                parameter.ElementType != (int)TensorElementType.Float || parameter.Dimensions is not { Length: <= 32 })
                throw new InvalidDataException("Invalid SGD parameter descriptor.");
            long size = 1;
            foreach (long axis in parameter.Dimensions)
            {
                if (axis < 1) throw new InvalidDataException("An SGD parameter must have positive dimensions.");
                size = checked(size * axis);
            }
            total = checked(total + size);
        }
        if (job.Tensors[0].Dimensions[0] != total ||
            total > (Array.MaxLength - TrainingCheckpointEncoding.HeaderBytes) / sizeof(float))
            throw new InvalidDataException("The backward pass does not cover the expected parameters.");
    }

    internal static TrainingCheckpointReportDto Apply(TrainingPaths files, OrtTrainingSession active,
        TrainingJob job, Action<int> progress, CancellationToken token)
    {
        var step = job.Step!;
        using var buffer = active.Session.ToBuffer(true);
        var values = buffer.GetTensorMutableDataAsSpan<float>();
        if (values.Length != job.Tensors[0].Dimensions[0] ||
            !SHA256.HashData(MemoryMarshal.AsBytes(values)).AsSpan().SequenceEqual(Convert.FromHexString(step.ParameterSha256)))
            throw new InvalidDataException("The optimizer and backward pass use different parameter versions.");

        using var input = File.OpenRead(Path.Combine(files.Directory, TrainingFiles.Tensor(0)));
        ApplyGradients(input, values, (float)job.LearningRate!.Value, progress, token);
        active.Session.FromBuffer(buffer, true);
        // Verify ORT's actual ordering against the named capture even when the initial
        // vectors were identical, e.g. two zero-initialized biases of the same size.
        int offset = 0;
        foreach (var parameter in step.Parameters)
        {
            token.ThrowIfCancellationRequested();
            using var tensor = active.State.GetParameter(parameter.Name);
            var shape = tensor.GetTensorTypeAndShape();
            if (shape.ElementDataType != TensorElementType.Float || !shape.Shape.AsSpan().SequenceEqual(parameter.Dimensions) ||
                !tensor.GetTensorDataAsSpan<float>().SequenceEqual(values.Slice(offset, checked((int)shape.ElementCount))))
                throw new InvalidDataException("A named optimizer parameter does not match the backward program.");
            offset += checked((int)shape.ElementCount);
        }
        token.ThrowIfCancellationRequested();
        if (job.Round.WritesCompact)
            TrainableCheckpoint.Write(files.Output, job with { ShardIndex = -1 }, values);
        else
            CheckpointState.SaveCheckpoint(active.State, files.Output, false);

        using var output = File.OpenRead(files.Output);
        var report = new TrainingCheckpointReportDto
        {
            Encoding = job.Round.WritesCompact ? TrainingCheckpointEncoding.GlobalParameters : TrainingCheckpointEncoding.Complete,
            RoundIndex = job.Round.Index, ShardIndex = -1,
            SampleCount = TrainingShardPlanner.ComputeWindow(job.Round, job.TotalSamples).Count,
            TotalSampleCount = job.TotalSamples, BatchCount = 1, OptimizerSteps = 1, MeanLoss = step.Loss,
            SourceSha256 = job.SourceSha256, WorkloadSha256 = job.WorkloadSha256, GraphSha256 = job.GraphSha256,
            CheckpointSha256 = Convert.ToHexString(SHA256.HashData(output)), CheckpointBytes = output.Length,
            TrainableSha256 = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(values))),
            ReusableBaseBytes = active.BaseBytes
        };
        TrainingBarrier.ValidateStep(job.Round, report);
        return report;
    }

    private static void ApplyGradients(Stream input, Span<float> values, float rate, Action<int> progress,
        CancellationToken token)
    {
        var scratch = ArrayPool<float>.Shared.Rent(Math.Min(values.Length, 16_384));
        try
        {
            int last = 5;
            for (int offset = 0; offset < values.Length;)
            {
                token.ThrowIfCancellationRequested();
                var gradient = scratch.AsSpan(0, Math.Min(values.Length - offset, scratch.Length));
                input.ReadExactly(MemoryMarshal.AsBytes(gradient));
                for (int i = 0; i < gradient.Length; i++)
                {
                    float next = values[offset + i] - rate * gradient[i];
                    if (!float.IsFinite(next)) throw new ArithmeticException("Non-finite SGD update.");
                    values[offset + i] = next;
                }
                offset += gradient.Length;
                int percent = 5 + (int)(75L * offset / values.Length);
                if (percent > last) progress(last = percent);
            }
            if (input.Position != input.Length) throw new InvalidDataException("Unexpected trailing gradients.");
        }
        finally { ArrayPool<float>.Shared.Return(scratch, clearArray: true); }
    }
}

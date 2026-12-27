using System.Buffers;
using System.Runtime.InteropServices;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Training.Infrastructure;

/// <summary>Private staging owned entirely by the worker, inside its disposable profile on Windows.</summary>
internal sealed class TrainingWorkspace : IDisposable
{
    private readonly DirectoryInfo _root;
    private readonly TrainingRequest _request;
    private readonly bool _aggregate;

    internal string Root => _root.FullName;

    internal TrainingWorkspace(TrainingRequest request, int maxTensors, int maxBatchBytes, string? cachedBase)
    {
        _request = request;
        var job = request.Job;
        var lengths = request.InputBytes;
        _aggregate = job.ShardIndex == -1;
        TrainingShardPlanner.ValidateRound(job.Round);
        if (job.ShardCount is < 1 or > TrainingBarrier.MaximumWorkers ||
            job.ShardIndex < -1 || job.ShardIndex >= job.ShardCount ||
            !TrainingBatches.ValidInputCount(job, maxTensors) ||
            lengths.Length != TrainingFiles.FixedInputs + (_aggregate ? job.ShardCount : job.Tensors.Length))
            throw new InvalidDataException("Invalid training input count.");

        // Check the largest local batch before acknowledging the command.
        // Every participant must hold all shared tensors, even on a short shard.
        if (job.Step != null) GradientUpdate.Validate(job);
        else if (!_aggregate)
        {
            int samples = TrainingShardPlanner.ComputeRange(job.Round, job.TotalSamples, job.ShardIndex, job.ShardCount).Count;
            TrainingBatches.VerifyBudget(job, samples, maxBatchBytes);
        }

        long basisBytes = 0;
        if (job.Round.ParameterParentSha256 is not null)
        {
            var basis = job.Round.BaseCheckpoint ?? throw new InvalidDataException("Missing training basis.");
            if (!string.Equals(cachedBase, basis.Sha256, StringComparison.OrdinalIgnoreCase))
                basisBytes = basis.Bytes;
        }
        if (lengths[4] != basisBytes || _aggregate && lengths[3] != 0)
            throw new InvalidDataException("Unexpected optional training inputs.");

        // Reserve room for the result, the working set on disk and the user's own applications.
        long total = checked(2 * (job.Round.BaseCheckpoint?.Bytes ?? lengths[2]));
        for (int i = 0; i < lengths.Length; i++)
        {
            long length = lengths[i];
            if (i < TrainingFiles.FixedInputs)
            {
                if (length < 0 || length > Array.MaxLength || length == 0 && i < 3)
                    throw new InvalidDataException("Unexpected training input length.");
            }
            else
            {
                int index = i - TrainingFiles.FixedInputs;
                long expected = _aggregate
                    ? job.Round.Workers[index].CheckpointBytes
                    : TrainingBatches.TensorBytes(job.Tensors[index]);
                if (length != expected || length < 1 || _aggregate && length > Array.MaxLength)
                    throw new InvalidDataException("Unexpected training data length.");
            }
            total = checked(total + length);
        }

        if (total > FreeSpace(Path.GetTempPath()) / 2)
            throw new IOException("Insufficient temporary storage for training.");
        _root = Directory.CreateTempSubdirectory("InfiniteGPU-Training-");
    }

    private static long FreeSpace(string temporary)
    {
        if (!OperatingSystem.IsWindows()) return new DriveInfo(Path.GetPathRoot(temporary)!).AvailableFreeSpace;
        // DriveInfo normalizes a path to the volume root, which a restricted token cannot open.
        // Query the actual disposable profile so that user quotas and mount points also apply.
        if (!GetDiskFreeSpaceExW(temporary, out var available, out _, out _))
            throw new IOException("Cannot determine storage in the training profile.");
        return checked((long)available);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available,
        out ulong total, out ulong free);

    internal async Task ReceiveAsync(Stream input, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(TrainingWire.FragmentBytes);
        try
        {
            for (int i = 0; i < _request.InputBytes.Length; i++)
            {
                long remaining = _request.InputBytes[i];
                if (remaining == 0) continue;
                string path = Path.Combine(Root, TrainingFiles.Input(i, _aggregate));
                await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(TrainingWire.FragmentBytes, remaining);
                    var piece = buffer.AsMemory(0, count);
                    await input.ReadExactlyAsync(piece, token).ConfigureAwait(false);
                    await target.WriteAsync(piece, token).ConfigureAwait(false);
                    remaining -= count;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal FileStream OpenResult() => new(Path.Combine(Root, TrainingFiles.Output), FileMode.Open,
        FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public void Dispose()
    {
        if ((File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected training workspace redirection.");
        _root.Delete(recursive: true);
    }
}

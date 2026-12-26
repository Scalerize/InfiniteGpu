using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Cluster;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

internal static class ProjectedMedia
{
    internal static ProjectedInputs Validate(ReservedMember member)
    {
        var assignment = member.Assignment;
        var job = assignment.Job;
        if (assignment.Index != 0 || assignment.Prompt != null || job.Epochs != 0 ||
            member.Source?.Media is not { } batch || batch.Items.Length != job.SequenceCount)
            throw new InvalidDataException("A verified decoder leader is required.");
        batch.Layout.Validate(job.Model.Config.Shape);
        long total = 0;
        foreach (var row in batch.Items)
        {
            if (row.Files.Length == 0 && (!batch.Layout.SupportsTextOnly || string.IsNullOrWhiteSpace(row.Prompt)))
                throw new InvalidDataException("Missing projected input.");
            foreach (var file in row.Files)
            {
                if (file.Producer == Guid.Empty || file.Lease == Guid.Empty || file.Bytes <= 0 ||
                    file.Sha256 is not { Length: 64 } || !file.Sha256.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException("Invalid projected input.");
                total = checked(total + file.Bytes);
            }
        }
        var windows = Windows(job, batch.Items);
        if (total == 0 || job.Workload.LeaderMediaFileBytes != total || windows.Count != job.SourceWindows ||
            windows.Explicit != job.ExplicitLanguageWindows ||
            !windows.Rows.AsSpan().SequenceEqual(job.SourceRowsByWindow) ||
            !windows.PerItem.AsSpan().SequenceEqual(job.WindowsByItem))
            throw new InvalidDataException("Mismatched projected input length.");
        return batch;
    }

    internal readonly record struct EncoderWindows(int Count, int Explicit, int[]? Rows, int[]? PerItem);

    // One branch can emit several ordered records. For variable lengths, only the last
    // window of the last file of each input may be short. Never concatenate file sizes
    // before checking boundaries: two malformed files could otherwise cancel out.
    internal static EncoderWindows Windows(ClusterJob job, ProjectedInput[] items, int[]? expected = null)
    {
        if (job.Model.Config.CrossAttention is not { } encoder) return default;
        if (items.Length != job.SequenceCount || expected != null && expected.Length != items.Length)
            throw new InvalidDataException("Inconsistent encoder batch.");
        int total = 0, selected = 0;
        List<int>? rows = encoder.VariableRows ? [] : null;
        int[]? perItem = encoder.VariableRows ? new int[items.Length] : null;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            int start = total;
            for (int f = 0; f < item.Files.Length; f++)
            {
                var layout = encoder.Layout(item.Files[f].Bytes, 1, job.Model.Config.HiddenSize);
                if (layout.Windows > job.SourceWindows - total)
                    throw new InvalidDataException("The encoder exceeded the admitted window count.");
                total += layout.Windows;
                if (rows == null) continue;
                if (f + 1 < item.Files.Length && layout.LastRows != encoder.SourceRows ||
                    total - start > 1 && layout.LastRows < 2)
                    throw new InvalidDataException("Invalid intermediate encoder window length.");
                for (int j = 0; j < layout.Windows; j++)
                    rows.Add(layout.Rows(j, encoder.SourceRows));
            }

            int count = total - start;
            if (count == 0 || expected != null && expected[i] != 0 && expected[i] != count)
                throw new InvalidDataException("The encoder returned an unexpected number of windows.");
            if (perItem != null)
            {
                if (item.Prompt != null) throw new InvalidDataException("Text was already sent to the encoder.");
                perItem[i] = count;
            }
            else if (!string.IsNullOrWhiteSpace(item.Prompt)) selected += count;
        }
        return new(total, selected, rows?.ToArray(), perItem);
    }

    // Sign only the next entry requested by the authorized leader. Neither the original prompt
    // nor a worker-supplied path can select the storage address or the producer's lease.
    internal static MediaPrompt Sign(ReservedMember member, MediaLayout layout, ProjectedInput row, TaskArtifactStorage storage)
    {
        var files = new MediaFile[row.Files.Length];
        for (int i = 0; i < files.Length; i++)
        {
            var file = row.Files[i];
            var address = new ArtifactAddress(member.Assignment.Job.TaskId, file.Producer, TaskUploadFileType.Output, "activation", "igpa");
            files[i] = new(storage.Read(address, member.Owner, file.Lease).AbsoluteUri, file.Bytes, file.Sha256);
        }
        return MediaPrompt.Create(layout, row.Prompt, files);
    }
}

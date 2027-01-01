using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.Compute.Cluster;

/// <summary>Local decoder input. Storage credentials and prompt text stay out of the sandbox setup.</summary>
public sealed record MediaInput(MediaLayout Layout, int Parts, long Bytes)
{
    public static string FileName(int row, int part) => FormattableString.Invariant($"input.{row}.{part}.activation");

    public static MediaInput Describe(StageDefinition definition, MediaPrompt prompt)
    {
        if (prompt is not { Text: not null, Files: not null, Layout: not null } ||
            prompt.Files.Length == 0 && (!prompt.Layout.SupportsTextOnly || string.IsNullOrWhiteSpace(prompt.Text)))
            throw new InvalidDataException("Incomplete media prompt.");
        _ = prompt.Layout.ResolveText(prompt.Text);
        long bytes = 0;
        foreach (var file in prompt.Files)
        {
            if (file is not { Bytes: > 0, Sha256.Length: 64 } || !file.Sha256.All(char.IsAsciiHexDigit) ||
                string.IsNullOrWhiteSpace(file.Url))
                throw new InvalidDataException("Invalid media artifact.");
            bytes = checked(bytes + file.Bytes);
        }
        var input = new MediaInput(prompt.Layout, prompt.Files.Length, bytes);
        input.Validate(definition);
        if (definition.Config.CrossAttention is { } source)
        {
            foreach (var file in prompt.Files) _ = source.Windows(file.Bytes, 1, prompt.Layout.Width);
            _ = definition.Config.Generation!.SpeechPrefix(0, definition.Config.VocabSize, prompt.Layout.Positions,
                string.IsNullOrEmpty(prompt.Text) ? null : prompt.Text);
        }
        return input;
    }

    private void Validate(StageDefinition definition)
    {
        if (Parts == 0 && Bytes == 0 && Layout is { SupportsTextOnly: true })
        {
            Layout.Validate(definition.Config.Shape);
            return;
        }
        if (Layout is { Kind: MediaKind.Encoder })
        {
            Layout.Validate(definition.Config.Shape);
            _ = definition.Config.CrossAttention!.Windows(Bytes, Parts, Layout.Width);
            return;
        }
        if (Layout == null || Parts < 1 || Bytes < 1 || Parts > definition.Workload.ContextTokens ||
            Parts > 1 && Layout.Kind != MediaKind.Video &&
            (Layout.Kind is not (MediaKind.Patches or MediaKind.GatedVideo) || Parts > Layout.Frames) &&
            (Layout.Tiling is not { } tiling || Parts > (long)tiling.MaxTiles + (tiling.Thumbnail ? 1 : 0)))
            throw new InvalidDataException("Invalid decoder media fragments.");
        Layout.Validate(definition.Config.Shape);
    }

    public static void Validate(StageDefinition definition, MediaInput[]? inputs)
    {
        var work = definition.Workload;
        if (!definition.First || work.LeaderMediaFileBytes == 0)
        {
            if (inputs != null) throw new InvalidDataException("Unexpected media files.");
            return;
        }
        if (work.Training || work.ConcurrentSequences != 1 || inputs is not { Length: >= 1 and <= 128 })
            throw new InvalidDataException("Invalid decoder media session.");
        if (inputs.Any(input => input?.Layout?.ToolChat == true) && inputs is not [{ Parts: > 0 }])
            throw new InvalidDataException("Tool chat requires exactly one projected input.");
        long total = 0;
        foreach (var input in inputs)
        {
            if (input == null) throw new InvalidDataException("Missing media input.");
            input.Validate(definition);
            total = checked(total + input.Bytes);
        }
        if (total != work.LeaderMediaFileBytes) throw new InvalidDataException("Unexpected media resource size.");
    }
}

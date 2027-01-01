using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Cluster;

public sealed record MediaFile(string Url, long Bytes, string Sha256);

/// <summary>Verified text markers only. A template on the Hub is never executed.</summary>
public sealed record MediaMarkers(bool HasChatTemplate, string? VisionStartToken = null, string? VisionEndToken = null)
{
    public string? AudioStartToken { get; init; }
    public string? ImageThumbnail { get; init; }
    public bool EmptyThinking { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MaskedThinking { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MaxEffort { get; init; }

    public static MediaMarkers Read(JsonElement? tokenizerConfig, TextReader? template = null)
    {
        string? ReadToken(string key)
        {
            if (tokenizerConfig is not { } config || config.ValueKind == JsonValueKind.Null) return null;
            if (config.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid tokenizer metadata.");
            if (!config.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("content", out var content)) value = content;
            return value.ValueKind == JsonValueKind.String ? value.GetString() :
                throw new InvalidDataException("Invalid media marker.");
        }

        using var embedded = template == null && tokenizerConfig is { ValueKind: JsonValueKind.Object } source &&
            source.TryGetProperty("chat_template", out var chat) && chat.ValueKind == JsonValueKind.String
            ? new StringReader(chat.GetString()!) : null;
        template ??= embedded;
        if (template?.Peek() == -1) template = null;
        var format = template == null ? default : MediaTemplate.Read(template);
        return new(template != null, ReadToken("vision_start_token") ?? ReadToken("image_start_token"),
            ReadToken("vision_end_token") ?? ReadToken("image_end_token"))
        {
            AudioStartToken = ReadToken("audio_start_token"),
            ImageThumbnail = ReadToken("image_thumbnail_token") ?? ReadToken("image_thumbnail"),
            EmptyThinking = format.EmptyThinking,
            MaskedThinking = format.MaskedThinking,
            MaxEffort = format.MaxEffort
        };
    }
}

public sealed record GridDelimiters(int Start, int End);

public enum MediaKind { Image, Video, Audio, GatedImage, Text, Patches, GatedVideo, Encoder }

/// <summary>Data needed by the first decoder stage. No source URI, private prompt or executable template.</summary>
public sealed record MediaLayout(MediaKind Kind, int Boundary, int Width, int Positions, int? Bos, int? ImageToken,
    int? VideoToken, int? AudioToken, int Merge, int FixedRows, MediaMarkers Markers)
{
    public int Frames { get; init; }
    public ImageTiling? Tiling { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GridDelimiters? Delimiters { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GridDelimiters? VideoDelimiters { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresPrompt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VariableGrid { get; init; }
    // Only the server can opt in when it has rendered a qualified conversation.
    // Ordinary prompts must never select this mode through their text.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ToolChat { get; init; }

    // Only image towers with a standalone text path can omit a projection in a mixed batch.
    [JsonIgnore]
    public bool SupportsTextOnly => Kind == MediaKind.GatedImage || Kind == MediaKind.Image && Delimiters != null;

    [JsonIgnore]
    public int Token => Kind switch
    {
        MediaKind.Video when VideoDelimiters != null => ImageToken ?? -1,
        MediaKind.Video or MediaKind.GatedVideo => VideoToken ?? -1,
        MediaKind.Audio => AudioToken ?? -1,
        MediaKind.Text => -1,
        _ => ImageToken ?? -1
    };

    public bool Reserved(int id) => id == ImageToken || id == VideoToken || id == AudioToken;

    /// <summary>Locate the one projection reserved by the chat renderer. The last user
    /// message may be followed by one or more wrapped tool results.</summary>
    public Range ToolSlot(string text)
    {
        const string user = "<|im_start|>user\n";
        const string image = "<|vision_start|><|image_pad|><|vision_end|>";
        const string video = "<|vision_start|><|video_pad|><|vision_end|>";
        if (!ToolChat || !SupportsToolChat) throw new InvalidDataException("This media layout cannot carry tool chat.");
        string slot = Kind == MediaKind.Video ? video : image;
        int index = text.IndexOf(slot, StringComparison.Ordinal);
        if (index < user.Length || !text.AsSpan(index - user.Length, user.Length).SequenceEqual(user) ||
            HasMedia(text.AsSpan(0, index)) || HasMedia(text.AsSpan(index + slot.Length)))
            throw new InvalidDataException("Expected one media slot in the last user turn.");

        var rest = text.AsSpan(index + slot.Length);
        while (rest.IndexOf(user, StringComparison.Ordinal) is >= 0 and var next)
        {
            rest = rest[(next + user.Length)..];
            if (!rest.StartsWith("<tool_response>", StringComparison.Ordinal))
                throw new InvalidDataException("A later user turn cannot reuse this projection.");
        }
        if (!rest.Contains("<|im_start|>assistant\n", StringComparison.Ordinal))
            throw new InvalidDataException("Missing assistant turn after media.");
        return index..(index + slot.Length);

        static bool HasMedia(ReadOnlySpan<char> value) =>
            value.Contains("<|vision_start|>", StringComparison.Ordinal) ||
            value.Contains("<|vision_end|>", StringComparison.Ordinal) ||
            value.Contains("<|image_pad|>", StringComparison.Ordinal) ||
            value.Contains("<|video_pad|>", StringComparison.Ordinal);
    }

    private bool SupportsToolChat => Kind is MediaKind.Image or MediaKind.Video &&
        Delimiters != null && VideoDelimiters == null && Bos == null && Tiling == null && Token >= 0;

    public string ResolveText(string? text)
    {
        if (RequiresPrompt && string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("A text prompt is required with this input.");
        return text ?? (Kind switch
        {
            MediaKind.Audio => "Transcribe the audio.",
            MediaKind.Patches => PatchPrompt.DefaultText(Frames),
            MediaKind.Video when Delimiters != null => "Describe this video.",
            MediaKind.Image when Delimiters != null => "Describe this image.",
            _ => ""
        });
    }

    public static MediaLayout ForGrid(GridPrompt grid, bool video, MediaMarkers markers) =>
        new(video ? MediaKind.Video : MediaKind.Image, grid.Boundary, grid.TextWidth, grid.Positions, null,
            grid.ImageToken, grid.VideoToken, null, grid.Merge, 0, markers)
            { Delimiters = new(grid.StartToken, grid.EndToken), VideoDelimiters = video ? grid.VideoDelimiters : null };

    public static MediaLayout ForPatches(PatchPrompt prompt, int frames) =>
        new(MediaKind.Patches, prompt.Boundary, prompt.Width, prompt.Positions, null,
            prompt.Token, null, null, 1, prompt.Rows, new(false)) { Frames = frames };

    public static MediaLayout ForCrossAttention(DecoderConfig config) =>
        ForCrossAttention(config.Shape);

    private static MediaLayout ForCrossAttention(TransformerShape model)
    {
        var source = model.CrossAttention ?? throw new InvalidDataException("A cross-attention decoder is required.");
        return new(MediaKind.Encoder, source.Boundary, model.Width, model.Context, null,
            null, null, null, 1, source.SourceRows, new(false));
    }

    public static MediaLayout ForHybrid(HybridPipeline path, MediaMarkers markers)
    {
        var model = path.Model;
        var kind = path.Listening ? MediaKind.Audio : path.Video ? MediaKind.Video : path.Visual ? MediaKind.Image : MediaKind.Text;
        var geometry = model.Text.Geometry;
        return new(kind, path.Bridge, geometry.Width, geometry.Positions, model.Bos,
            model.ImageToken, model.VideoToken, model.AudioToken,
            path.Visual ? model.Folded?.Merge ?? model.Vision!.Merge : 1, 0, markers)
            { Tiling = path.Visual ? model.Folded?.Sampling : null, RequiresPrompt = path.Task == "audio-text-to-text" };
    }

    public static MediaLayout ForGated(GatedDecoderGeometry model, int videoFrames = 0, int inputGridRows = 0)
    {
        var language = model.TextConfig;
        if (videoFrames > 0)
        {
            int groups = model.VideoGroups(videoFrames);
            return new(MediaKind.GatedVideo, model.Embedding, language.HiddenSize,
                language.MaxPositionEmbeddings, language.BosTokenId, model.ImageTokenId, model.VideoTokenId,
                null, model.VisionConfig!.MergeSize, model.VisionConfig.OutputRows(inputGridRows), new(false)) { Frames = groups };
        }
        if (inputGridRows > 0 && model.VisionConfig is { } vision)
            return new(MediaKind.GatedImage, model.Embedding, language.HiddenSize,
                language.MaxPositionEmbeddings, language.BosTokenId, model.ImageTokenId, model.VideoTokenId,
                null, vision.MergeSize, vision.OutputRows(inputGridRows), new(false)) { VariableGrid = true };
        return new(MediaKind.GatedImage, model.Embedding, language.HiddenSize,
            language.MaxPositionEmbeddings, language.BosTokenId, model.ImageTokenId, model.VideoTokenId,
            null, 1, model.VisionConfig?.Tokens ?? 0, new(false));
    }

    public void Validate(TransformerShape model)
    {
        if (ToolChat && !SupportsToolChat) throw new InvalidDataException("Invalid tool chat layout.");
        if (Kind == MediaKind.Encoder || model.CrossAttention != null)
        {
            if (this != ForCrossAttention(model)) throw new InvalidDataException("Incompatible encoder activation layout.");
            return;
        }
        bool video = Kind == MediaKind.GatedVideo;
        bool gated = Kind == MediaKind.GatedImage || video, patches = Kind == MediaKind.Patches;
        if (!Enum.IsDefined(Kind) || Boundary < 1 || Width != model.Width || Positions != model.Context ||
            Markers == null || Merge < 1 || VariableGrid && Kind != MediaKind.GatedImage ||
            !VariableGrid && (Kind is MediaKind.GatedImage or MediaKind.Audio) && Merge != 1 ||
            (uint)Token >= (uint)model.Vocabulary ||
            Bos is { } bos && ((uint)bos >= (uint)model.Vocabulary || Reserved(bos)) ||
            gated && (model.Gated == null || FixedRows < 1 || !video && !VariableGrid && FixedRows > Positions) ||
            video && (Frames < 1 || ImageToken == VideoToken) ||
            patches && (model.Tower == null || Frames < 1 || FixedRows < 1 || Merge != 1 ||
                        (long)Frames * FixedRows > Positions) ||
            Tiling != null && (Kind != MediaKind.Image || Tiling.MaxTiles < 1) ||
            VideoDelimiters is { } outer && (Kind != MediaKind.Video || Delimiters == null ||
                VideoToken == null || (uint)VideoToken.Value >= (uint)model.Vocabulary || VideoToken == ImageToken ||
                (uint)outer.Start >= (uint)model.Vocabulary || (uint)outer.End >= (uint)model.Vocabulary ||
                outer.Start == outer.End || Reserved(outer.Start) || Reserved(outer.End) ||
                outer.Start == Delimiters.Start || outer.Start == Delimiters.End ||
                outer.End == Delimiters.Start || outer.End == Delimiters.End) ||
            Delimiters is { } ids && (model.Axes == null || Kind is not (MediaKind.Image or MediaKind.Video) ||
                Tiling != null || (uint)ids.Start >= (uint)model.Vocabulary || (uint)ids.End >= (uint)model.Vocabulary ||
                Reserved(ids.Start) || Reserved(ids.End) || ids.Start == ids.End) ||
            !patches && !video && Frames != 0 ||
            !gated && !patches && (model.Hybrid == null && Delimiters == null || FixedRows != 0))
            throw new InvalidDataException("Incompatible decoder and media geometry.");
    }
}

public sealed record MediaPrompt(string Text, MediaLayout Layout, MediaFile[] Files)
{
    public static MediaPrompt Create(MediaLayout layout, string? text, MediaFile[] files) =>
        new(layout.ResolveText(text), layout, files);

    public static MediaPrompt ForHybrid(HybridPipeline path, string? text, MediaMarkers markers, MediaFile[] files)
    {
        if (!path.Visual && !path.Listening) throw new ArgumentException("Expected a media input.", nameof(path));
        return Create(MediaLayout.ForHybrid(path, markers), text, files);
    }

    public static MediaPrompt ForGated(GatedDecoderGeometry model, string? text, MediaFile[] files, int videoFrames = 0,
        int inputGridRows = 0)
    {
        if (model.VisionConfig == null) throw new ArgumentException("Expected an image tower.", nameof(model));
        return Create(MediaLayout.ForGated(model, videoFrames, inputGridRows), text, files);
    }
}

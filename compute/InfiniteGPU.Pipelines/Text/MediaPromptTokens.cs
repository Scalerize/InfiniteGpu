using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Pipelines.Text;

internal readonly record struct MediaSpan(int Rows, int Tenths, long Offset = 0, int Part = 0, int Start = 0,
    int TileRows = 0, int TileColumns = 0, int Height = 0, int Width = 0);

/// <summary>One token layout for direct embeddings and chunked decoder sessions.</summary>
internal static class MediaPromptTokens
{
    internal static RotaryGridMap Coordinates(MediaSpan[] media, int merge)
    {
        if (merge < 1) throw new InvalidDataException("Invalid grid merge.");
        var grids = new RotaryGrid[media.Length];
        for (int i = 0; i < grids.Length; i++)
        {
            var span = media[i];
            if (span.Height <= 0 || span.Width <= 0 || span.Height % merge != 0 || span.Width % merge != 0 ||
                (long)(span.Height / merge) * (span.Width / merge) != span.Rows)
                throw new InvalidDataException("Invalid projected grid size.");
            grids[i] = new(span.Start, span.Height / merge, span.Width / merge);
        }
        return new(grids);
    }

    internal static int[] Encode(CheckpointTokenizer tokenizer, MediaLayout layout, string text, int vocabulary,
        MediaSpan[] media, int? speechStart = null)
    {
        var ids = new List<int>();
        if (layout.Kind == MediaKind.Patches)
        {
            if (layout.Frames != media.Length || layout.Frames < 1)
                throw new InvalidDataException("Unexpected number of projected frames.");
            Add(PatchPrompt.Start);
            for (int i = 0; i < media.Length; i++)
            {
                if (media[i].Rows != layout.FixedRows) throw new InvalidDataException("Unexpected patch count.");
                Add(PatchPrompt.Before);
                Insert(i, ids.Count);
                Add(PatchPrompt.After);
            }
            Add(text + PatchPrompt.End);
        }
        else if (layout.Kind == MediaKind.GatedVideo)
        {
            if (media.Length < 1 || media.Length > layout.Frames)
                throw new InvalidDataException("Invalid temporal group count.");
            bool markers = Marker("<|vid_start|>") && Marker("<|vid_end|>") && Marker("<|vid_frame_separator|>");
            if (layout.Bos is { } bos) ids.Add(bos);
            if (markers) Add("<|vid_start|>");
            for (int i = 0; i < media.Length; i++)
            {
                if (media[i].Tenths < 0 || i > 0 && media[i].Tenths < media[i - 1].Tenths ||
                    media[i].Rows < 1 || media[i].Rows > layout.FixedRows)
                    throw new InvalidDataException("Invalid video timeline or patch count.");
                if (markers) Add(FormattableString.Invariant($"Time: {media[i].Tenths / 10d:F1}s"));
                Insert(i, ids.Count);
                if (markers) Add(i == media.Length - 1 ? "<|vid_end|>" : "<|vid_frame_separator|>");
            }
            if (text.Length != 0) Add(text);
        }
        else if (layout.Kind == MediaKind.GatedImage && media.Length == 1 &&
            Marker("<|image_start|>") && Marker("<|image_end|>"))
        {
            if (layout.Bos is { } bos) ids.Add(bos);
            Add("<|image_start|>");
            Insert(0, ids.Count);
            Add("<|image_end|>");
            if (text.Length != 0) Add(text);
        }
        else if (layout.Kind == MediaKind.GatedImage)
        {
            if (media.Length > 1) throw new InvalidDataException("Expected a single image.");
            Add(text, true);
            if (layout.Bos is { } first && (ids.Count == 0 || ids[0] != first)) ids.Insert(0, first);
            if (media.Length > 0) Insert(0, layout.Bos == null ? 0 : 1);
        }
        else
        {
            var markers = layout.Markers;
            if (layout.ToolChat)
            {
                var slot = layout.ToolSlot(text);
                if (speechStart != null || media.Length == 0 || layout.Kind == MediaKind.Image && media.Length != 1 ||
                    tokenizer.Ids("<|vision_start|>") is not [var begin] || begin != layout.Delimiters!.Start ||
                    tokenizer.Ids("<|vision_end|>") is not [var end] || end != layout.Delimiters.End ||
                    tokenizer.Ids(layout.Kind == MediaKind.Video ? "<|video_pad|>" : "<|image_pad|>") is not [var pad] ||
                    pad != layout.Token)
                    throw new InvalidDataException("Incompatible tool chat projection or tokenizer.");
                // Preserve the system instructions, history, result turns and assistant prefix.
                // Only the reserved slot is expanded by the same grid processor used for plain prompts.
                Add(text[..slot.Start]);
                text = text[slot.End..];
            }
            bool chat = !layout.ToolChat && (media.Length > 0 || speechStart != null) && markers.HasChatTemplate &&
                Marker("<|im_start|>") && Marker("<|im_end|>");
            bool masked = !layout.ToolChat && !chat && markers.MaskedThinking && media.Length > 0 && Marker("[gMASK]") &&
                Marker("<sop>") && Marker("<|user|>") && Marker("<|assistant|>") && Marker("<think>");
            if (layout.Bos is { } bos) ids.Add(bos);
            if (chat) Add("<|im_start|>user\n");
            if (masked)
            {
                Add("[gMASK]<sop>");
                if (markers.MaxEffort && Marker("<|system|>")) Add("<|system|>Reasoning Effort: Max");
                Add("<|user|>");
            }
            if (media.Length > 0)
            {
                bool special = layout.Delimiters == null && layout.Tiling?.SpecialTokens != false;
                var first = media[0];
                long tiles = (long)first.TileRows * first.TileColumns;
                if (tiles != 0 && (layout.Tiling == null || tiles > layout.Tiling.MaxTiles ||
                    tiles < layout.Tiling.MinTiles || tiles + (layout.Tiling.Thumbnail ? 1 : 0) != media.Length))
                    throw new InvalidDataException("Tile grid does not match the image processor.");
                if (special && markers.VisionStartToken != null) Add(markers.VisionStartToken);
                if (layout.VideoDelimiters is { } opening) ids.Add(opening.Start);
                for (int i = 0; i < media.Length; i++)
                {
                    if (first.TileRows != media[i].TileRows || first.TileColumns != media[i].TileColumns)
                        throw new InvalidDataException("Inconsistent image tile grid.");
                    if (special && tiles != 0)
                    {
                        if (i == tiles) Add(markers.ImageThumbnail ?? ImageTiling.ThumbnailMarker);
                        else Add(ImageTiling.TileMarker(i / first.TileColumns + 1, i % first.TileColumns + 1));
                    }
                    if (media[i].Tenths >= 0 && layout.VideoDelimiters == null)
                        Add(FormattableString.Invariant($"<{media[i].Tenths / 10d:F1} seconds>"));
                    if (layout.Delimiters is { } before) ids.Add(before.Start);
                    Insert(i, ids.Count);
                    if (layout.Delimiters is { } after) ids.Add(after.End);
                    if (layout.VideoDelimiters != null)
                    {
                        if (media[i].Tenths < 0 || i > 0 && media[i].Tenths < media[i - 1].Tenths)
                            throw new InvalidDataException("Invalid video timeline.");
                        Add(FormattableString.Invariant($"{media[i].Tenths / 10d:F1} seconds"));
                    }
                }
                if (layout.VideoDelimiters is { } closing) ids.Add(closing.End);
                if (special && markers.VisionEndToken != null) Add(markers.VisionEndToken);
            }
            if (text.Length != 0) Add(text);
            if (chat) Add("<|im_end|>\n<|im_start|>assistant\n");
            if (masked) Add("<|assistant|><think>");
            if (chat && media.Length > 0 && speechStart == null && markers.EmptyThinking &&
                Marker("<think>") && Marker("</think>"))
            {
                Add("<think>");
                Add("</think>");
            }
            if (speechStart is { } start && (ids.Count == 0 || ids[^1] != start)) ids.Add(start);
        }
        if (ids.Count < 1 || ids.Count > layout.Positions) throw new InvalidDataException("Invalid prompt length.");
        return ids.ToArray();

        bool Marker(string value) => tokenizer.Ids(value) is [var id] && tokenizer.Decode([id], skipSpecial: false) == value;

        void Add(string value, bool special = false)
        {
            var tokens = tokenizer.Ids(value, special);
            if (tokens.Length > layout.Positions - ids.Count) throw new InvalidDataException("Prompt exceeds model context.");
            foreach (long id in tokens)
            {
                if ((ulong)id >= (ulong)vocabulary || layout.Reserved((int)id))
                    throw new InvalidDataException("Unbound media placeholder or invalid prompt token.");
                ids.Add((int)id);
            }
        }

        void Insert(int index, int position)
        {
            int rows = media[index].Rows;
            if (rows < 1 || rows > layout.Positions - ids.Count || (uint)layout.Token >= (uint)vocabulary)
                throw new InvalidDataException("Invalid media length or placeholder.");
            media[index] = media[index] with { Start = position };
            ids.InsertRange(position, Enumerable.Repeat(layout.Token, rows));
        }
    }
}

using System.Text.Json;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Cluster;

/// <summary>The control limit applies to the actual UTF-8 body, after JSON escaping.</summary>
public static class ControlPayload
{
    private static int Size<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message, Message.Options).Length;
    public static bool Fits<T>(T message) => Size(message) <= ClusterProtocol.ControlBytes;

    public static byte[] Encode<T>(T message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Message.Options);
        if (bytes.Length > ClusterProtocol.ControlBytes) throw new InvalidDataException("Control message exceeds the frame limit.");
        return bytes;
    }

    /// <summary>Reserve the shared layout once. Each prompt receives its own signed list on demand.</summary>
    public static int MediaTextCapacity(MediaLayout layout, int parts, long totalBytes, int maximumUrlBytes)
    {
        if (parts <= 0 || totalBytes <= 0 || maximumUrlBytes <= 0) return -1;
        var file = new MediaFile("", totalBytes, new string('0', 64));
        long partBytes = (long)Size(file) + maximumUrlBytes;
        // The serialized empty list already contains its delimiters. Add one comma per extra file.
        long remaining = ClusterProtocol.ControlBytes - parts * partBytes - (parts - 1L);
        var markers = layout.Markers;
        long minimum = (long)(markers.AudioStartToken?.Length ?? 0) + (markers.VisionStartToken?.Length ?? 0) +
            (markers.VisionEndToken?.Length ?? 0) + (markers.ImageThumbnail?.Length ?? 0);
        if (remaining < minimum) return -1;
        return checked((int)remaining - Size(new MediaPrompt("", layout, [])));
    }

    public static bool FitsText(string text, int capacity) => text.Length <= capacity &&
        JsonEncodedText.Encode(text, Message.Options.Encoder).EncodedUtf8Bytes.Length <= capacity;
}

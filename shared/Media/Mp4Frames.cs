using System;
using System.IO;
using System.Threading;
using OpenCvSharp;

namespace InfiniteGPU.Media;

/// <summary>Both execution paths supply one frame of BGR bytes at a time.
/// The caller owns a new path in its private work directory.</summary>
internal static class Mp4Frames
{
    internal delegate void Render(int frame, Span<byte> destination);

    internal static void Write(string path, int width, int height, int count, int fps,
        long maximum, CancellationToken ct, Render render)
    {
        ct.ThrowIfCancellationRequested();
        if (width <= 0 || height <= 0 || ((height | width) & 1) != 0 ||
            (long)width * height > Array.MaxLength / 3 || count < 1 || fps < 1 || maximum <= 0)
            throw new InvalidDataException("Invalid MP4 dimensions, duration or size limit.");
        using (var encoder = new VideoWriter(path, FourCC.FromFourChars('m', 'p', '4', 'v'),
                   fps, new Size(width, height)))
        using (var frame = new Mat(height, width, MatType.CV_8UC3))
        {
            if (!encoder.IsOpened() || !frame.IsContinuous()) throw new NotSupportedException("MP4 encoding is unavailable.");
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                render(i, frame.AsSpan<byte>());
                encoder.Write(frame);
                if (new FileInfo(path).Length > maximum) throw new InvalidDataException("The video is too large.");
            }
        }
        ct.ThrowIfCancellationRequested();
        long bytes = new FileInfo(path).Length;
        if (bytes < 1 || bytes > maximum) throw new InvalidDataException("Invalid output file size.");
    }
}

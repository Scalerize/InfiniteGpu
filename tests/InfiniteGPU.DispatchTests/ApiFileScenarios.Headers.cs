using System.Buffers.Binary;
using System.Text;
using InfiniteGPU.Backend.Features.Templates.Domain;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        private static void HeaderChecks()
        {
            Require(ImageHeader.Read(Image) == new SourceResolution(1, 1) && ImageHeader.Read(Image.AsSpan(0, 23)) == default);
            byte[] jpeg = [255, 216, 255, 224, 0, 4, 17, 0, 255, 255, 194, 0, 11, 8, 0, 9, 0, 8, 1, 0, 0, 0];
            byte[] extended = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBPVP8X"u8, 10, 0, 0, 0, 0, 0, 0, 0, 7, 0, 0, 8, 0, 0];
            byte[] lossy = [.. extended[..12], .. "VP8 "u8, 10, 0, 0, 0, 0, 0, 0, 157, 1, 42, 8, 0, 9, 0];
            byte[] lossless = [.. extended[..12], .. "VP8L"u8, 10, 0, 0, 0, 47, 7, 0, 2, 0, 0, 0, 0, 0, 0];
            foreach (var sample in new[] { jpeg, extended, lossy, lossless }) Require(ImageHeader.Read(sample).Pixels == 72);

            static byte[] Box(string name, byte[] data)
            {
                byte[] bytes = [0, 0, 0, 0, .. Encoding.ASCII.GetBytes(name), .. data];
                BinaryPrimitives.WriteInt32BigEndian(bytes, bytes.Length);
                return bytes;
            }

            var format = Box("avc1", [.. new byte[24], 0, 8, 0, 9]);
            var samples = Box("stsd", [.. new byte[7], 1, .. format]);
            var handler = Box("hdlr", [.. new byte[8], .. "vide"u8]);
            var track = Box("trak", Box("mdia", [.. handler, .. Box("minf", Box("stbl", samples))]));
            var movie = Box("moov", [.. Box("mvhd", []), .. track]);
            byte[] prefix = [.. Box("ftyp", [.. "isom"u8]), .. Box("mdat", new byte[1024])];
            byte[] mp4 = [.. prefix, .. movie];
            Require(VideoHeader.Read(mp4.AsSpan(0, 24), out long offset) == default && offset == prefix.Length);
            Require(VideoHeader.Movie(mp4.AsSpan((int)offset), out _) == new SourceResolution(8, 9));
            byte[] mkv = [26, 69, 223, 163, 128, 24, 83, 128, 103, 255, 22, 84, 174, 107, 138, 174, 136,
                224, 134, 176, 129, 8, 186, 129, 9];
            byte[] avi = [.. "RIFF"u8, 0, 0, 0, 0, .. "AVI LIST"u8, 0, 0, 0, 0, .. "hdrlavih"u8,
                .. new byte[36], 8, 0, 0, 0, 9, 0, 0, 0];
            foreach (var sample in new[] { avi, mkv, mp4 })
            {
                Require(VideoHeader.Read(sample, out _) == new SourceResolution(8, 9));
                for (int end = 0; end < sample.Length; end++)
                    Require(VideoHeader.Read(sample.AsSpan(0, end), out _) == default);
            }

            BinaryPrimitives.WriteUInt32BigEndian(mp4.AsSpan(12), uint.MaxValue);
            Require(VideoHeader.Read(mp4, out long skip) == default && skip > mp4.Length);
            var random = new Random(9301);
            byte[] noise = new byte[512];
            for (int i = 0; i < 2048; i++)
            {
                random.NextBytes(noise);
                int length = random.Next(12, noise.Length);
                var input = noise.AsSpan(0, length);
                var start = (i % 3) switch { 0 => jpeg, 1 => mkv, _ => mp4 };
                start.AsSpan(0, random.Next(2, Math.Min(start.Length, length))).CopyTo(input);
                Require(VideoHeader.Read(input, out _).Pixels >= 0 && ImageHeader.Read(input).Pixels >= 0);
            }
            Console.WriteLine("PASS bounded PNG, JPEG, WebP, MP4, Matroska and AVI headers, truncation and invalid lengths.");
        }
    }
}

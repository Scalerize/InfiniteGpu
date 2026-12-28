using OpenCvSharp;

internal static class VideoFixture
{
    internal const int FrameCount = 24;
    internal const int Side = 256;

    internal static void Create(string file)
    {
        using var writer = new VideoWriter(file, FourCC.FromFourChars('m', 'p', '4', 'v'), 12, new Size(Side, Side));
        if (!writer.IsOpened()) throw new InvalidOperationException("MP4 encoder unavailable.");
        using var data = new Mat(Side, Side, MatType.CV_8UC3);
        for (int i = 0; i < FrameCount; i++)
        {
            data.SetTo(Scalar.Black);
            Cv2.Circle(data, new Point(32 + i * 8, 128), 30, Scalar.Red, -1);
            writer.Write(data);
        }
    }

    internal static byte[] Bytes()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp4");
        try
        {
            Create(path);
            return File.ReadAllBytes(path);
        }
        finally { File.Delete(path); }
    }
}

using InfiniteGPU.Compute.Speech;

internal static class AudioFixture
{
    internal const string LongForm =
        "Hello, welcome to the test. Today we are going to take a train to a small town by the sea. " +
        "We buy our tickets at the station and sit near the window. " +
        "The morning light shines on the fields and the river as we leave the city. " +
        "After a short walk from the station we find a quiet place to eat our lunch. " +
        "In the afternoon we visit a museum and take a few pictures. " +
        "We stop at a bakery on the way back. The baker gives us fresh bread and a warm cup of tea. " +
        "Before we leave the square we send a postcard to our friends in London. " +
        "It is time to go home. Thank you for listening and have a wonderful evening.";

    internal static double Seconds(byte[] file) =>
        (file.Length - PcmWave.HeaderSize) / (PcmWave.ReadRate(file, file.Length) * 2d);

    internal static byte[] RepeatAudio(byte[] shortClip, int seconds)
    {
        int rate = PcmWave.ReadRate(shortClip, shortClip.Length);
        var samples = shortClip.AsSpan(PcmWave.HeaderSize);
        int count = checked((seconds * rate * 2 + samples.Length - 1) / samples.Length);
        byte[] file = new byte[checked(PcmWave.HeaderSize + count * samples.Length)];
        PcmWave.WriteHeader(file, rate, file.Length - PcmWave.HeaderSize);
        for (int i = 0; i < count; ++i) samples.CopyTo(file.AsSpan(PcmWave.HeaderSize + i * samples.Length));
        return file;
    }
}

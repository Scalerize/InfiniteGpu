using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.Node;

internal static class TokenRenderer
{
    // This command is accepted only after the AppContainer and memory checks.
    internal static int Run()
    {
        string workspace = Path.GetTempPath();
        var (directory, ids) = TextDecoding.ReadVerified(workspace);
        using var tokenizer = new DecoderTokenizer(directory, workspace);
        string text = tokenizer.Decode(ids);
        if (text.Length > 131072 || text.Contains('\0')) throw new InvalidDataException("Invalid decoder output.");
        byte[] response = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, text });
        if (response.Length > 128 << 10) throw new InvalidDataException("Oversized decoder output.");
        using var output = Console.OpenStandardOutput();
        output.Write(response);
        return 0;
    }
}

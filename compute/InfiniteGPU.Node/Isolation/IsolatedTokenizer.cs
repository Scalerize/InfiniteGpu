using System.Runtime.InteropServices;
using System.Text;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.Node;

/// <summary>The native tokenizer sees only the staged tokenizer.json in the calculation profile.</summary>
internal sealed class IsolatedTokenizer(DecoderChannel channel, int limit, CancellationToken ct, bool allowEmpty = false)
    : IDecoderTokenizer
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public int[] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!allowEmpty) ArgumentException.ThrowIfNullOrEmpty(text);
        var encoded = channel.Exchange(MessageKind.EncodeText, Utf8.GetBytes(text), limit, ct);
        return ReadIds(encoded);
    }

    public string Decode(IEnumerable<int> tokens)
    {
        var ids = tokens as int[] ?? tokens.ToArray();
        return Utf8.GetString(channel.Exchange(MessageKind.DecodeTokens, MemoryMarshal.AsBytes(ids.AsSpan()), limit, ct));
    }

    internal static async ValueTask RespondAsync(DecoderChannel pipe, Message message, IDecoderTokenizer tokenizer,
        int limit, CancellationToken ct)
    {
        var result = message.Kind switch
        {
            MessageKind.EncodeText => MemoryMarshal.AsBytes(tokenizer.Encode(Utf8.GetString(message.Body)).AsSpan()).ToArray(),
            MessageKind.DecodeTokens => Utf8.GetBytes(tokenizer.Decode(ReadIds(message.Body))),
            _ => throw new InvalidDataException("Invalid tokenizer operation.")
        };
        if (result.Length > limit) throw new InvalidDataException("Tokenizer result exceeds the job memory budget.");
        await pipe.SendAsync(message.Kind, result, ct);
    }

    private static int[] ReadIds(byte[] body)
    {
        if (body.Length % sizeof(int) != 0) throw new InvalidDataException("Invalid token ID array.");
        return MemoryMarshal.Cast<byte, int>(body).ToArray();
    }
}

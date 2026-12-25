using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Pipelines.Speech;
using InfiniteGPU.Pipelines.Text;

internal static class SpeechPromptChecks
{
    internal static void Verify()
    {
        VerifyConditioning();
        var config = new SequenceConfiguration
            { ModelType = "local", DecoderStartTokenId = 7, VocabSize = 128, MaxTargetPositions = 16 };
        var settings = new GenerationSettings
        {
            Languages = new() { ["<|fr|>"] = 31, ["<|en|>"] = 29 },
            Tasks = new() { ["transcribe"] = 45, ["translate"] = 47 },
            NoTimestampsTokenId = 53
        };
        var legacy = settings with { ForcedDecoderIds = [[1, null], [2, 45]] };
        var fixedEnglish = settings with { ForcedDecoderIds = [[1, 29], [2, 45], [3, 53]] };
        Verify(settings, null, [7, null, 45, 53]);
        Verify(settings, "  FR ", [7, 31, 45, 53]);
        Verify(legacy, null, [7, null, 45, 53]);
        Verify(legacy, "<|en|>", [7, 29, 45, 53]);
        Verify(fixedEnglish, null, [7, 29, 45, 53]);
        Verify(fixedEnglish, "fr", [7, 31, 45, 53]);
        Verify(new(), null, [7]);
        Reject(settings, "de");
        Reject(settings with { Languages = new() { ["fr"] = 30, ["<|FR|>"] = 31 } }, "fr");
        Reject(settings with { Languages = new() { ["fr"] = 128 } }, "fr");
        Reject(settings with { ForcedDecoderIds = [[3, 17]] }, null);
        Reject(settings with { ForcedDecoderIds = [[1, -1]] }, null);
        Console.WriteLine("PASS speech prompts, automatic and explicit language, optional control tokens, malformed maps.");

        void Verify(GenerationSettings generation, string? language, int?[] expected)
        {
            if (!SpeechGeneration.Resolve(config, generation, language).Prefix.SequenceEqual(expected))
                throw new InvalidDataException("A speech prefix changed.");
        }

        void Reject(GenerationSettings generation, string? language)
        {
            try { SpeechGeneration.Resolve(config, generation, language); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("An invalid speech prefix was accepted.");
        }
    }

    private static void VerifyConditioning()
    {
        var source = new CrossAttentionGeometry("tower.", "vocab", "vocab", 7, 3, 4,
            false, true, false, false, "\0", false).WithPrefix([2, null, 3, 4]);
        const int stride = 24 + 7 * 12 * sizeof(float);
        if (source.Windows(9 + 2 * stride, 1, 12) != 2 || source.Windows(18 + 2 * stride, 2, 12) != 2 ||
            source.PrefixCalls(3, false) != 2 || source.PrefixCalls(128, true) != 1 ||
            source.PrefixCalls(2, false) != 3 || source.PrefixCalls(2, true) != 2 ||
            SourceTransfer.For(source, 2, 2, 1) != new SourceTransfer(14, 8, 1, 1))
            throw new InvalidDataException("Encoder transfer accounting changed.");
        Invalid(() => source.Windows(8 + 2 * stride, 1, 12));
        Invalid(() => source.Windows(10 + 2 * stride, 1, 12));
        Invalid(() => source.Windows(18 + stride, 2, 12));
        var request = new DecoderRequest(DecoderOp.Source, Guid.NewGuid(), 2, Activations: [0.125f, -0.5f]);
        var raw = DecoderCodec.Encode(request);
        var compact = DecoderCodec.Encode(request, true);
        var decoded = DecoderCodec.ReadRequest(compact);
        if (raw.Length != compact.Length + 4 || decoded.Op != DecoderOp.Source || decoded.Session != request.Session ||
            decoded.Position != request.Position || !decoded.Activations!.AsSpan().SequenceEqual(request.Activations))
            throw new InvalidDataException("Lossless source transfer failed.");
        Invalid(() => DecoderCodec.Encode(request with { Tokens = [1] }));
        Invalid(() => DecoderCodec.Encode(request with { ExtendedContext = true }));
        Invalid(() => DecoderCodec.Encode(request with { StepSize = 1 }));
        Invalid(() => DecoderCodec.Encode(request with { Position = -1 }));

        static void Invalid(Action check)
        {
            try { check(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("An invalid conditional request was accepted.");
        }
    }
}

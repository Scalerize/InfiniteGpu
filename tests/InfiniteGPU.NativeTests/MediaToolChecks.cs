using System.Text.Json;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Pipelines.Text;

internal static class MediaToolChecks
{
    // Qwen/Qwen3.5-0.8B at 2fc06364715b967f1860aea9cf38778875588b17.
    // Optional real vocabulary check. No weights, model code or network required.
    internal static void Pinned(string directory)
    {
        using var source = File.OpenRead(Path.Combine(directory, "tokenizer.json"));
        if (Convert.ToHexString(SHA256.HashData(source)) !=
            "5F9E4D4901A92B997E463C1F46055088B6CCA5CA61A6522D1B9F64C4BB81CB42")
            throw new InvalidDataException("Expected the pinned Qwen3.5-0.8B tokenizer.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-ToolVocabulary-");
        try
        {
            using var tokenizer = new CheckpointTokenizer(directory, temp.FullName);
            const string history = "<|im_start|>system\n# Tools\n<tools></tools><|im_end|>\n<|im_start|>user\n";
            const string suffix = "Que vois-tu ?<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n";
            const string result = "<tool_call>\n<function=describe>\n<parameter=name>\nété\n</parameter>\n</function>\n</tool_call>";
            if (tokenizer.Decode(tokenizer.Ids(result)) != result)
                throw new InvalidDataException("A call delimiter was stripped from the decoded text.");
            foreach (bool video in new[] { false, true })
            {
                var layout = new MediaLayout(video ? MediaKind.Video : MediaKind.Image, 1, 1024, 512,
                    null, 248056, 248057, null, 2, 0, new MediaMarkers(true) { EmptyThinking = true })
                    { Delimiters = new(248053, 248054), ToolChat = true };
                string pad = video ? "<|video_pad|>" : "<|image_pad|>";
                string slot = "<|vision_start|>" + pad + "<|vision_end|>";
                string expanded = (video ? "<0.0 seconds>" : "") + "<|vision_start|>" + pad + pad + "<|vision_end|>";
                int[] actual = MediaPromptTokens.Encode(tokenizer, layout, history + slot + suffix, 248320,
                    [new(2, video ? 0 : -1)]);
                if (!tokenizer.Ids(history + expanded + suffix).SequenceEqual(actual.Select(t => (long)t)))
                    throw new InvalidDataException("Unexpected token sequence for the pinned tool chat vocabulary.");
            }
            Console.WriteLine("PASS pinned Qwen3.5-0.8B tokenizer, image, video, assistant prefix and XML tool decoding.");
        }
        finally { temp.Delete(true); }
    }

    internal static void Run()
    {
        CheckChatTerminator();
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-ToolChat-");
        try
        {
            string[] specials = ["<|im_start|>", "<|im_end|>", "<|vision_start|>", "<|vision_end|>",
                "<|image_pad|>", "<|video_pad|>", "<think>", "</think>", "<tool_response>", "</tool_response>"];
            string[] vocabulary = ["UNK", .. specials, "user", "assistant", "system", "question", "result"];
            var lexicon = vocabulary.Select((term, id) => (term, id)).ToDictionary(x => x.term, x => x.id);
            var tokenizerJson = new
            {
                version = "1.0", pre_tokenizer = new { type = "WhitespaceSplit" },
                model = new { type = "WordLevel", vocab = lexicon, unk_token = "UNK" },
                added_tokens = specials.Select(content => new
                {
                    id = lexicon[content], content, single_word = false, lstrip = false, rstrip = false,
                    normalized = false, special = true
                })
            };
            File.WriteAllText(Path.Combine(temp.FullName, "tokenizer.json"), JsonSerializer.Serialize(tokenizerJson));
            using var tokenizer = new CheckpointTokenizer(temp.FullName, temp.FullName);
            const string history = "<|im_start|>system\n<tools><|im_end|>\n<|im_start|>user\n";
            const string suffix = "question<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n";
            const string followUp = "<tool_call><|im_end|>\n<|im_start|>user\n<tool_response>\nresult\n</tool_response>" +
                "<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n";
            foreach (bool video in new[] { false, true })
            {
                var layout = new MediaLayout(video ? MediaKind.Video : MediaKind.Image, 1, 16, 512,
                    null, 5, 6, null, 2, 0, new MediaMarkers(true) { EmptyThinking = true })
                    { Delimiters = new(3, 4), ToolChat = true };
                string slot = video ? "<|vision_start|><|video_pad|><|vision_end|>" :
                    "<|vision_start|><|image_pad|><|vision_end|>";
                string chat = history + slot + suffix + followUp;
                var encoded = ControlPayload.Encode(new MediaPrompt(chat, layout, []));
                var received = new Message(MessageKind.Media, encoded).Read<MediaPrompt>(MessageKind.Media);
                if (received.Layout != layout || received.Text != chat)
                    throw new InvalidDataException("A tool prompt changed during transport.");
                MediaSpan[] spans = video ? [new(2, 0), new(3, 5)] : [new(2, -1)];
                var tokens = MediaPromptTokens.Encode(tokenizer, layout, chat, vocabulary.Length, spans);
                string projected = video ?
                    "<0.0 seconds><|vision_start|><|video_pad|><|video_pad|><|vision_end|>" +
                    "<0.5 seconds><|vision_start|><|video_pad|><|video_pad|><|video_pad|><|vision_end|>" :
                    "<|vision_start|><|image_pad|><|image_pad|><|vision_end|>";
                var expected = tokenizer.Ids(history + projected + suffix + followUp);
                if (!expected.SequenceEqual(tokens.Select(id => (long)id)) ||
                    spans.Any(span => tokens[span.Start - 1] != 3 || tokens[span.Start + span.Rows] != 4 ||
                        tokens.AsSpan(span.Start, span.Rows).ContainsAnyExcept(layout.Token)))
                    throw new InvalidDataException("The generated chat or projected activation offsets changed.");
                foreach (var invalid in new[] { "question", history + slot + slot + suffix, slot + suffix,
                    history + slot + suffix + "<|im_start|>user\nquestion", chat + "<|video_pad|>" })
                {
                    try { _ = MediaPromptTokens.Encode(tokenizer, layout, invalid, vocabulary.Length, spans); }
                    catch (InvalidDataException) { continue; }
                    throw new InvalidDataException("An ambiguous tool projection was accepted.");
                }
                try { _ = MediaPromptTokens.Encode(tokenizer, layout with { ToolChat = false }, chat, vocabulary.Length, spans); }
                catch (InvalidDataException) { continue; }
                throw new InvalidDataException("A plain user prompt enabled tool projection.");
            }
            Console.WriteLine("PASS image and video tool chat, single framing, follow-up, transport and projection offsets.");
        }
        finally { temp.Delete(true); }
    }

    private static void CheckChatTerminator()
    {
        var decoder = new DecoderConfig
        {
            ModelType = "qwen3", NumHiddenLayers = 1, HiddenSize = 16, NumAttentionHeads = 1,
            IntermediateSize = 32, VocabSize = 16, MaxPositionEmbeddings = 512,
            EosTokenId = JsonSerializer.SerializeToElement(1)
        };
        var settings = JsonElement.Parse("""
            {"eos_token":"<|im_end|>","added_tokens_decoder":{"2":{"content":"<|im_end|>","special":true}}}
            """);
        var chat = decoder.WithChatTerminator(settings);
        if (!chat.IsEnd(1) || !chat.IsEnd(2) || chat.IsEnd(3) || decoder.IsEnd(2) ||
            decoder.WithChatTerminator(JsonElement.Parse(settings.GetRawText().Replace("true", "false"))).IsEnd(2))
            throw new InvalidDataException("A chat terminator was lost or inferred from ordinary text.");
        try { _ = decoder.WithChatTerminator(JsonElement.Parse(settings.GetRawText().Replace("\"2\"", "\"16\""))); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("An out-of-vocabulary chat terminator was accepted.");
    }
}

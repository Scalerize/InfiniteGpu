using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    private const string Template = """
        {{- bos_token -}}
        {%- set enable_thinking = enable_thinking | default(false) -%}
        {%- if add_generation_prompt -%}
            {{- "<|im_start|>assistant\n" -}}
            {%- if enable_thinking -%}
                {{- "<think>" -}}
            {%- else -%}
                {{- "<think></think>" -}}
            {%- endif -%}
        {%- endif -%}
        """;

    private static async Task CheckMarkersAsync(string source)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Media-Template-");
        try
        {
            string root = temp.FullName;
            string PathTo(string name) => Path.Combine(root, name);
            string From(string name) => Path.Combine(source, name);
            File.Copy(From("model.safetensors"), PathTo("model.safetensors"));
            var config = JsonNode.Parse(File.ReadAllBytes(From("config.json")))!;
            config["audio_start_token_id"] = 17;
            config["mixed_start_token_id"] = 18;
            File.WriteAllText(PathTo("config.json"), config.ToJsonString());
            File.WriteAllText(PathTo("chat_template.jinja"), Template);
            var vocabulary = JsonNode.Parse(File.ReadAllBytes(From("tokenizer.json")))!;
            string[] specials = ["<|im_start|>", "<|im_end|>", "<think>", "</think>"];
            for (int i = 0; i < specials.Length; i++)
            {
                var entries = vocabulary["model"]!["vocab"]!.AsObject();
                entries.Remove($"v{19 + i}");
                entries[specials[i]] = 19 + i;
            }
            vocabulary["added_tokens"] = JsonSerializer.SerializeToNode(specials.Select((content, i) => new
            {
                id = 19 + i, content, single_word = false, lstrip = false, rstrip = false, normalized = false, special = true
            }));
            File.WriteAllText(PathTo("tokenizer.json"), vocabulary.ToJsonString());
            using var hub = new HubClient(new RepositoryFixture(root));
            var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
            var path = bundle.Network!.Hybrid!.Model.ForTask("image-text-to-text", 3);
            var model = path.Model.Text;
            if (model is not { AudioStartToken: 17, MixedStartToken: 18 } || model != bundle.Decoder?.Config.Hybrid)
                throw new InvalidDataException("Mismatch between direct and cooperative output policies.");
            var markers = HybridInference.ReadMarkers(root);
            if (!markers.EmptyThinking || markers != bundle.Markers || markers != Embedded(Template))
                throw new InvalidDataException("Lost assistant marker flags.");
            if (Embedded("").HasChatTemplate || MediaMarkers.Read(null).HasChatTemplate)
                throw new InvalidDataException("A missing template produced conversation tokens.");
            foreach (string altered in new[]
            {
                "", Template.Replace("false", "true"), Template.Replace("<think></think>", "{{ unsafe() }}"),
                Template.Replace("add_generation_prompt", "other"), Template + "\n{{ unsafe() }}",
                new string('x', 8192) + "\n" + Template.Replace("enable_thinking =", "other =")
            })
                if (Embedded(altered).EmptyThinking) throw new InvalidDataException("Accepted a different prompt template.");
            var layout = MediaLayout.ForHybrid(path, markers);
            using var tokenizer = new CheckpointTokenizer(root, root);
            var ids = MediaPromptTokens.Encode(tokenizer, layout, "v2", model.Vocabulary, [new(2, -1)]);
            if (ids is not [.., 21, 22]) throw new InvalidDataException("Lost empty assistant prefix.");
            var ordinary = layout with { Markers = markers with { EmptyThinking = false } };
            var raw = MediaPromptTokens.Encode(tokenizer, ordinary, "v2", model.Vocabulary, [new(2, -1)]);
            if (!ids.AsSpan(0, ids.Length - 2).SequenceEqual(raw))
                throw new InvalidDataException("Template changed ordinary prompt tokens.");
            using var unknown = new CheckpointTokenizer(source, root);
            var fallback = MediaPromptTokens.Encode(unknown, layout, "v2", model.Vocabulary, [new(2, -1)]);
            var plain = MediaPromptTokens.Encode(unknown, layout with { Markers = new(false) }, "v2",
                model.Vocabulary, [new(2, -1)]);
            if (!fallback.SequenceEqual(plain))
                throw new InvalidDataException("An unknown token was treated as a chat marker.");
            CheckScores(model);
            Console.WriteLine("PASS media response mode, literal template suffix and text-only logits");
        }
        finally { temp.Delete(true); }

        static MediaMarkers Embedded(string value) =>
            MediaMarkers.Read(JsonSerializer.SerializeToElement(new { chat_template = value }));
    }

    private static void CheckScores(HybridTextGeometry model)
    {
        using var scope = NewDisposeScope();
        var scores = arange(model.Vocabulary, dtype: ScalarType.Float32).view(1, -1).repeat(2, 1);
        var original = scores.clone();
        MediaTextScores.Apply(scores, model, mediaToText: false);
        MediaTextScores.Apply(scores, model with { AudioStartToken = null, MixedStartToken = null }, mediaToText: true);
        if (!scores.allclose(original, 0, 0)) throw new InvalidDataException("Suppressed text or unconfigured markers.");
        MediaTextScores.Apply(scores, model, mediaToText: true);
        var values = scores.data<float>().ToArray();
        for (int i = 0; i < values.Length; i++)
        {
            int id = i % model.Vocabulary;
            float expected = id is 17 or 18 ? float.NegativeInfinity : id;
            if (values[i] != expected) throw new InvalidDataException("Unexpected token mask.");
        }
        try { MediaTextScores.Apply(scores, model with { AudioStartToken = model.Vocabulary }, mediaToText: true); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted a marker beyond the language vocabulary.");
    }
}

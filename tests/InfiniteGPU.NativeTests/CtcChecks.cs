using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;

internal static class CtcChecks
{
    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        VerifyMetadata();
        CtcProjectionChecks.Verify();
        if (args.Length == 0) return;
        if (args is not [var path, var speech, .. var capture] || capture.Length > 1)
            throw new ArgumentException("Expected a CTC checkpoint with vocab.json, recorded speech and optional export directory.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Ctc-");
        try
        {
            string target = temp.CreateSubdirectory("renamed").FullName;
            string Source(string name) => Path.Combine(path, name);
            string Destination(string name) => Path.Combine(target, name);
            foreach (var item in new[] { "config.json", "model.safetensors", "preprocessor_config.json", "tokenizer_config.json" })
                if (File.Exists(Source(item))) File.Copy(Source(item), Destination(item));
            var plain = File.ReadAllBytes(Source("vocab.json"));
            var table = JsonSerializer.Deserialize<Dictionary<string, int>>(plain)!;
            int width = table.Count;
            var original = await Transcribe(path);
            if (string.IsNullOrWhiteSpace(original.Text)) throw new InvalidDataException("Expected a non-empty reference.");

            const string external = "vocab.json", bundled = "tokenizer.json";
            await Inspect(null);
            File.WriteAllText(Destination(external), """{"x":0,"y":0}""");
            await Inspect(null);
            var symbols = table.Where(pair => pair.Value < width - 1).ToDictionary();
            var added = table.Single(pair => pair.Value == width - 1);
            File.WriteAllBytes(Destination(bundled), JsonSerializer.SerializeToUtf8Bytes(new
            {
                model = new { type = "WordLevel", vocab = symbols },
                decoder = new { type = "CTC" },
                added_tokens = new[] { new { id = added.Value, content = added.Key } }
            }));
            await Inspect(bundled);
            File.Delete(Destination(external));
            await Inspect(bundled);
            var nested = await Transcribe(target, capture);
            if (nested.Text != original.Text || nested.OutputUnits != original.OutputUnits)
                throw new InvalidDataException("The choice of CTC dictionary changed the transcript.");
            File.WriteAllBytes(Destination(external), plain);
            await Inspect(external);
            Console.WriteLine($"PASS CTC {width} symbols, identical plain/bundled transcripts, missing and malformed tables isolated.");

            Task<PipelineReply> Transcribe(string source, params string[] export) =>
                AcousticChecks.RunAsync([source, speech, "-", "5", "1", "2", "2", "automatic-speech-recognition", .. export], ct);

            async Task Inspect(string? selected)
            {
                using var hub = new HubClient(new RepositoryFixture(target));
                var model = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct)).ForCatalog();
                if (model.Supports("automatic-speech-recognition") != (selected != null) ||
                    model.Network?.Waveform?.MissingCtcVocabulary != (selected == null) ||
                    !model.Supports("audio-feature-extraction"))
                    throw new InvalidDataException("Unexpected capabilities for the CTC projection.");
                var features = model.ForTask("audio-feature-extraction", 1).Network!;
                if (features.UsesTokenizer(new(0, features.Blocks)) || features.Includes("lm_head.weight", new(0, features.Blocks)))
                    throw new InvalidDataException("The feature-only job includes a CTC head.");
                if (selected == null) return;
                var dictionary = model.Files.Single(f => f.Name is external or bundled);
                if (dictionary.Name != selected) throw new InvalidDataException("Incorrect CTC source.");
            }
        }
        finally { temp.Delete(true); }
    }

    private static void VerifyMetadata()
    {
        const string multilingual = """{"fr":{"<pad>":0,"É":1," ":2},"it":{"<pad>":0,"È":1," ":2}}""";
        const string settings = """
            {"target_lang":"fr","word_delimiter_token":" ","do_lower_case":true,
             "replace_word_delimiter_char":"-","added_tokens_decoder":{"3":{"content":"A"}}}
            """;
        if (Read(multilingual, settings).Decode([1, 2, 3]) != "é-a")
            throw new InvalidDataException("Lost the selected language or tokenizer options.");
        if (Read("""{"*":0,"B":1,"|":2}""", additions: """{"Z":3}""").Decode([1, 2, 3]) != "B Z")
            throw new InvalidDataException("Missing an explicit CTC symbol.");
        Reject(multilingual);
        Reject(multilingual, """{"target_lang":"xx"}""");
        Reject("""{"a":0,"a":1,"c":2,"d":3}""");
        Reject("""{"a":0,"b":1,"c":2,"d":2}""");
        Reject("""{"a":0,"b":1,"c":2}""");
        Reject("""{"a":0,"b":1,"c":2,"d":-1}""");
        Reject("""{"a":0,"b":1,"c":2,"d":3}""", """{"pad_token":"b"}""");
        Reject("""{"a":0,"b":1,"c":2,"d":3}""", additions: """{"z":2}""");
        Reject("""{"model":{"vocab":{"a":0,"b":1,"c":2,"d":3}},"decoder":{"type":"ByteLevel"}}""", fast: true);
        Console.WriteLine("PASS CTC symbols, explicit languages, additions, incomplete and incompatible metadata.");

        static CtcVocabulary Read(string json, string? options = null, string? additions = null, bool fast = false)
        {
            static byte[]? Encode(string? value) => value == null ? null : Encoding.UTF8.GetBytes(value);
            return CtcVocabulary.Read(4, 0, fast ? null : Encode(json), fast ? Encode(json) : null,
                Encode(options), Encode(additions), default);
        }

        static void Reject(string json, string? options = null, string? additions = null, bool fast = false)
        {
            try { Read(json, options, additions, fast); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Invalid CTC metadata was accepted.");
        }
    }
}

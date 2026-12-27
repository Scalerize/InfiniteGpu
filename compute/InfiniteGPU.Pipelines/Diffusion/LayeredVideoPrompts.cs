using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Capture evenly spaced causal hidden states. Keep unpadded rows so
/// masked text never consumes attention or crosses worker boundaries.</summary>
internal sealed partial class LayeredVideoPrompts(StageContext stage, CausalPromptSettings config)
{
    // Qwen3VLTextEncoder and format_av_prompt, NVlabs/Sana (Licenses/Sana.txt).
    private const string Prefix = "<|im_start|>system\nDescribe the image by detailing the color, shape, size, texture, quantity, text, spatial relationships of the objects and background:<|im_end|>\n<|im_start|>user\n";
    private const string Suffix = "<|im_end|>\n<|im_start|>assistant\n";
    private const int Captures = AudioVideoTransformer.Captures;
    private const int MaxPrefix = AudioVideoTransformer.MaximumPrefix;
    private int Maximum => Math.Min(stage.Limits.DiffusionTextLength, AudioVideoTransformer.MaximumPrompt);
    internal int Layers => config.NumHiddenLayers;
    private int Stride => Layers / Captures;

    [GeneratedRegex(@"(?:^|(?<=\s))(integrated_multimodal_description|overall_soundscape|non_diegetic_music)\s*:\s*",
        RegexOptions.CultureInvariant)]
    private static partial Regex Section();

    private static string Format(string prompt)
    {
        string[] fields = ["integrated_multimodal_description", "overall_soundscape", "non_diegetic_music"];
        var matches = Section().Matches(prompt);
        if (matches.Count == 0 || matches[0].Groups[1].Value != fields[0])
            return string.IsNullOrWhiteSpace(prompt) ? "" : fields[0] + ": " + prompt.Trim();
        var values = new string?[fields.Length];
        for (int i = 0; i < matches.Count; ++i)
        {
            var match = matches[i];
            int end = i + 1 == matches.Count ? prompt.Length : matches[i + 1].Index;
            int index = Array.IndexOf(fields, match.Groups[1].Value);
            values[index] ??= prompt[(match.Index + match.Length)..end].Trim();
        }
        return string.Join("\n\n", fields.Select((key, index) =>
            string.IsNullOrEmpty(values[index]) ? null : key + ": " + values[index]).OfType<string>());
    }

    internal Tensor[] Read(ActivationStream input, int done)
    {
        int length = Maximum + (done == Layers ? 0 : MaxPrefix);
        var limit = ActivationLimit.Floats(3, length, Fields(done));
        var state = done == Layers ? input.ReadBounded(limit, limit) :
            input.ReadBounded(limit, limit, ActivationLimit.Integers());
        Validate(state, done);
        return state;
    }

    private long Fields(int done) => (long)config.HiddenSize * (done == Layers ? Captures : 1 + done / Stride);

    internal void Validate(Tensor[] state, int done)
    {
        if (Layers < Captures || Layers % Captures != 0 || done < 0 || done > Layers ||
            state.Length != (done == Layers ? 2 : 3))
            throw new InvalidDataException("Invalid causal prompt stage.");
        int prefix = done == Layers ? 0 : state[2].item<int>();
        if (prefix < 0 || prefix > MaxPrefix || done != Layers && prefix == 0)
            throw new InvalidDataException("Invalid prompt prefix length.");
        for (int i = 0; i < 2; ++i)
            if (state[i].dtype != ScalarType.Float32 || state[i].shape is not [1, var length, var width] ||
                length <= prefix || length > Maximum + prefix || width != Fields(done))
                throw new InvalidDataException("Invalid multi-layer prompt features.");
    }

    internal Tensor[] Encode()
    {
        using var scope = NewDisposeScope();
        using var text = stage.Weights.Component("text_encoder");
        int start = Math.Max(0, stage.Start - 1), end = Math.Min(Layers, stage.End - 1);
        Tensor[] state;
        if (stage.First)
        {
            using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
            using var embedding = text.Section("text_encoder.embed_tokens.");
            int prefix = tokenizer.Ids(Prefix).Length;
            if (prefix is < 1 or > MaxPrefix) throw new InvalidDataException("Unexpected causal template.");
            Tensor Embed(string input)
            {
                var ids = tokenizer.Ids(Prefix + input + Suffix);
                if (ids.Length > Maximum + prefix) ids = ids[..(Maximum + prefix)];
                return embedding.Lookup("embed_tokens", ids).unsqueeze(0);
            }
            string prompt = stage.Parameters.Inputs.ContainsKey("prompt") ? stage.Text("prompt") : "";
            state = [Embed(Format(prompt)), Embed(""), tensor(prefix)];
            Validate(state, 0);
        }
        else
        {
            using var input = new ActivationStream(stage, false);
            state = Read(input, start);
            input.ExpectEnd();
        }

        int crop = state[2].item<int>();
        var tower = new CausalTextTower(stage, config, text);
        for (int i = 0; i < 2 && end > start; ++i)
        {
            using var branch = NewDisposeScope();
            using var input = state[i];
            int previous = checked(start / Stride * config.HiddenSize);
            var saved = new List<Tensor>(Captures + 1);
            if (previous != 0) saved.Add(input.narrow(2, 0, previous));
            var final = tower.Run(input.narrow(2, previous, config.HiddenSize), Layers, (depth, hidden) =>
            {
                if (depth % Stride == 0 && depth != Layers)
                    saved.Add(hidden.unsqueeze(0));
            });
            if (end == Layers) final = text.Normalize(final, "norm", true, config.RmsNormEps);
            saved.Add(final.unsqueeze(0));
            var result = cat([.. saved], 2);
            if (end == Layers) result = result.narrow(1, crop, result.size(1) - crop).contiguous();
            state[i] = result.MoveToOuterDisposeScope();
        }
        if (end == Layers) state = state[..2];
        Validate(state, end);
        foreach (var value in state) value.MoveToOuterDisposeScope();
        return state;
    }
}

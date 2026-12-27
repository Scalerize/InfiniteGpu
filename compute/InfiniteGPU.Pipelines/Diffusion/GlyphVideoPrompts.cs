using System.Text;
using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class GlyphVideoPrompts(StageContext stage, CausalPromptSettings config, T5Configuration secondary) : IDualStreamPrompts
{
    // The spaces in the published conversation template are tokenized. Cropping
    // is performed on hidden states, after causal attention over the prefix.
    private const string Template =
        "<|im_start|>system\nYou are a helpful assistant. Describe the video by detailing the following aspects: " +
        "        1. The main content and theme of the video. " +
        "        2. The color, shape, size, texture, quantity, text, and spatial relationships of the objects. " +
        "        3. Actions, events, behaviors temporal relationships, physical movement changes of the objects. " +
        "        4. background environment, light, style and atmosphere. " +
        "        5. camera angles, movements, and transitions used in the video.<|im_end|>\n<|im_start|>user\n";
    private const string End = "<|im_end|>\n<|im_start|>assistant\n";
    private const int Prefix = DualStreamVideo.GlyphPrefix;
    private const int Glyphs = DualStreamVideo.GlyphLength;
    private int Maximum => Math.Min(stage.Limits.DiffusionTextLength, DualStreamVideo.GlyphPrompt);
    public int Layers => config.NumHiddenLayers - DualStreamVideo.SkipLayers;

    public Tensor[] Read(ActivationStream input, bool complete)
    {
        var text = ActivationLimit.Floats(3, Maximum + (complete ? 0 : Prefix), config.HiddenSize);
        var glyph = ActivationLimit.Floats(3, Glyphs, secondary.Width);
        var state = input.ReadBounded(text, glyph, text, glyph);
        Validate(state, complete);
        return state;
    }

    public void Validate(Tensor[] state, bool complete)
    {
        int prefix = complete ? 0 : Prefix;
        if (state.Length != 4) throw new InvalidDataException("Expected two pairs of text activations.");
        for (int i = 0; i < state.Length; i += 2)
        {
            if (state[i].dtype != ScalarType.Float32 || state[i + 1].dtype != ScalarType.Float32 ||
                state[i].shape is not [1, var length, var width] || length <= prefix ||
                length > Maximum + prefix || width != config.HiddenSize ||
                state[i + 1].shape is not [1, >= 1 and <= Glyphs, var bytes] || bytes != secondary.Width)
                throw new InvalidDataException("Unexpected causal or glyph input shape.");
        }
    }

    public Tensor[] Encode()
    {
        using var scope = NewDisposeScope();
        using var text = stage.Weights.Component("text_encoder");
        Tensor[] state;
        if (stage.First)
        {
            using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
            using var embedding = text.Section("text_encoder.embed_tokens.");
            using var bytes = stage.Weights.Component("text_encoder_2");
            var tower = new T5Transformer(stage with { Weights = bytes }, secondary);
            var vocabulary = new ByteTokenizer(stage.Model, secondary.VocabSize);
            state = new Tensor[4];
            for (int i = 0; i < 4; i += 2)
            {
                string key = i == 0 ? "prompt" : "negative_prompt";
                string prompt = stage.Parameters.Inputs.ContainsKey(key) ? stage.Text(key) : "";
                var ids = Conversation(tokenizer, prompt, Maximum);
                state[i] = embedding.Lookup("embed_tokens", ids).unsqueeze(0);
                var characters = Characters(prompt, vocabulary);
                // The one-row sentinel represents an entirely masked branch. An
                // actual quoted string always includes a label and an EOS.
                state[i + 1] = characters.Length == 0 ? zeros(1, 1, secondary.Width)
                    : tower.Encode(tower.Embed(characters), new(0, secondary.NumLayers), normalize: true);
            }
            Validate(state, complete: false);
        }
        else
        {
            using var input = new ActivationStream(stage, false);
            state = Read(input, complete: false);
            input.ExpectEnd();
        }

        var encoder = new CausalTextTower(stage, config, text);
        for (int i = 0; i < 4; i += 2)
        {
            var hidden = encoder.Run(state[i], Layers);
            if (stage.End > Layers) hidden = hidden.narrow(0, Prefix, hidden.size(0) - Prefix);
            state[i] = hidden.unsqueeze(0).MoveToOuterDisposeScope();
            state[i + 1].MoveToOuterDisposeScope();
        }
        return state;
    }

    internal static long[] Conversation(CheckpointTokenizer tokenizer, string prompt, int maximum)
    {
        if (maximum < 1 || maximum > DualStreamVideo.GlyphPrompt)
            throw new ArgumentOutOfRangeException(nameof(maximum));
        var ids = tokenizer.Ids(Template + (prompt.Length == 0 ? " " : prompt) + End);
        return ids.Length > Prefix + maximum ? ids[..(Prefix + maximum)] : ids;
    }

    [GeneratedRegex("\"(.*?)\"|“(.*?)”", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Quotes();

    internal static long[] Characters(string prompt, ByteTokenizer vocabulary)
    {
        var text = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Quotes().Matches(prompt))
        {
            string item = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (seen.Add(item)) text.Append("Text \"").Append(item).Append("\". ");
            if (text.Length >= Glyphs * ByteTokenizer.MaximumToken) break;
        }
        return text.Length == 0 ? [] : vocabulary.Encode(text.ToString(), Glyphs);
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Verified towers from a single checkpoint. Each request selects one input and output path.</summary>
public sealed record HybridModel(HybridTextGeometry Text, string Prefix, int? Bos, int? Eos, int? ImageToken,
    int? VideoToken, int? AudioToken, int? SpeechStart, HybridGeometry? Audio, HybridVisionGeometry? Vision,
    HybridCodeGeometry? Codes, HybridCodecGeometry? Codec, int MelFilters, int AudioChannels)
{
    public FoldedPatches? Folded { get; init; }
    public int SampleRate { get; init; } = 16000;
    public int Hop { get; init; } = 160;
    public int Fourier { get; init; } = 400;
    public int Stride { get; init; } = 8;

    public HybridModel WithProcessor(JsonElement source, bool standalone = false)
    {
        var model = standalone ? this : this with
        {
            Vision = Vision?.WithProcessor(source), Folded = Folded?.WithProcessor(source)
        };
        if (Audio == null) return model;
        var filter = HybridAudioFilter.Read(source, standalone);
        if (filter.FeatureSize != MelFilters) throw new InvalidDataException(TensorProgram.Incomplete);
        return model with
        {
            SampleRate = filter.SamplingRate, Hop = filter.HopLength,
            Stride = filter.EncoderStride, Fourier = filter.Fourier
        };
    }

    public const string Implementation = "hybrid_multimodal";
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal static HybridModel Read(JsonElement config) => config.GetProperty("hybrid").Deserialize<HybridModel>(Options)
        ?? throw new InvalidDataException(TensorProgram.Missing);

    internal string[] Tasks()
    {
        var tasks = new List<string> { "text-generation" };
        if ((Vision != null || Folded != null) && ImageToken != null) tasks.Add("image-text-to-text");
        if (Vision != null && VideoToken != null) tasks.Add("video-text-to-text");
        if (Audio != null && AudioToken != null)
        {
            tasks.Add("automatic-speech-recognition");
            tasks.Add("audio-text-to-text");
        }
        if (Codes != null && Codec != null && SpeechStart != null) tasks.Add("text-to-audio");
        return tasks.ToArray();
    }

    public HybridPipeline ForTask(string task, int maxNewTokens)
    {
        if (!Tasks().Contains(task)) throw new NotSupportedException(TensorProgram.WrongTask);
        return new(this, task, maxNewTokens != 1 || task == "text-to-audio");
    }
}

/// <summary>Only a multi-token loop needs recurrent access to its text weights on a one-way media chain.
/// Pure text uses the distributed decoder protocol, which retains its per-worker caches across calls.</summary>
public sealed partial record HybridPipeline(HybridModel Model, string Task, bool Feedback)
{
    public bool Visual => Task is "image-text-to-text" or "video-text-to-text";
    public bool Video => Task == "video-text-to-text";
    public bool Listening => Task is "automatic-speech-recognition" or "audio-text-to-text";
    public bool Speaking => Task == "text-to-audio";
    public bool ParallelMedia => Feedback && (Video || Visual && Model.Folded?.Sampling.MaxTiles > 1);
    public int Bridge => Visual ? Model.Folded?.Blocks ?? Model.Vision!.Blocks : Listening ? Model.Audio!.Layers + 2 : 0;
    public int Projection => Feedback ? Bridge : checked(Bridge + Model.Text.Geometry.Layers + 1);
    public int Blocks => checked(Projection + 1 + (Speaking ? Model.Codec!.Blocks : 0));
    public int MediaToken => Visual ? (Video ? Model.VideoToken : Model.ImageToken)!.Value :
        Listening ? Model.AudioToken!.Value : -1;
    public bool Tokenizer(LayerRange layers) => layers.Start <= Projection && layers.End > Projection ||
        layers.Start <= Bridge && layers.End > Bridge;

    internal PipelineNetwork Network()
    {
        var text = Model.Text.Geometry;
        return new(PipelineFamily.Hybrid, Math.Max(0, Blocks - 2), text.Width, text.Expansion, text.Heads, text.Positions)
            { Hybrid = this, TiedStart = Bridge };
    }

    internal int BlockOf(string name)
    {
        var text = Model.Text;
        if (name == text.Tokens || name.StartsWith(text.Tokens + "_", StringComparison.Ordinal) ||
            name == text.Prefix + "embed_tokens.input_scale" ||
            text.Packing != null && name.StartsWith(text.Prefix + "embed_tokens.", StringComparison.Ordinal))
            return !Feedback && text.Tied ? PipelineNetwork.BothEnds : Bridge;
        if (name == text.Head || name.StartsWith(text.Head + "_", StringComparison.Ordinal) ||
            name == text.Prefix + "embedding_norm.weight" || name == text.Head[..^7] + ".input_scale" ||
            text.Packing != null && name.StartsWith(text.Head[..^6], StringComparison.Ordinal)) return Projection;
        if (Layer(name, text.Prefix + "layers.", text.Geometry.Layers) is int index)
            return Feedback ? Bridge : Bridge + 1 + index;
        string prefix = Model.Prefix;
        if (Speaking)
        {
            if (name == prefix + "codebook_embedding.weight" ||
                name.StartsWith(prefix + "depth_decoder.", StringComparison.Ordinal)) return Bridge;
            int local = Model.Codec!.BlockOf(name);
            if (local >= 0) return Projection + 1 + local;
        }
        if (Visual) return Model.Folded?.BlockOf(name) ?? Model.Vision!.BlockOf(name, prefix);
        if (Listening)
        {
            string tower = prefix + "audio_encoder.";
            if (name.StartsWith(tower + "downsample.", StringComparison.Ordinal)) return 0;
            if (name.StartsWith(prefix + "audio_projector.", StringComparison.Ordinal) ||
                name == tower + "lfm.embedding_norm.weight") return Bridge - 1;
            if (Layer(name, tower + "lfm.layers.", Model.Audio!.Layers) is int layer) return layer + 1;
        }
        return PipelineNetwork.Unused;
    }

    private static int? Layer(string name, string prefix, int count)
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return null;
        ReadOnlySpan<char> rest = name.AsSpan(prefix.Length);
        int dot = rest.IndexOf('.');
        if (dot <= 0 || !int.TryParse(rest[..dot], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int index) || (uint)index >= count)
            throw new InvalidDataException(TensorProgram.Incomplete);
        return index;
    }
}

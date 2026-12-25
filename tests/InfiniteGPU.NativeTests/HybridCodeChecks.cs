using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

/// <summary>Algebraic checks only. The fixture has neither a trained model nor a waveform output head.</summary>
internal static class HybridCodeChecks
{
    internal static void Run()
    {
        set_num_threads(1);
        using var inference = inference_mode();
        long baseline = Tensor.TotalCount;
        var path = Directory.CreateTempSubdirectory("InfiniteGPU-Codebooks-");
        try
        {
            using var scope = NewDisposeScope();
            Quantization();
            Reductions();
            DepthAndLayers(path.FullName);
        }
        finally { path.Delete(true); }
        Require(Tensor.TotalCount == baseline, "Leaked codebook tensors.");
        Console.WriteLine("PASS scalar quantization, overlap, masked depth heads, sampling, embedding and codec layer cuts.");
    }

    private static void Quantization()
    {
        int[] levels = [8, 7, 6, 6];
        int size = levels.Aggregate(1, (a, b) => a * b);
        long[] codes = Enumerable.Range(0, size).Select(i => (long)i).ToArray();
        var values = new float[size * levels.Length];
        HybridAudioCodec.Unpack(codes, values, levels, size);
        for (int i = 0; i < size; ++i)
        {
            int symbol = 0;
            for (int j = levels.Length - 1; j >= 0; --j)
            {
                int half = levels[j] / 2;
                float component = values[i * levels.Length + j];
                Require(component is >= -1 and <= 1, "Invalid scalar level.");
                symbol = symbol * levels[j] + (int)Math.Round(component * half) + half;
            }
            Require(symbol == i, "Wrong scalar quantizer basis.");
        }
        Reject(() => HybridAudioCodec.Unpack([size], new float[levels.Length], levels, size));
        Reject(() => HybridAudioCodec.Unpack([-1], new float[levels.Length], levels, size));
    }

    private static void Reductions()
    {
        var matrix = arange(1, 13, dtype: ScalarType.Float32).view(3, 4);
        var result = HybridAudioCodec.Overlap(matrix, 2);
        Require(Neural.Floats(result).AsSpan().SequenceEqual([1, 2, 8, 10, 16, 18, 11, 12]), "Wrong overlap sum.");
        var squares = tensor(new float[] { 1, 4, 9, 16 });
        result = HybridAudioCodec.Overlap(squares.expand(3, -1), 2);
        Require(Neural.Floats(result).AsSpan().SequenceEqual([1, 4, 10, 20, 10, 20, 9, 16]), "Wrong overlap scale.");
        float[] logits = [2, -2, 4, 3];
        HybridCodeGenerator.Penalize(logits, [[0], [1], [1], [2]], 0, 2, 3);
        Require(logits.AsSpan().SequenceEqual([2, -4, 2, 3]), "Penalty or history window is invalid.");
        var random = new Random(114);
        Require(HybridCodeGenerator.Select(logits, random, 0, 0) == 3, "Wrong greedy selection.");
        for (int i = 0; i < 50; ++i)
            Require(HybridCodeGenerator.Select([1, -2, 4, 3], random, 1, 2) is 2 or 3, "Top-k did not mask the tail.");
    }

    private static void DepthAndLayers(string path)
    {
        using var config = JsonDocument.Parse("""
            {
              "num_codebooks": 3, "codebook_size": 7, "audio_eos_code": 6, "maskgit_schedule": [1,2],
              "text_config": {"hidden_size": 4},
              "depth_config": {
                "num_hidden_layers": 1, "hidden_size": 4, "intermediate_size": 4, "num_attention_heads": 1,
                "layer_types": ["full_attention"], "max_position_embeddings": 16
              },
              "encoder_dim": 4, "n_q": 3, "fsq_levels": [3,2], "quantizer_dim": 4, "sampling_rate": 24000,
              "stft_n_fft": 8, "stft_win_length": 8, "stft_hop_length": 2, "stft_frame_stack": 2, "decoder_window": 3
            }
            """);
        var codes = HybridCodeGeometry.Read(config.RootElement);
        var decoder = codes.Depth with { Operators = "ss", Window = 3 };
        var shape = HybridCodecGeometry.Read(config.RootElement, decoder);
        shape.Validate(codes);
        Reject(() => shape.Validate(codes with { Eos = 0 }));
        Require(codes == JsonSerializer.Deserialize<HybridCodeGeometry>(JsonSerializer.Serialize(codes)) &&
            shape == JsonSerializer.Deserialize<HybridCodecGeometry>(JsonSerializer.Serialize(shape)), "Unstable lease geometry.");
        Require(shape.BlockOf("codec.from_quantizer.weight", "codec.") == 0 &&
            shape.BlockOf("codec.decoder.lfm.layers.1.ffn_norm.weight", "codec.") == 2 &&
            shape.BlockOf("codec.decoder.istft.window", "codec.") == shape.Blocks - 1 &&
            shape.BlockOf("codec.encoder.lfm.layers.0.ffn_norm.weight", "codec.") == PipelineNetwork.Unused,
            "Incorrect tensor assignment.");
        int[] wanted = [1, 3, 4];
        Materialize(path, wanted);
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = 1 };
        var job = new PipelineJob("test/codebooks", "", "feature-extraction", 0, [], [], 4, PipelineBundle.Runtime, limits);
        using var weights = new ModelWeights(new SafeTensorArchive(path), CancellationToken.None);
        var stage = new StageContext(path, path, weights, new(job, []), limits, CancellationToken.None);
        var depth = new HybridCodeGenerator(stage, codes, new Random(102), "head.");
        Require(depth.Predict(zeros(1, 4), []).AsSpan().SequenceEqual(wanted), "Incorrect masked head selection.");
        Require(depth.Predict(ones(4), []).AsSpan().SequenceEqual([6, 6, 6]), "Incomplete EOS propagation.");
        Require(Neural.Floats(depth.Embed(wanted)).AsSpan().SequenceEqual([116, 119, 122, 125]), "Cross-book index.");
        Reject(() => depth.Embed([0, 7, 0]));
        var codec = new HybridAudioCodec(stage, shape, "codec.");
        var input = arange(6, dtype: ScalarType.Int32).view(2, 3);
        var hidden = codec.Embed(input);
        Require(Neural.Floats(hidden).AsSpan().SequenceEqual(
            [-1, -1, 0, -1, -1, -1, 0, -1, -1, 0, 0, 0, -1, 0, 0, 0]), "Incorrect frame expansion.");
        var full = codec.Transform(hidden, new(0, 2));
        var split = codec.Transform(codec.Transform(hidden, new(0, 1)), new(1, 1));
        Require(full.eq(hidden).all().item<bool>() && full.eq(split).all().item<bool>(), "Codec layer split altered an identity block.");
        Reject(() => codec.Embed(tensor(new long[] { 0, 6, 0 }).view(1, 3)));
    }

    private static void Materialize(string path, int[] wanted)
    {
        var entries = TestWeights(wanted);
        using var file = File.Create(Path.Combine(path, "model.safetensors"));
        file.Write(HubClient.CompactHeader(entries.Select(pair =>
            new WeightSlice(pair.Key, "", 0, pair.Value.numel() * sizeof(float), "F32", pair.Value.shape)).ToArray()));
        foreach (var t in entries.Values) file.Write(t.bytes);
    }

    internal static Dictionary<string, Tensor> TestWeights(int[] wanted)
    {
        var entries = new Dictionary<string, Tensor>();
        void Layer(string p)
        {
            foreach (string name in new[] { "operator_norm", "ffn_norm", "self_attn.q_layernorm", "self_attn.k_layernorm" })
                entries[p + name + ".weight"] = ones(4);
            foreach (string name in new[] { "q_proj", "k_proj", "v_proj", "out_proj" })
                entries[p + $"self_attn.{name}.weight"] = zeros(4, 4);
            for (int i = 1; i <= 3; ++i) entries[p + $"feed_forward.w{i}.weight"] = zeros(4, 4);
        }
        const string prefix = "head.depth_decoder.";
        entries["head.codebook_embedding.weight"] = arange(84, dtype: ScalarType.Float32).view(21, 4);
        var linear = entries[prefix + "depth_linear.weight"] = zeros(12, 4);
        linear[3, 0] = 4;
        var bias = entries[prefix + "depth_linear.bias"] = zeros(12);
        entries[prefix + "mask_embedding"] = zeros(4);
        entries[prefix + "model.embedding_norm.weight"] = ones(4);
        Layer(prefix + "model.layers.0.");
        for (int i = 0; i < wanted.Length; ++i)
        {
            bias[i * 4 + i] = 1;
            var book = prefix + $"depth_embeddings.{i}.";
            var values = entries[book + "embedding.weight"] = zeros(7, 4);
            values[wanted[i], i] = 1;
            values[6, 3] = 1;
            entries[book + "embedding_norm.weight"] = ones(4);
        }
        entries["codec.quantizer.project_out.weight"] = eye(4, 6);
        entries["codec.quantizer.project_out.bias"] = zeros(4);
        entries["codec.from_quantizer.weight"] = eye(4);
        entries["codec.from_quantizer.bias"] = zeros(4);
        Layer("codec.decoder.lfm.layers.0.");
        Layer("codec.decoder.lfm.layers.1.");
        return entries;
    }

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidDataException(error);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Malformed codebook values were accepted.");
    }
}

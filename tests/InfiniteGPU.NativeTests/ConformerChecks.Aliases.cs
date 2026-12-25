using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

internal static partial class ConformerChecks
{
    private static void VerifyConvolutional(string directory, CancellationToken ct)
    {
        using var mode = inference_mode();
        using var scope = NewDisposeScope();
        var source = new SafeTensorArchive(directory);
        var config = JsonNode.Parse(File.ReadAllBytes(Path.Combine(directory, "config.json")))!.AsObject();
        var network = TensorSchema.Bind(JsonSerializer.SerializeToElement(config), source.Tensors).Network;
        if (network.Waveform is not { Conformer: { Channels: 0, Position: "relative" } profile } wave)
            throw new ArgumentException("Expected a raw convolutional Conformer.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-AcousticAliases-");
        try
        {
            var layers = source.Tensors.Where(t => t.Name.StartsWith(wave.Prefix + "encoder.layers.", StringComparison.Ordinal))
                .Select(t => t with { Name = Alternate(t.Name[wave.Prefix.Length..]) }).ToArray();
            LocalCheckpoint.Write(temp.FullName, layers);
            var limits = new PipelineRuntimeLimits();
            var job = new PipelineJob("test/checkpoint", "", "audio-feature-extraction", 0, [], [], 32, PipelineBundle.Runtime, limits);
            using var original = new ModelWeights(source, ct);
            using var translated = new ModelWeights(new SafeTensorArchive(temp.FullName), ct, streamFromBytes: 1);
            var stage = new StageContext(directory, directory, original, new(job, []), limits, ct);
            string activation = config["hidden_act"]!.GetValue<string>();
            var random = new Random(559);
            var data = Enumerable.Range(0, network.Width * 39).Select(_ => random.NextSingle() - .5f).ToArray();
            var x = tensor(data).view(1, -1, network.Width);
            var stack = new ConformerLayer(stage, x, network.Width, network.Heads, activation, wave.Prefix, profile);
            var expected = x;
            for (int i = 0; i < network.Layers; i++) expected = stack.Transform(expected, i);
            var alternate = new ConformerEncoder(stage with { Weights = translated },
                new(network.Width, network.Layers, network.Heads, 0, 0, HiddenAct: activation));
            var output = alternate.Transform(x.clone());
            float error = (output - expected).abs().max().item<float>();
            if (!(error <= 1e-5f)) throw new InvalidDataException("Mismatch between Conformer tensor layouts.");
            Console.WriteLine($"PASS {network.Layers} Conformer layers vs streamed alternative names, max error={error:E2}");

            config["position_embeddings_type"] = "rotary";
            var rotary = JsonSerializer.SerializeToElement(config);
            SpeechEncoderChecks.Reject(() => TensorSchema.Bind(rotary, source.Tensors));
            var reduced = source.Tensors.Where(t => !t.Name.EndsWith("linear_pos.weight") &&
                !t.Name.EndsWith("pos_bias_u") && !t.Name.EndsWith("pos_bias_v")).ToArray();
            var variant = TensorSchema.Bind(rotary, reduced).Network;
            VerifyRotation(stage, x, data, variant);
        }
        finally { temp.Delete(true); }
    }

    private static string Alternate(string key) => key
        .Replace("conv_module.layer_norm.", "norm_conv.")
        .Replace("conv_module.batch_norm.", "conv.norm.")
        .Replace("conv_module.", "conv.")
        .Replace("ffn1_layer_norm.", "norm_feed_forward1.")
        .Replace("ffn2_layer_norm.", "norm_feed_forward2.")
        .Replace("ffn", "feed_forward")
        .Replace(".intermediate_dense.", ".linear1.")
        .Replace(".output_dense.", ".linear2.")
        .Replace("self_attn_layer_norm.", "norm_self_att.")
        .Replace("final_layer_norm.", "norm_out.")
        .Replace(".linear_q.", ".q_proj.")
        .Replace(".linear_k.", ".k_proj.")
        .Replace(".linear_v.", ".v_proj.")
        .Replace(".linear_out.", ".o_proj.")
        .Replace(".linear_pos.", ".relative_k_proj.")
        .Replace(".pos_bias_", ".bias_");

    private static void VerifyRotation(StageContext stage, Tensor x, float[] samples, PipelineNetwork model)
    {
        WaveformGeometry wave = model.Waveform!;
        var profile = wave.Conformer!;
        string path = wave.Prefix + "encoder.layers.0.self_attn.";
        int width = model.Width / model.Heads, half = width / 2;
        var rotated = new float[samples.Length];
        for (int offset = 0; offset < samples.Length; offset += width)
        for (int i = 0; i < half; i++)
        {
            double angle = (offset / model.Width) * Math.Pow(profile.RotaryBase, -(double)i / half);
            var (sin, cos) = Math.SinCos(angle);
            float a = samples[offset + i], b = samples[offset + i + half];
            rotated[offset + i] = (float)(a * cos - b * sin);
            rotated[offset + i + half] = (float)(a * sin + b * cos);
        }
        var input = tensor(rotated).view(x.shape);
        var q = stage.Weights.Linear(input, path + "linear_q");
        var k = stage.Weights.Linear(input, path + "linear_k");
        var v = stage.Weights.Linear(x, path + "linear_v");
        var expected = stage.Weights.Linear(Neural.Attention(q, k, v, model.Heads), path + "linear_out");
        var actual = new ConformerAttention(stage, x, model.Width, model.Heads, profile).Transform(x, path);
        float error = (actual - expected).abs().max().item<float>();
        if (!(error <= 1e-5f)) throw new InvalidDataException("Incorrect rotary attention.");
        Console.WriteLine($"PASS rotation before query/key projections vs scalar, max error={error:E2}");
    }
}

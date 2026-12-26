using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

/// <summary>A text tower, a discrete depth head and a separate scalar codec with a silent spectral endpoint.</summary>
internal static class HybridSpeechFixture
{
    internal const int Rate = 24000;
    internal static readonly int[] Preferred = [1, 3, 4];

    internal static void Write(string directory, bool sampled, bool singleLayer = false)
    {
        using var scope = NewDisposeScope();
        const string prefix = "renamed.";
        HybridTextChecks.WriteFixture(directory, true, sampled, prefix + "language_model.", singleLayer: singleLayer);
        string config = Path.Combine(directory, "config.json");
        var root = JsonNode.Parse(File.ReadAllBytes(config))!.AsObject();
        root["text_config"]!["bos_token_id"] = 1;
        root["text_config"]!["eos_token_id"] = 2;
        root["audio_start_token_id"] = 31;
        root["num_codebooks"] = 3;
        root["codebook_size"] = 7;
        root["audio_eos_code"] = 6;
        root["maskgit_schedule"] = new JsonArray(1, 2);
        root["depth_config"] = JsonSerializer.SerializeToNode(new
        {
            num_hidden_layers = 1, hidden_size = 4, intermediate_size = 4, num_attention_heads = 1,
            layer_types = new[] { "full_attention" }, max_position_embeddings = 16
        });
        File.WriteAllText(config, root.ToJsonString());
        File.WriteAllText(Path.Combine(directory, "tokenizer_config.json"), """{"audio_start_token":"v31"}""");
        if (sampled) File.WriteAllText(Path.Combine(directory, "generation_config.json"), """
            {"audio_temperature":0.8,"audio_top_k":2,"audio_repetition_penalty":1.3,"audio_repetition_window":2}
            """);
        string codec = Directory.CreateDirectory(Path.Combine(directory, "audio_tokenizer")).FullName;
        File.WriteAllText(Path.Combine(codec, "config.json"), """
            {"encoder_dim":4,"n_q":3,"fsq_levels":[3,2],"quantizer_dim":4,"sampling_rate":24000,
             "stft_n_fft":8,"stft_win_length":8,"stft_hop_length":2,"stft_frame_stack":2,
             "decoder_window":3,"max_position_embeddings":32}
            """);
        var weights = HybridCodeChecks.TestWeights(Preferred);
        weights["head.codebook_embedding.weight"] = arange(336, dtype: ScalarType.Float32).view(21, 16).div_(256);
        var linear = weights["head.depth_decoder.depth_linear.weight"] = zeros(12, 16);
        linear[3, 0] = .001f;
        for (int i = 0; i < Preferred.Length; i++)
            weights[$"head.depth_decoder.depth_embeddings.{i}.embedding.weight"][Preferred[i] + 1, i] = .9f;
        for (int layer = 0; layer < 2; layer++)
        for (int matrix = 1; matrix <= 3; matrix++)
            weights[$"codec.decoder.lfm.layers.{layer}.feed_forward.w{matrix}.weight"] = eye(4).mul_(.25f);

        // A log magnitude of -1000 underflows to exactly zero in FP32, irrespective of the incoming activations.
        weights["codec.decoder.lfm.embedding_norm.weight"] = ones(4);
        weights["codec.decoder.lin.weight"] = zeros(10, 4);
        weights["codec.decoder.lin.bias"] = cat([ones(5).mul_(-1000), zeros(5)], 0);
        weights["codec.decoder.istft.window"] = ones(8);
        weights["codec.encoder.unused.weight"] = ones(4, 4);
        WriteShard(directory, "head.", prefix);
        WriteShard(codec, "codec.", "");

        void WriteShard(string path, string source, string destination)
        {
            string target = Path.Combine(path, "model.safetensors");
            var entries = new List<WeightSlice>();
            var data = new List<byte[]>();
            if (File.Exists(target))
            {
                var bytes = File.ReadAllBytes(target);
                foreach (var t in new SafeTensorArchive(path).Tensors)
                {
                    entries.Add(t);
                    data.Add(bytes.AsSpan(checked((int)t.Offset), checked((int)t.Length)).ToArray());
                }
            }
            foreach (var (key, tensor) in weights)
            {
                if (!key.StartsWith(source, StringComparison.Ordinal)) continue;
                string name = destination + key[source.Length..];
                data.Add(tensor.bytes.ToArray());
                entries.Add(new(name, "", 0, data[^1].Length, "F32", tensor.shape));
            }
            using var stream = File.Create(target);
            stream.Write(HubClient.CompactHeader(entries));
            foreach (var item in data) stream.Write(item);
        }
    }
}

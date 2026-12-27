using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

internal static partial class EncoderOperationChecks
{
    private static async Task SpeechWithoutVocabularyAsync(string root, CancellationToken ct)
    {
        const string classify = "audio-classification", features = "audio-feature-extraction";
        const string transcript = "automatic-speech-recognition";
        string model = Path.Combine(root, "checkpoint");
        new SpeechFixture().Write(model);
        using var hub = new HubClient(new RepositoryFixture(new RepositoryFixture.Snapshot(
            RepositoryFixture.Repository, RepositoryFixture.Revision, model) { Tag = transcript }));
        var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
        if (bundle.Supports(transcript) || !bundle.Supports(features) || !bundle.Supports(classify) ||
            !bundle.Supports(bundle.Tag) || bundle.Decoder != null ||
            bundle.ForOperation(features).RequiredRuntime != PipelineBundle.ComponentRuntime ||
            bundle.ForOperation(classify).RequiredRuntime != PipelineBundle.Runtime ||
            bundle.ForAssignment(features, 1, null, PipelineBundle.Runtime).RequiredRuntime != PipelineBundle.Runtime)
            throw new InvalidDataException("A missing vocabulary changed an independent audio capability.");
        string wave = Path.Combine(root, "tone.wav");
        await File.WriteAllBytesAsync(wave, AudioChecks.Wave(1, 16, 16000, 1, [0, 1], 640), ct);
        foreach (string task in new[] { classify, features })
            await AcousticChecks.RunAsync([model, wave, "-", "3", "1", "1", "1", task], ct);
        string file = Path.Combine(model, "config.json");
        var config = JsonNode.Parse(await File.ReadAllBytesAsync(file, ct))!.AsObject();
        config["activation_function"] = "external_python";
        await File.WriteAllTextAsync(file, config.ToJsonString(), ct);
        using var incomplete = new HubClient(new RepositoryFixture(model));
        try
        {
            await incomplete.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
            throw new InvalidDataException("A spectrogram encoder advertised an unknown projection.");
        }
        catch (NotSupportedException error) when (error.Message == TensorProgram.UnsupportedActivation) { }
        Console.WriteLine("PASS speech without a vocabulary keeps both executable encoder tasks and omits the decoder.");
    }

    private sealed class SpeechFixture : SyntheticCheckpoint
    {
        public void Write(string directory)
        {
            Add("model.encoder.conv1.weight", 8, 80, 3);
            Add("model.encoder.conv1.bias", 8);
            Add("model.encoder.conv2.weight", 8, 8, 3);
            Add("model.encoder.conv2.bias", 8);
            Add("model.decoder.embed_tokens.weight", 16, 8);
            foreach (string stem in new[] { "model.encoder.", "model.decoder." })
            {
                Add(stem + "embed_positions.weight", 16, 8);
                Norm(stem + "layer_norm", 8);
                string block = stem + "layers.0.";
                Attention(block + "self_attn");
                if (stem == "model.decoder.") Attention(block + "encoder_attn");
                Norm(block + "final_layer_norm", 8);
                Linear(block + "fc1", 16, 8);
                Linear(block + "fc2", 8, 16);
            }
            Linear("projector", 8, 8);
            Linear("classifier", 3, 8);
            Save(directory, JsonSerializer.Serialize(new
            {
                model_type = "unseen", encoder_attention_heads = 2, decoder_attention_heads = 2, vocab_size = 16
            }));

            void Attention(string path)
            {
                Norm(path + "_layer_norm", 8);
                foreach (string part in new[] { "q_proj", "k_proj", "v_proj", "out_proj" })
                    Linear(path + "." + part, 8, 8);
            }
        }
    }
}

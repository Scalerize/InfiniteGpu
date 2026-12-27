using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram SpeechEncoder(string prefix)
    {
        string encoder = prefix + "encoder.";
        var input = Shape(encoder + "conv1.weight", 3);
        int width = (int)input[0], bands = (int)input[1];
        if (input[2] != 3 || !Shape(encoder + "conv2.weight", 3).AsSpan().SequenceEqual([width, width, 3L]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        Vector(encoder + "conv1.bias", width);
        Vector(encoder + "conv2.bias", width);
        var positions = Shape(encoder + "embed_positions.weight", 2);
        if (positions[1] != width) throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("d_model", width);
        Dimension("num_mel_bins", bands);
        Dimension("max_source_positions", positions[0]);
        SequenceStack(encoder, "encoder", width, decoder: false);
        SequenceNorm(encoder + "layer_norm", width);

        bool decoder = Has(prefix + "decoder.embed_tokens.weight");
        var head = AudioClassifier(width, Count(encoder + "layers.", ".self_attn.q_proj.weight"));
        long decoding = 0, classification = 0;
        int vocabulary = 0;
        var tasks = new List<string>();
        if (decoder)
        {
            vocabulary = checked((int)Shape(prefix + "decoder.embed_tokens.weight", 2)[0]);
            Matrix(prefix + "decoder.embed_tokens.weight", vocabulary, width);
            SequenceStack(prefix + "decoder.", "decoder", width, decoder: true);
            long capacity = Shape(prefix + "decoder.embed_positions.weight", 2)[0];
            Matrix(prefix + "decoder.embed_positions.weight", capacity, width);
            Dimension("max_target_positions", capacity);
            if (Has("proj_out.weight")) Matrix("proj_out.weight", vocabulary, width);
            // Each decoder layer caches source and target K/V. One active query also needs
            // attention scores, its feed-forward projection and the output vocabulary.
            int layers = Count(prefix + "decoder.layers.", ".self_attn.q_proj.weight");
            long expansion = Shape(prefix + "decoder.layers.0.fc1.weight", 2)[0];
            decoding = checked(2L * (layers + 1L) * width * (positions[0] + capacity) + 2 * expansion + 3L * vocabulary);
            tasks.Add("automatic-speech-recognition");
        }
        if (head.Labels > 0)
        {
            classification = checked((positions[0] + 4) * head.Projection + 8L * head.Labels);
            tasks.Add("audio-classification");
        }

        // Encoder features are useful with or without a text decoder or a supervised output head.
        tasks.Add("audio-feature-extraction");
        var geometry = new SpeechEncoderGeometry(prefix, decoder, head.Labels > 0, head.Weighted, bands, decoding, classification)
            { Vocabulary = vocabulary };
        Resolved[SpeechEncoderGeometry.Property] = geometry.Write();
        return Model("whisper", tasks.ToArray()) with
        {
            ComponentTasks = [new("audio-feature-extraction", CanReplayV1: true)]
        };
    }
}

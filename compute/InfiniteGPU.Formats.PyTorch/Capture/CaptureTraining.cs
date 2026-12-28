using System.Security.Cryptography;

namespace InfiniteGPU.Compute.Operators;

public sealed record TrainingFile(string File, long Bytes, string Sha256)
{
    internal void Verify(ReadOnlySpan<byte> content)
    {
        if (content.IsEmpty || content.Length != Bytes || Convert.ToHexStringLower(SHA256.HashData(content)) != Sha256)
            throw new InvalidDataException("A training file does not match the capture.");
    }
}

public sealed record TrainingParameter(string Name, string Parameter, string Gradient);

/// <summary>Bind the training graph, optimizer and initial state to one verified differentiation.</summary>
public sealed record CaptureTraining(string Kind, TrainingFile Training, TrainingFile Optimizer,
    TrainingFile Checkpoint, string GraphSha256, TrainingParameter[] Parameters, CapturePort[] Inputs, string Loss)
{
    public FrozenTraining? Frozen { get; init; }

    public void Verify(CaptureManifest proof, ReadOnlySpan<byte> training, ReadOnlySpan<byte> optimizer,
        ReadOnlySpan<byte> checkpoint)
    {
        VerifyBindings(proof);
        Training.Verify(training);
        Optimizer.Verify(optimizer);
        Checkpoint.Verify(checkpoint);
    }

    public void VerifyBindings(CaptureManifest proof)
    {
        if (proof.TrainingArtifacts != this || proof.Mode != "gradients" || Kind != "sgd" ||
            !Valid(Training, "training.onnx") || !Valid(Optimizer, "optimizer.onnx") || !Valid(Checkpoint, "initial.ckpt") ||
            string.IsNullOrWhiteSpace(Loss) ||
            Parameters is not { Length: > 0 and <= 4096 } || Inputs is not { Length: > 0 and <= 4096 })
            throw new InvalidDataException("Incomplete training capture.");

        static bool Valid(TrainingFile file, string expected) =>
            file is { Bytes: > 0, Sha256.Length: 64 } && file.File == expected && file.Sha256.All(char.IsAsciiHexDigit);

        Span<byte> pair = stackalloc byte[64];
        Convert.FromHexString(Training.Sha256).CopyTo(pair);
        Convert.FromHexString(Optimizer.Sha256).CopyTo(pair[32..]);
        if (Convert.ToHexStringLower(SHA256.HashData(pair)) != GraphSha256)
            throw new InvalidDataException("This optimizer belongs to a different training graph.");

        var parameters = proof.Inputs.Where(x => x.Role == "parameter").ToDictionary(x => x.Name, StringComparer.Ordinal);
        var gradients = proof.Outputs.Where(x => x.Role == "gradient" && x.Parameter != null)
            .ToDictionary(x => x.Name, StringComparer.Ordinal);
        foreach (var binding in Parameters)
            if (binding?.Name == null || binding.Gradient == null ||
                !parameters.Remove(binding.Name, out var param) || param.Parameter != binding.Parameter ||
                !gradients.Remove(binding.Gradient, out var gradient) || gradient.Parameter != param.Parameter)
                throw new InvalidDataException("Unexpected SGD parameter or gradient.");
        if (parameters.Count != 0 || gradients.Count != 0)
            throw new InvalidDataException("Missing SGD parameter or gradient.");

        var inputs = proof.Inputs.Where(x => x.Role == "input").ToDictionary(x => x.Name, StringComparer.Ordinal);
        foreach (var input in Inputs)
            if (input?.Name == null || input.Role != "input" || input.Shape == null ||
                !inputs.Remove(input.Name, out var port) || input.Dtype != port.Dtype ||
                !input.Shape.AsSpan().SequenceEqual(port.Shape))
                throw new InvalidDataException("Unexpected training input.");
        if (inputs.Count != 0) throw new InvalidDataException("Missing training input.");
        if (Frozen == null && proof.ExternalWeights is { Length: > 0 })
            throw new InvalidDataException("An external derivative needs a frozen weight contract.");
        Frozen?.Validate(proof, this);
    }
}

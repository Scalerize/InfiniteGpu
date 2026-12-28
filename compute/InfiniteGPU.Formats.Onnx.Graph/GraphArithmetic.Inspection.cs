using InfiniteGPU.Contracts.Models;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal static partial class GraphArithmetic
{
    // Previewing a graph cannot require a full copy of the user's weight file.
    // Use the existing compiler index to skip raw data and impose a lower metadata
    // budget here. Dynamic or unrepresentable models are ranked on the worker.
    private const int PreviewHeaderBytes = 8 << 20;
    private const int PreviewNodes = 4096;

    internal static OnnxSignature Inspect(Stream stream, OnnxSignature signature, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (signature.Inputs.Any(p => p.EncodedImage) || signature.KernelProfile?.CpuOnly != true &&
            signature.Inputs.Any(p => p.Shape == null || p.Shape.Any(axis => axis < 0))) return signature;
        try
        {
            stream.Position = 0;
            var index = new OnnxSignatureReader(stream, token).IndexForCompilationAsync(PreviewHeaderBytes)
                .GetAwaiter().GetResult();
            var model = new OnnxEnvelope(true, true, token).Read(index.Metadata);
            var profile = Inspect(model, signature.KernelProfile, token, new OnnxWeights(index.Streams));
            return signature with { KernelProfile = profile };
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return signature;
        }
    }

    internal static KernelProfileDto? Inspect(ModelProto model, KernelProfileDto? profile,
        CancellationToken token, OnnxWeights? weights = null)
    {
        token.ThrowIfCancellationRequested();
        if (profile?.CpuOnly == true)
        {
            var executable = DesktopProgram.Prepare(model, token);
            if (ReferenceEquals(executable, model)) return profile;
            model = executable;
            profile = GraphRequirements.Inspect(model);
        }
        if (profile?.CpuOnly == true || model.Graph is not { Node.Count: > 0 and <= PreviewNodes } body ||
            body.SparseInitializer.Count != 0 || !body.Node.Any(node => Measured(node.OpType)) ||
            body.Node.Any(node => ImageDecoderPlan.Matches(node))) return profile;
        try
        {
            // No feeds are guessed. Resolving an unbound dimension must fail closed.
            var graph = new OnnxGraph(model, new Dictionary<string, TensorLayout>(), weights ?? new OnnxWeights(null),
                token, originalModel: model);
            return KernelProfileDto.WithWork(profile, Describe(graph));
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return profile;
        }
    }

    private static bool Unavailable(Exception error) => error is InvalidDataException or IOException or
        NotSupportedException or ArgumentException or InvalidOperationException or OverflowException or
        KeyNotFoundException;
}

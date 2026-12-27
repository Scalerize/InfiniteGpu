using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Training;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;

namespace InfiniteGPU.TrainingTests;

internal static partial class SgdArtifactTests
{
    private static async Task VerifyRejectionsAsync(SgdFixture data, CancellationToken token)
    {
        const string invalid = "Invalid ONNX training artifact";
        const string unsupported = "The worker does not support";
        var first = data.Inputs.Single();
        var dims = first.AsTensor<float>().Dimensions.ToArray();
        var wrongType = NamedOnnxValue.CreateFromTensor(first.Name, new DenseTensor<long>(dims));
        await Reject(invalid, inputs: [wrongType]);
        await Reject(invalid, targets: []);
        var fixedShape = ModelProto.Parser.ParseFrom(data.Training);
        var input = fixedShape.Graph.Input.Single(x => x.Name == first.Name);
        // The first three examples fit. The fourth must be rejected before the first update.
        input.Type.TensorType.Shape.Dim[0].DimValue = 3;
        await Reject(invalid, graph: fixedShape.ToByteArray(), batch: 3);

        var nonMean = ModelProto.Parser.ParseFrom(data.Training);
        var loss = nonMean.Graph.Node.Single(x => x.Output.FirstOrDefault() == nonMean.Graph.Output[0].Name);
        if (loss.OpType == "SoftmaxCrossEntropyLoss")
            loss.Attribute.Single(a => a.Name == "reduction").S = ByteString.CopyFromUtf8("sum");
        else loss.OpType = "ReduceSum";
        await Reject(unsupported, graph: nonMean.ToByteArray(), synchronous: true);
        var stateful = ModelProto.Parser.ParseFrom(data.Optimizer);
        stateful.Graph.Node[0].OpType = "AdamOptimizer";
        await Reject(unsupported, optimizer: stateful.ToByteArray(), synchronous: true);
        if (stateful.Graph.Node.Count == 2)
        {
            var invalidSqueeze = ModelProto.Parser.ParseFrom(data.Optimizer);
            invalidSqueeze.Graph.Node[1].Input[0] = invalidSqueeze.Graph.Node[0].Input[0];
            await Reject(unsupported, optimizer: invalidSqueeze.ToByteArray(), synchronous: true);
        }
        Console.WriteLine("PASS SGD rejects missing labels, mismatched type, incomplete fixed-size batch, sum loss and stateful synchronous optimizer.");

        async Task Reject(string prefix, byte[]? graph = null, byte[]? optimizer = null,
            NamedOnnxValue[]? inputs = null, NamedOnnxValue[]? targets = null, int batch = 0, bool synchronous = false)
        {
            var round = TrainingShardPlanner.FirstRound(1, 1, synchronous
                ? TrainingShardPlanner.SynchronousSgd : TrainingShardPlanner.LocalSgd, batch);
            try
            {
                await TrainingWorkerClient.TrainAsync(graph ?? data.Training, optimizer ?? data.Optimizer,
                    data.Initial, [], inputs ?? data.Inputs, targets ?? data.Targets,
                    1, batch, 1, 0, 1, .1m, round, null, token);
            }
            catch (InvalidOperationException failure) when (failure.Message.StartsWith(prefix, StringComparison.Ordinal))
            {
                return;
            }
            throw new InvalidDataException("A malformed SGD workload reached a committed update.");
        }
    }
}

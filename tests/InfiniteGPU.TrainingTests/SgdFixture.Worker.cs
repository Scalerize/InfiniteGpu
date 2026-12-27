using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Training;

namespace InfiniteGPU.TrainingTests;

internal sealed partial class SgdFixture
{
    internal async Task RefuseDirectTrainingAsync(CancellationToken token)
    {
        var local = TrainingShardPlanner.FirstRound(1, 1, TrainingShardPlanner.SynchronousSgd, 0);
        try
        {
            await TrainingWorkerClient.TrainAsync(Training, Optimizer, Initial, [],
                Inputs, Targets, 1, 0, 1, 0, 1, .02m, local, null, token);
        }
        catch (InvalidOperationException failure) when (failure.Message.StartsWith("Invalid ONNX training artifact",
            StringComparison.Ordinal)) { return; }
        throw new InvalidDataException("A derivative-only training graph was allowed to perform a TrainStep.");
    }
}

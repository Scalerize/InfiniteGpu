namespace InfiniteGPU.Contracts.Models;

public enum TaskUploadFileType
{
    Model = 0,
    Input = 1,
    Output = 2,
    PlanStage = 3,
    CheckpointShard = 4,
}

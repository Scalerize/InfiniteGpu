namespace InfiniteGPU.Training;

internal sealed class TrainingWorkerOptions
{
    public int IntraOpThreads { get; set; }
    public int MaxTensors { get; set; }
    public int MaxBatchBytes { get; set; }
    public int MaxMessageCharacters { get; set; }
    public int MaxJobMinutes { get; set; }
}

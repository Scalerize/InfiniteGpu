using InfiniteGPU.Desktop.Services.Training;

namespace InfiniteGPU.TrainingTests;

/// <summary>One desktop cache per provider. The first provider also performs the reduction.</summary>
internal sealed class TrainingClients(int workers) : IDisposable
{
    internal Guid TaskId { get; } = Guid.NewGuid();
    private readonly TrainingWorkerPool[] _pools = Enumerable.Range(0, workers)
        .Select(_ => new TrainingWorkerPool(TimeSpan.FromSeconds(45), 96L * 1024 * 1024)).ToArray();
    public TrainingWorkerPool this[int rank] => _pools[rank];
    public int Starts => _pools.Sum(pool => pool.ProcessStarts);
    public int Reuses => _pools.Sum(pool => pool.SessionReuses);
    public void Dispose()
    {
        foreach (var pool in _pools) pool.Dispose();
    }
}

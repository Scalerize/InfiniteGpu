using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Cluster;

public sealed record ClusterJob(Guid TaskId, HubRevision Model, Workload Workload, LayerRange[] Layers,
    int MaxNewTokens, int Epochs, double LearningRate, int MaxTrainingSteps, int FrameLimit, bool Resume = false,
    int SequencesPerStep = 1, bool JsonLines = false, long DatasetBytes = 0, int SequenceCount = 1);
public sealed record DatasetSource(string Url, string Sha256);
public sealed record WorkerAssignment(ClusterJob Job, int Index, Guid SubtaskId, string? Prompt,
    int StartupSeconds, int WorkSeconds, int IdleSeconds, IReadOnlyList<string>? Stop = null)
{
    public StageDefinition Definition => new(Job.Model.Config, Job.Workload, Job.Layers[Index]);
}
public sealed record WorkerReady(long AssignedBytes, long DownloadedBytes, int Tensors, long WorkingSet, int ProcessId,
    int InitialVersion, int TotalSteps);
public sealed record ClusterProgress(string Phase, int Completed, int Total, int Version,
    double? Loss = null, double? GradientNorm = null, string? Text = null);
public sealed record GenerationUsage(int PromptTokens, int[] GeneratedTokens, string[] FinishReasons,
    int[]? PromptTokensBySequence = null, int?[]? EndTokenIds = null);
public sealed record ProjectionUsage(long ForwardCalls, long BackwardCalls, long MatrixBytes, long ReservedBytes, bool Recovered);
public sealed record WorkerResult(int Index, int Version, long DurationTicks, int Calls, long SentBytes, long ReceivedBytes,
    int TokenCount, string? Text, double? InitialLoss, double? Loss, string? AdapterSha256, long AdapterBytes, int DirectLinks,
    LinkSample[]? Paths = null, GenerationUsage? Usage = null, ProjectionUsage? DirectX = null);
public sealed record UploadTarget(string UploadUri, string Reference);
public sealed record PeerIdentity(string Ticket, Uri Api);
public sealed record PeerHello(int Protocol, int Index, Guid TaskId, bool Direct);
public sealed record TrainingCheckpointSource(int Version, IReadOnlyList<CheckpointPart> Parts);
public sealed record CheckpointPart(string Url, string Sha256, int Start, int Count);
public static class ClusterProtocol
{
    public const int Version = 1;
    public const string Header = "X-InfiniteGPU-Ticket";
    public const string Session = "/api/tasks/language/session";
    public const string Link = "/api/tasks/language/link/";
    public const int ControlBytes = 2 * 1024 * 1024;
    public const int ReportBytes = 96 * 1024;
}

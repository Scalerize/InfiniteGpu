namespace InfiniteGPU.Formats.Onnx.Graph;

public class PartitionNode
{
    public int Id { get; set; }
    public List<string> InputNames { get; set; } = new();
    public List<string> OutputNames { get; set; } = new();
    public long EstimatedMemoryBytes { get; set; }
    public long TransferBytes { get; internal set; }
    public List<PartitionNode> PreviousNodes { get; set; } = new();
    public List<PartitionNode> NextNodes { get; set; } = new();
    /// <summary>Source indices in executable order. Immutable weight preparation may move closer to its consumer.</summary>
    public List<int> NodeIndices { get; set; } = new();
    public int ExecutionLevel { get; set; }
    /// <summary>Inclusive and exclusive offsets in the planned topological order.</summary>
    public int StartNodeIndex { get; set; }
    public int EndNodeIndex { get; set; }
    internal OnnxGraph? Analysis { get; init; }
    internal int? ProgramIndex { get; init; }
    internal long SerializedBytes { get; init; }
    internal List<string> WeightNames { get; } = new();
}

public class PartitionGraph
{
    internal int MicroBatchCount { get; set; } = 1;
    internal string[]? SliceInputNames { get; set; }
    public List<PartitionNode> Nodes { get; set; } = new();
    public List<PartitionNode> RootNodes { get; set; } = new();
    public List<PartitionNode> LeafNodes { get; set; } = new();
    public Dictionary<int, List<PartitionNode>> ExecutionLevels { get; set; } = new();
    public int MaxParallelism { get; set; }
    public bool IsPartitioned { get; set; }
    public long TotalModelMemoryBytes { get; set; }
    internal bool ReuseSource { get; init; }
}

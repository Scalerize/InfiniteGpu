namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class StageWindow
{
    private ActivationPeak? _lifetimes;

    public void StartSuffix()
    {
        Start(graph.Nodes.Length);
        Finish();
        _lifetimes = new(graph.Nodes.Length);
    }

    /// <summary>
    /// Grow the final stage to the left. An output that was imported now has
    /// its own producer. The tensor is live only until its last use, and its
    /// existing declaration becomes local metadata or a public graph output.
    /// </summary>
    public void Prepend()
    {
        var node = graph.Nodes[--_first];
        checked
        {
            Work += node.Work;
            _graphBytes += node.WireBytes;
            _pinned += node.ExtraMemory;
            foreach (var output in node.Outputs)
            {
                if (_seen[output.Id] == _epoch)
                {
                    _pinned -= output.Bytes;
                    FeedBytes -= output.Bytes;
                    TransferBytes -= output.Bytes;
                }
                else _graphBytes += output.SerializedBytes;

                if (output.PublicOutput)
                {
                    _live += output.Bytes;
                    _passThrough -= output.Bytes;
                    _graphBytes -= OnnxWeights.WireBytes(output.Declaration.CalculateSize());
                }
                _lifetimes!.Add(_first, output.LastUse, output.Bytes);
            }
            _peak = _lifetimes!.Bytes;
            foreach (var input in node.Inputs) AddFeed(input);
        }
    }
}

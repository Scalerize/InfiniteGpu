using System;
using System.Collections.Generic;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>
/// Incrementally evaluates the contiguous window [start, end). Weights and ONNX feeds are pinned
/// for the session/run. An activation is live from its definition through its last consumer.
/// Importantly, outputs are allocated before their operands can be freed.
/// </summary>
internal sealed partial class StageWindow(OnnxGraph graph, StageLimits? limits = null)
{
    private readonly int[] _seen = new int[graph.ValueCount];
    private readonly StageTransfers? _ports = limits is { } bound ? new(graph, bound) : null;
    private int _epoch, _first;
    private long _pinned, _live, _peak, _graphBytes, _passThrough;
    private bool _privateGraph;
    private int _outgoing;

    public double Work { get; private set; }
    public long TransferBytes { get; private set; }
    public long FeedBytes { get; private set; }
    public long RemoteRuns { get; private set; }
    public long RuntimePeak => checked(_pinned + _peak);
    public long WireBytes => checked(graph.HeaderBytes + OnnxWeights.WireBytes(_graphBytes));
    public long MinimumRequired => RequiredFor(WireBytes, RuntimePeak);
    public long Required => RequiredFor(WireBytes);
    // Managed model bytes coexist with native weights. When copying the result set,
    // all live outputs still belong to ORT and pass-through values are already feeds.
    public long RequiredFor(long modelBytes) => RequiredFor(modelBytes,
        checked(_pinned + Math.Max(_peak, _live * 2 + _passThrough)));

    // For private ports the child keeps the signed graph for admission and a
    // second serialized graph for ORT. This is local memory, never wire traffic.
    private long RequiredFor(long modelBytes, long runtime) => checked(
        Math.Max(modelBytes * 2, modelBytes + runtime) + (_privateGraph ? modelBytes : 0));
    public bool HasOutput => _outgoing > 0;
    internal long OutputBytes => checked(_live + _passThrough);
    internal int Incoming => Ports.Incoming;
    internal int Outgoing => _outgoing;
    internal bool FitsInputs => Ports.FitsInputs(FeedBytes);
    private StageTransfers Ports => _ports ?? throw new InvalidOperationException("Missing stage transfer limits.");
    internal bool FitsTransfer(bool repeat = false) => Ports.Fits(FeedBytes, _outgoing, OutputBytes, repeat || !Terminal);
    internal bool Terminal { get; private set; }

    public void Start(int first)
    {
        _epoch++;
        Terminal = false;
        _privateGraph = false;
        _lifetimes = null;
        _first = first;
        _live = _pinned = _peak = _passThrough = TransferBytes = FeedBytes = RemoteRuns = 0;
        _outgoing = 0;
        _ports?.Reset();
        Work = 0;
        _graphBytes = graph.GraphHeaderBytes;
    }

    private void Include(Operation node)
    {
        Work += node.Work;
        _graphBytes = checked(_graphBytes + node.WireBytes);
        _pinned = checked(_pinned + node.ExtraMemory);
        if (node.Operator is { Domain: "", Name: "ImageDecoder" }) _privateGraph = true;
    }

    public void Append(int index)
    {
        var node = graph.Nodes[index];
        checked
        {
            Include(node);
            foreach (var input in node.Inputs) AddFeed(input);
            foreach (var output in node.Outputs)
            {
                _live += output.Bytes;
                // One ValueInfo per produced tensor, either internal metadata or a stage output.
                _graphBytes += output.SerializedBytes;
                _outgoing++;
                _ports?.Output(output.Id, 1);
            }
            _peak = Math.Max(_peak, _live);
            foreach (var input in node.Inputs)
                if (input.Producer >= _first && input.LastUse == index) Release(input);
            foreach (var output in node.Outputs)
                if (output.LastUse == index) Release(output);
        }
    }

    public void Finish()
    {
        Terminal = true;
        foreach (var output in graph.Results)
        {
            if (output.Producer >= _first) continue;
            AddFeed(output);
            _passThrough = checked(_passThrough + output.Bytes);
            // Earlier public results are also outputs of the terminal graph.
            _graphBytes = checked(_graphBytes + OnnxWeights.WireBytes(output.Declaration.CalculateSize()));
            _outgoing++;
            _ports?.Output(output.Id, 1);
        }
    }

    public void Measure(int first, int end)
    {
        Start(first);
        for (int i = first; i < end; i++) Append(i);
        if (end == graph.Nodes.Length) Finish();
    }

    public void IncludeOriginalFeeds()
    {
        foreach (var input in graph.Model.Graph.Input) AddFeed(graph[input.Name]);
        foreach (var initializer in graph.Model.Graph.Initializer) AddFeed(graph[initializer.Name]);
        foreach (var initializer in graph.Model.Graph.SparseInitializer) AddFeed(graph[initializer.Values.Name]);
    }

    private void AddFeed(TensorEdge input)
    {
        if (input.Producer >= _first || _seen[input.Id] == _epoch) return;
        _seen[input.Id] = _epoch;
        checked
        {
            _pinned += input.Bytes;
            _graphBytes += input.SerializedBytes;
            RemoteRuns += input.RemoteRuns;
            if (input.Producer != TensorEdge.Weight)
            {
                FeedBytes += input.Bytes;
                _ports?.Feed(input.Id, 1);
            }
            if (input.Producer >= 0) TransferBytes += input.Bytes;
        }
    }

    private void Release(TensorEdge edge)
    {
        _live -= edge.Bytes;
        _outgoing--;
        _ports?.Output(edge.Id, -1);
    }
}

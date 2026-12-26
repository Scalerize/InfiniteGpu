using System;
using System.Collections.Generic;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>
/// Incrementally evaluates the contiguous window [start, end). Weights and ONNX feeds are pinned
/// for the session/run. An activation is live from its definition through its last consumer.
/// Importantly, outputs are allocated before their operands can be freed.
/// </summary>
internal sealed partial class StageWindow(OnnxGraph graph)
{
    private readonly int[] _seen = new int[graph.ValueCount];
    private int _epoch, _first;
    private long _pinned, _live, _peak, _graphBytes, _passThrough;
    private int _outgoing;

    public double Work { get; private set; }
    public long TransferBytes { get; private set; }
    public long FeedBytes { get; private set; }
    public long RemoteRuns { get; private set; }
    public long RuntimePeak => checked(_pinned + _peak);
    public long WireBytes => checked(graph.HeaderBytes + OnnxWeights.WireBytes(_graphBytes));
    public long MinimumRequired => Math.Max(checked(RuntimePeak + WireBytes), checked(WireBytes * 2));
    public long Required => RequiredFor(WireBytes);
    // Managed model bytes coexist with native weights. When copying the result set,
    // all live outputs still belong to ORT and pass-through values are already feeds.
    public long RequiredFor(long modelBytes) => checked(Math.Max(modelBytes * 2,
        modelBytes + _pinned + Math.Max(_peak, _live * 2 + _passThrough)));
    public bool HasOutput => _outgoing > 0;

    public void Start(int first)
    {
        _epoch++;
        _lifetimes = null;
        _first = first;
        _live = _pinned = _peak = _passThrough = TransferBytes = FeedBytes = RemoteRuns = 0;
        _outgoing = 0;
        Work = 0;
        _graphBytes = graph.GraphHeaderBytes;
    }

    public void Append(int index)
    {
        var node = graph.Nodes[index];
        checked
        {
            Work += node.Work;
            _graphBytes += node.WireBytes;
            _pinned += node.ExtraMemory;
            foreach (var input in node.Inputs) AddFeed(input);
            foreach (var output in node.Outputs)
            {
                _live += output.Bytes;
                // One ValueInfo per produced tensor, either internal metadata or a stage output.
                _graphBytes += output.SerializedBytes;
                _outgoing++;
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
        foreach (var output in graph.Results)
        {
            if (output.Producer >= _first) continue;
            AddFeed(output);
            _passThrough = checked(_passThrough + output.Bytes);
            // Earlier public results are also outputs of the terminal graph.
            _graphBytes = checked(_graphBytes + OnnxWeights.WireBytes(output.Declaration.CalculateSize()));
            _outgoing++;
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
            if (input.Producer != TensorEdge.Weight) FeedBytes += input.Bytes;
            if (input.Producer >= 0) TransferBytes += input.Bytes;
        }
    }

    private void Release(TensorEdge edge)
    {
        _live -= edge.Bytes;
        _outgoing--;
    }
}

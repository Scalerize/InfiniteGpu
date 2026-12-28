using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Training;
using Microsoft.ML.OnnxRuntime;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Training;

/// <summary>Separate user feeds from private ORT parameters and accumulation buffers.
/// Whole-graph updates need no loss decomposition. A shared argument on a row split
/// additionally requires a proof on the forward slice that produced the loss.</summary>
internal static class TrainingFeedPlan
{
    internal static IReadOnlySet<string> SharedNames(byte[] model, IReadOnlyList<NamedOnnxValue> inputs,
        IReadOnlyList<NamedOnnxValue> targets, CancellationToken token)
    {
        if (inputs.Count + (long)targets.Count <= 1) return new HashSet<string>(StringComparer.Ordinal);
        var signature = ModelInputs.Read(model, token);
        return TrainingInputAxes.SharedNames(inputs.Concat(targets).Select(input =>
        {
            if (!signature.TryGetValue(input.Name, out var port))
                throw new InvalidDataException("A supplied training input is missing from the graph.");
            return (input.Name, MicroBatches.Symbols(port));
        }));
    }

    internal static void Verify(byte[] training, IReadOnlyList<NamedOnnxValue> inputs,
        IReadOnlyList<NamedOnnxValue> targets, TrainingJob job, CancellationToken token)
    {
        if (!job.SlicesDataset || !job.Tensors.Any(t => t.Shared)) return;
        var model = new OnnxEnvelope(true, false, token).Read(training);
        var feeds = TensorLayout.ReadInputs(inputs.Concat(targets).ToArray());
        var forward = BeforeMean(model, feeds, token);
        try
        {
#if WINDOWS || TEST_DIRECTML
            InfiniteGPU.Compute.Operators.IRuntimeKernels? target = null;
#else
            var target = ExecutionAdmission.InstalledKernels;
#endif
            var source = new OnnxGraph(forward, feeds, new OnnxWeights(null), token, target: target);
            var proof = MicroBatches.Inspect(source, feeds, canReplicate: true, token: token, requireSampleAxis: true);
            if (proof.Samples != job.TotalSamples ||
                !job.Tensors.Where(t => !t.Shared).Select(t => t.Name).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(proof.SliceInputNames ?? feeds.Keys.ToArray()))
                throw new InvalidDataException("The graph and the assigned training inputs disagree.");
            foreach (int rows in BatchSizes(job))
                if (rows < job.TotalSamples) proof.ForRows(rows, token);
        }
        catch (ArgumentException error)
        {
            // Return the same invalid-artifact result as the isolated worker
            // for a full or partial layout that conflicts with a declaration.
            throw new InvalidOperationException("Invalid ONNX training artifact for the assigned batches.", error);
        }
    }

    private static HashSet<int> BatchSizes(TrainingJob job)
    {
        // Check both possible shard sizes and both possible local mini-batch
        // sizes before the first update, including the final global window.
        var sizes = new HashSet<int>();
        var global = job.Round.GlobalBatchSize.GetValueOrDefault();
        if (global > 0)
        {
            AddWindow(Math.Min(global, job.TotalSamples));
            if (job.TotalSamples % global != 0) AddWindow(job.TotalSamples % global);
        }
        else AddWindow(job.TotalSamples);
        return sizes;

        void AddWindow(int samples)
        {
            int workers = Math.Min(job.ShardCount, samples);
            AddShard(samples / workers);
            if (samples % workers != 0) AddShard(samples / workers + 1);
        }

        void AddShard(int rows)
        {
            int size = job.BatchSize == 0 ? rows : Math.Min(job.BatchSize, rows);
            sizes.Add(size);
            if (rows % size != 0) sizes.Add(rows % size);
        }
    }

    private static ModelProto BeforeMean(ModelProto model, Dictionary<string, TensorLayout> feeds,
        CancellationToken token)
    {
        var original = model.Graph;
        var loss = original.Output.FirstOrDefault();
        var producer = loss == null ? null :
            original.Node.SingleOrDefault(n => n.Output.FirstOrDefault() == loss.Name);
        if (producer == null || loss?.Type?.TensorType is not { } scalar ||
            !TrainingMeanLoss.Accepts(producer.Domain, producer.OpType, producer.Input.Count,
                producer.Attribute.Select(a => (a.Name, a.I, a.S.Memory))))
            throw new NotSupportedException("Shared training inputs require an independent mean loss for row splits.");

        // Backward nodes may be interleaved with forward nodes. Follow tensor
        // names from the loss arguments, preserving only their actual ancestors.
        var required = new HashSet<string>(producer.Input, StringComparer.Ordinal);
        var ordered = new Stack<NodeProto>();
        for (int i = original.Node.Count - 1; i >= 0; --i)
        {
            token.ThrowIfCancellationRequested();
            var node = original.Node[i];
            if (!node.Output.Any(required.Contains)) continue;
            ordered.Push(node);
            foreach (var name in node.Input)
                if (name.Length != 0) required.Add(name);
        }
        var graph = new GraphProto { Name = original.Name };
        graph.Node.Add(ordered);
        graph.Initializer.Add(original.Initializer.Where(w => required.Contains(w.Name)));
        graph.SparseInitializer.Add(original.SparseInitializer.Where(w => required.Contains(w.Values.Name)));
        graph.ValueInfo.Add(original.ValueInfo.Where(v => required.Contains(v.Name)));
        var defaults = graph.Initializer.Select(t => t.Name).Concat(graph.SparseInitializer.Select(t => t.Values.Name))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var input in original.Input)
        {
            if (!required.Contains(input.Name)) continue;
            graph.Input.Add(input);
            if (feeds.ContainsKey(input.Name) || defaults.Contains(input.Name)) continue;
            // A parameter needs only a fixed layout for this proof. Never
            // allocate its bytes, or bind relative to a user-provided feed.
            if (input.Type?.TensorType?.Shape is not { } shape || shape.Dim.Any(d =>
                d.ValueCase != TensorShapeProto.Types.Dimension.ValueOneofCase.DimValue || d.DimValue <= 0))
                throw new NotSupportedException("Training parameters require a fixed shape before row splits.");
            feeds.Add(input.Name, new TensorLayout(input.Type.TensorType.ElemType,
                shape.Dim.Select(d => d.DimValue).ToArray()));
        }
        for (int i = 0; i < producer.Input.Count; ++i)
        {
            string name = producer.Input[i];
            var declaration = original.ValueInfo.Concat(original.Input).FirstOrDefault(v => v.Name == name);
            graph.Output.Add(declaration ?? new ValueInfoProto
            {
                Name = name,
                Type = new TypeProto { TensorType = new TypeProto.Types.Tensor
                    { ElemType = i == 0 ? scalar.ElemType : (int)TensorProto.Types.DataType.Int64 } }
            });
        }
        return new ModelProto
        {
            IrVersion = model.IrVersion, OpsetImport = { model.OpsetImport },
            MetadataProps = { model.MetadataProps }, Graph = graph
        };
    }
}

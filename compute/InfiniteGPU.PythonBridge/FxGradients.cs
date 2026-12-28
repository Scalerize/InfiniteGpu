using System.Runtime.InteropServices;
using SampleLoss = InfiniteGPU.Compute.Operators.SampleLoss;
using LossReduction = InfiniteGPU.Compute.Operators.LossReduction;
using MaskedNormalization = InfiniteGPU.Compute.Operators.MaskedNormalization;
using OperationKind = InfiniteGPU.Compute.Operators.OperationKind;
using GatherAdjoint = InfiniteGPU.Compute.Operators.GatherAdjoint;
using AveragePoolAdjoint = InfiniteGPU.Compute.Operators.AveragePoolAdjoint;
using Pooling = InfiniteGPU.Compute.Operators.Pooling;
using ResizeAdjoint = InfiniteGPU.Compute.Operators.ResizeAdjoint;
using ResizeOperation = InfiniteGPU.Compute.Operators.ResizeOperation;
using TensorPadding = InfiniteGPU.Compute.Operators.TensorPadding;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>First-order reverse mode for pure FP32 segments. Each backward call consumes saved forward values only.</summary>
internal static class FxGradients
{
    // SoftMarginLoss accepts floating labels but ATen only differentiates the prediction.
    // Require an explicit, frozen input so a computed label cannot hide a trainable path.
    internal static HashSet<int> FrozenTargets(FxRegion region, Func<int, bool>? trainable = null)
    {
        var targets = new HashSet<int>();
        foreach (var step in region.Steps)
        {
            if (step.Call is not { Name: "soft_margin_loss" } call || !BinaryLoss(call)) continue;
            int target = call.Slots[1];
            if ((uint)target >= region.InputCount || target == call.Slots[0] || trainable?.Invoke(target) == true)
                throw new NotSupportedException("Soft margin loss requires external, frozen labels.");
            targets.Add(target);
        }
        return targets;
    }

    internal static FxRegion Forward(FxRegion region)
    {
        if (!TensorRegion.ValidSize(region.InputCount, region.Steps.Count, region.Outputs.Count) ||
            region.InputCount > TensorRegion.MaximumOutputs || region.Steps.Count > TensorRegion.MaximumOutputs ||
            region.Steps.Any(s => s.Op is not (FxOp.Sin or FxOp.Cos or FxOp.Square or
            FxOp.Multiply or FxOp.Add or FxOp.Subtract or FxOp.Neg or FxOp.Sum or FxOp.Mean or FxOp.Tanh or
            FxOp.Sigmoid or FxOp.Exp or FxOp.Log or FxOp.Divide or FxOp.Power or FxOp.Transpose2D or
            FxOp.MatMul or FxOp.Softmax or FxOp.LogSoftmax or FxOp.Sqrt or FxOp.Reciprocal or FxOp.Tan or
            FxOp.Sinh or FxOp.Cosh or FxOp.Asin or FxOp.Acos or FxOp.Atan or FxOp.Asinh or FxOp.Acosh or
            FxOp.Atanh or FxOp.Erf or FxOp.Relu or FxOp.Abs) &&
                (s.Op != FxOp.Aten || !FxActivationGradient.Supports(s.Call) && !Regression(s.Call) &&
                    !Diagonal(s.Call) && !Window(s.Call) && !Columns(s.Call) && !Arrangement(s.Call) &&
                    !Classification(s.Call) && !Border(s.Call) && !Masked(s.Call) && !Interpolation(s.Call) &&
                    !Average(s.Call) && !Lookup(s.Call) && !FxSliceGradient.Supports(s.Call) &&
                    !BinaryLoss(s.Call) && !FxMetricGradient.Supports(s.Call) &&
                    !FxWeightGradient.Supports(s.Call) && !FxGroupGradient.Supports(s.Call) &&
                    !FxNormalizationGradient.Supports(s.Call))))
            throw new NotSupportedException("No verified derivative for this FX region.");
        // Save private views as dense activations and keep their logical slots for backward.
        var steps = region.Steps.ToList();
        var outputs = Enumerable.Range(region.InputCount, region.Steps.Count).ToArray();
        for (int i = 0; i < region.Steps.Count; ++i)
        {
            var saved = region.Steps[i];
            bool partitionView = saved.Call is { Parts: > 0 } part && AtenOperations.MayAliasInput(part.Resolve());
            if (saved.Op != FxOp.Transpose2D && !partitionView) continue;
            if (region.Outputs.Contains(outputs[i])) throw new NotSupportedException("An FX view cannot escape.");
            steps.Add(partitionView
                ? new(FxOp.Aten, outputs[i], Call: new("clone", "", [outputs[i]], new()))
                : new(FxOp.Multiply, outputs[i], Scalar: 1));
            outputs[i] = region.InputCount + steps.Count - 1;
        }
        return region with { Steps = steps, Outputs = outputs };
    }

    // The isolated interpreter will read the saved values and the user's output
    // cotangents together. Check that layout before paying for the forward pass.
    internal static void CheckBackwardBudget(FxRegion source, FxBinding forward)
    {
        int count = source.InputCount;
        int Slot(int slot) => slot < count ? slot : forward.Outputs[slot - count];
        int Size(int slot) => forward.Program.Values[Slot(slot)].Bytes;

        long remaining = FxTensor.MaximumBytes;
        for (int i = 0; i < count + source.Steps.Count; ++i)
            remaining -= Size(i);
        foreach (int slot in source.Outputs)
            remaining -= Size(slot);
        var units = new HashSet<int>();
        int stackSteps = 0;
        for (int i = 0; i < source.Steps.Count; ++i)
        {
            var step = source.Steps[i];
            if (Classification(step.Call) && (step.Call!.Slots[1] >= count || Rank(step.Input) is not (2 or 4)))
                throw new NotSupportedException("The class loss derivative requires external labels and a matrix or image batch.");
            if (Masked(step.Call))
            {
                var maskedCall = step.Call!;
                var scores = forward.Program.Values[Slot(step.Input)];
                long axis = maskedCall.Arguments.Values.OfType<AtenInteger>().Single(a => a.Name == "dim").Value;
                bool safe = maskedCall.Name == "_safe_softmax";
                if (!safe && (uint)maskedCall.Slots[1] >= count)
                    throw new NotSupportedException("A softmax derivative requires an external mask.");
                var reverse = new MaskedNormalization(OperationKind.MaskedSoftmaxGradient, axis);
                // The safe derivative is an ordinary softmax derivative using
                // the saved zero probabilities. The explicit mask remains live.
                long bytes = safe
                    ? 5L * scores.Bytes + scores.Bytes / scores.Dimensions[(int)(axis < 0 ? axis + Rank(step.Input) : axis)] + sizeof(long)
                    : 3L * scores.Bytes + Size(maskedCall.Slots[1]) + reverse.Workspace(scores.Bytes, scores.Dimensions.AsSpan());
                if (bytes > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("A masked softmax derivative exceeds the region budget.");
            }
            if (FxSliceGradient.Supports(step.Call))
            {
                var sliceCall = step.Call!;
                int output = Slot(count + i);
                // A saved partition view is a later clone. Price the original slice.
                var op = forward.Program.Steps[sliceCall.Parts == 0 ? output - forward.Program.InputCount : i].Operation;
                var input = forward.Program.Values[Slot(step.Input)];
                var selected = forward.Program.Values[sliceCall.Slots.Length == 1 ? output : Slot(sliceCall.Slots[1])];
                if (FxSliceGradient.Cost(op, input, selected) > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("A slice derivative exceeds the region budget.");
            }
            if (BinaryLoss(step.Call))
            {
                int output = Slot(count + i);
                var objective = (SampleLoss)forward.Program.Steps[output - forward.Program.InputCount].Operation;
                var input = forward.Program.Values[Slot(step.Input)];
                var seed = forward.Program.Values[output];
                // Input pair, cotangent and prediction gradient. Only BCE differentiates labels.
                long bytes = 3L * input.Bytes + seed.Bytes;
                if (objective.Kind == OperationKind.SoftMarginLoss)
                {
                    if ((uint)step.Call!.Slots[1] >= count || step.Input == step.Call.Slots[1])
                        throw new NotSupportedException("Soft margin loss requires external, frozen labels.");
                    var reverse = new SampleLoss(OperationKind.SoftMarginGradient, objective.Reduction);
                    bytes += new SampleLossLayout(reverse, [seed, input, input]).Workspace;
                }
                else bytes += 4L * input.Bytes + (objective.Reduction == LossReduction.Mean
                    ? seed.Bytes + sizeof(float) : 0);
                if (bytes > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("A binary loss derivative exceeds the region budget.");
            }
            if (FxMetricGradient.Supports(step.Call))
            {
                if (forward.Program.Steps[Slot(count + i) - forward.Program.InputCount].Operation is
                    InfiniteGPU.Compute.Operators.VectorMetric { UseProduct: true })
                    throw new NotSupportedException("The product-based distance derivative is not available.");
                var ids = step.Call!.Slots;
                var x = forward.Program.Values[Slot(ids[0])];
                var y = ids.Length == 2 ? forward.Program.Values[Slot(ids[1])] : null;
                var lengths = forward.Program.Values[Slot(count + i)];
                if (FxMetricGradient.Cost(x, y, lengths, ids[0] == ids[^1]) > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("A distance derivative exceeds the region budget.");
            }
            if (FxWeightGradient.Supports(step.Call))
            {
                var weightCall = step.Call!;
                int output = Slot(count + i);
                var op = (InfiniteGPU.Compute.Operators.WeightScaling)
                    forward.Program.Steps[output - forward.Program.InputCount].Operation;
                var v = forward.Program.Values[Slot(weightCall.Slots[0])];
                var g = forward.Program.Values[Slot(weightCall.Slots[1])];
                if (FxWeightGradient.Cost(op, v, g) > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("A weight normalization derivative exceeds the region budget.");
            }
            if (FxGroupGradient.Supports(step.Call))
            {
                var grouped = step.Call!;
                int output = Slot(count + i);
                var op = (InfiniteGPU.Compute.Operators.ChannelNormalization)
                    forward.Program.Steps[output - forward.Program.InputCount].Operation;
                var x = forward.Program.Values[Slot(grouped.Slots[0])];
                var weight = forward.Program.Values[Slot(grouped.Slots[1])];
                if (FxGroupGradient.Cost(op, x, weight) > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("A grouped normalization derivative exceeds the region budget.");
            }
            if (FxNormalizationGradient.Supports(step.Call))
            {
                var affine = step.Call!;
                long bytes = FxNormalizationGradient.Cost(affine, forward.Program.Values[Slot(affine.Slots[0])]);
                if (bytes > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("An affine normalization derivative exceeds the region budget.");
            }
            if (Lookup(step.Call))
            {
                var lookup = step.Call!;
                if ((uint)lookup.Slots[1] >= count)
                    throw new NotSupportedException("A lookup derivative requires external indices.");
                var value = forward.Program.Values[Slot(step.Input)];
                var index = forward.Program.Values[Slot(lookup.Slots[1])];
                var gradient = forward.Program.Values[Slot(count + i)];
                var parameters = LookupParameters(lookup);
                var reverse = lookup.Name switch
                {
                    "embedding" => GatherAdjoint.Table(value.Dimensions[0], value.Dimensions[1],
                        parameters.Padding, parameters.Scale),
                    "index_select" => GatherAdjoint.Select(parameters.Axis, value.Dimensions.AsSpan()),
                    _ => GatherAdjoint.Elements(parameters.Axis)
                };
                TensorSpec[] ports = reverse.Indices == 1 ? [gradient, index] : [gradient, value, index];
                var layout = new GatherGradientLayout(reverse, ports);
                if (layout.Workspace + layout.Output.Bytes + ports.Sum(t => (long)t.Bytes) > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("A lookup derivative exceeds the region budget.");
            }
            if (Average(step.Call))
            {
                int output = Slot(count + i);
                var gradient = forward.Program.Values[output];
                var original = forward.Program.Values[Slot(step.Input)];
                var op = forward.Program.Steps[output - forward.Program.InputCount].Operation;
                var reverse = new AveragePoolAdjoint(original.Dimensions.Length - 2, op as Pooling);
                var layout = new AverageGradientLayout(reverse, gradient, original);
                if (layout.Workspace + 2L * original.Bytes + gradient.Bytes > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("A pooling derivative exceeds the region budget.");
            }
            if (Interpolation(step.Call))
            {
                int output = Slot(count + i);
                var resized = forward.Program.Values[output];
                var beforeResize = forward.Program.Values[Slot(step.Input)];
                var op = (ResizeOperation)forward.Program.Steps[output - forward.Program.InputCount].Operation;
                var reverse = new ResizeAdjoint(op, beforeResize.Dimensions.AsSpan());
                if (reverse.Cost(resized.Bytes).Workspace + beforeResize.Bytes + resized.Bytes > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("A resize derivative exceeds the region budget.");
            }
            if (Border(step.Call))
            {
                int output = Slot(count + i);
                var op = (TensorPadding)forward.Program.Steps[output - forward.Program.InputCount].Operation;
                var padded = forward.Program.Values[output];
                var shape = forward.Program.Values[Slot(step.Input)];
                var axes = step.Call!.Arguments.Values.OfType<AtenIntegers>().Single().Values.Length / 2;
                var layout = new PaddingGradientLayout(new(op, axes), padded, shape);
                if (layout.Workspace + 2L * shape.Bytes + padded.Bytes > FxBinding.DesktopRegionBytes)
                    throw new InvalidDataException("A padding derivative exceeds the region budget.");
            }
            // Each stack input requires its own selection. Repeated inputs
            // additionally sum their cotangents before any backward request.
            if (step.Call is { Name: "stack" or "pad_sequence" } call)
            {
                stackSteps += 2 * call.Slots.Length - call.Slots.Distinct().Count();
                if (call.Name == "pad_sequence")
                {
                    var outputShape = forward.Program.Values[Slot(count + i)];
                    bool batchFirst = call.Arguments.Values.Any(a => a is AtenFlag { Name: "batch_first", Value: true });
                    int full = outputShape.Bytes / call.Slots.Length;
                    long bytes = 3L * outputShape.Bytes + 4L * sizeof(long) * call.Slots.Length;
                    var seen = new HashSet<int>();
                    foreach (int operand in call.Slots)
                    {
                        if (!seen.Add(operand)) bytes += Size(operand);
                        if (Size(operand) == full) continue;
                        bytes += Size(operand) + 4L * sizeof(long);
                        ++stackSteps;
                    }
                    if (outputShape.Dimensions[batchFirst ? 0 : 1] != call.Slots.Length ||
                        bytes > FxBinding.DesktopRegionBytes)
                        throw new InvalidDataException("A sequence-padding derivative exceeds its region budget.");
                }
                if (stackSteps > TensorRegion.MaximumSteps)
                    throw new InvalidDataException("Stack derivatives exceed the backward operation budget.");
            }
            if (step.Op is FxOp.Sum or FxOp.Mean && units.Add(step.Input)) remaining -= Size(step.Input);
            if (step.Op == FxOp.MatMul && (Rank(step.Input) != 2 || Rank(step.Other!.Value) != 2))
                throw new NotSupportedException("Only matrix products of rank two have a verified backward pass.");
        }
        if (remaining < 0) throw new InvalidDataException("Gradient input budget exceeded.");

        int Rank(int slot) => forward.Program.Values[Slot(slot)].Dimensions.Length;
    }

    internal static (FxRegion Region, FxTensor[] Inputs) Backward(FxRegion region, FxTensor[] saved, FxTensor[] seeds,
        IReadOnlyList<int>? selected = null, IReadOnlyDictionary<int, FxTensor>? accumulated = null)
    {
        int backwardId = region.BackwardId();
        if (!TensorRegion.ValidSize(region.InputCount, region.Steps.Count, region.Outputs.Count) ||
            region.Steps.Count > TensorRegion.MaximumOutputs || region.InputCount > TensorRegion.MaximumOutputs ||
            saved.Length != region.InputCount + region.Steps.Count || seeds.Length != region.Outputs.Count ||
            seeds.Any(t => t.Type != FxElementType.Float32))
            throw new InvalidDataException("Invalid FX gradient ports.");

        // Labels and explicit masks are saved for the reverse call but have no derivative.
        // Do not silently drop any other external or intermediate value.
        var fixedInputs = FrozenTargets(region);
        foreach (int i in fixedInputs)
            if (saved[i].Type != FxElementType.Float32)
                throw new InvalidDataException("Soft margin loss needs floating labels.");
        foreach (var step in region.Steps)
        {
            if (step.Call is { Name: "_masked_softmax" } call && Masked(call))
            {
                int mask = call.Slots[1];
                if ((uint)mask >= region.InputCount || saved[mask].Type != FxElementType.Bool ||
                    !saved[mask].Shape.AsSpan().SequenceEqual(saved[step.Input].Shape))
                    throw new InvalidDataException("Invalid softmax mask for the reverse call.");
                fixedInputs.Add(mask);
                continue;
            }
            if (Lookup(step.Call))
            {
                int ids = step.Call!.Slots[1];
                if ((uint)ids >= region.InputCount || saved[ids].Type != FxElementType.Int64)
                    throw new InvalidDataException("Invalid lookup derivative ports.");
                fixedInputs.Add(ids);
                continue;
            }
            if (!Classification(step.Call)) continue;
            int labels = step.Call!.Slots[1];
            if ((uint)labels >= region.InputCount || saved[labels].Type != FxElementType.Int64 ||
                saved[step.Input].Shape.Length is not (2 or 4))
                throw new InvalidDataException("Invalid classification derivative ports.");
            fixedInputs.Add(labels);
        }
        for (int i = 0; i < saved.Length; ++i)
            if (saved[i].Type != FxElementType.Float32 && !fixedInputs.Contains(i))
                throw new InvalidDataException("Unsupported FX saved tensor type.");

        var data = new List<FxTensor>(saved.Length + seeds.Length);
        data.AddRange(saved);
        data.AddRange(seeds);
        var gradients = new int?[saved.Length];
        for (int i = 0; i < seeds.Length; i++)
        {
            int output = region.Outputs[i];
            if (!seeds[i].Shape.AsSpan().SequenceEqual(saved[output].Shape) || gradients[output].HasValue)
                throw new InvalidDataException("Invalid FX cotangent.");
            gradients[output] = saved.Length + i;
        }

        // A reduction's reverse broadcasts its scalar cotangent. Do not read a potentially
        // non-finite primal as a substitute for a matrix of ones.
        var units = new Dictionary<int, int>();
        long remaining = FxTensor.MaximumBytes - data.Sum(t => (long)t.Data.Length);
        if (remaining < 0) throw new InvalidDataException("Gradient input budget exceeded.");
        foreach (var step in region.Steps)
        {
            if (step.Op is not (FxOp.Sum or FxOp.Mean) || !units.TryAdd(step.Input, data.Count)) continue;
            var source = saved[step.Input];
            if ((remaining -= source.Data.Length) < 0) throw new InvalidDataException("Gradient input budget exceeded.");
            byte[] ones = new byte[source.Data.Length];
            MemoryMarshal.Cast<byte, float>(ones).Fill(1);
            data.Add(new(FxElementType.Float32, source.Shape, ones));
        }

        int previousStart = data.Count;
        if (accumulated != null)
        {
            if (selected == null) throw new InvalidDataException("An accumulated gradient needs a target.");
            foreach (int target in selected)
            {
                if (!accumulated.TryGetValue(target, out var value)) continue;
                if ((uint)target >= saved.Length || value.Type != FxElementType.Float32 ||
                    !value.Shape.AsSpan().SequenceEqual(saved[target].Shape) || (remaining -= value.Data.Length) < 0)
                    throw new InvalidDataException("A accumulated gradient exceeds the bound or has the wrong shape.");
                data.Add(value);
            }
        }

        var steps = new List<FxStep>();
        for (int i = region.Steps.Count - 1; i >= 0; --i)
        {
            int result = region.InputCount + i;
            if (gradients[result] is not int g) continue;
            var step = region.Steps[i];
            int x = step.Input;
            if (step.Op == FxOp.MatMul)
            {
                int right = step.Other!.Value;
                if (saved[x].Shape.Length != 2 || saved[right].Shape.Length != 2)
                    throw new NotSupportedException("Only matrix products of rank two have a verified backward pass.");
                Accumulate(x, Op(FxOp.MatMul, g, Op(FxOp.Transpose2D, right)), x);
                Accumulate(right, Op(FxOp.MatMul, Op(FxOp.Transpose2D, x), g), right);
                continue;
            }
            if (step.Op == FxOp.Aten && Masked(step.Call))
            {
                var call = step.Call!;
                var axis = call.Arguments.Values.OfType<AtenInteger>().Single(a => a.Name == "dim");
                int slope = call.Name == "_safe_softmax"
                    ? Softmax(g, result, axis.Value)
                    : Append(new(FxOp.Aten, g, Call: new("_masked_softmax_backward", "",
                        [g, result, call.Slots[1]], new(axis))));
                Accumulate(x, slope, x);
                continue;
            }
            if (step.Op == FxOp.Aten && FxSliceGradient.Supports(step.Call))
            {
                FxSliceGradient.Emit(step.Call!, saved[x].Shape, g, Append, Accumulate);
                continue;
            }
            if (step.Op == FxOp.Aten && FxMetricGradient.Supports(step.Call))
            {
                FxMetricGradient.Emit(step.Call!, g, result, Append, Accumulate);
                continue;
            }
            if (step.Op == FxOp.Aten && FxWeightGradient.Supports(step.Call))
            {
                FxWeightGradient.Emit(step.Call!, g, Append, Accumulate);
                continue;
            }
            if (step.Op == FxOp.Aten && FxGroupGradient.Supports(step.Call))
            {
                FxGroupGradient.Emit(step.Call!, saved[x].Shape, g, Append, Accumulate);
                continue;
            }
            if (step.Op == FxOp.Aten && FxNormalizationGradient.Supports(step.Call))
            {
                var affine = step.Call!;
                var derivatives = FxNormalizationGradient.Create(affine, g, saved[x].Shape.Length, Append);
                Accumulate(x, derivatives.Input, x);
                if (derivatives.Weight is int dw) Accumulate(affine.Slots[1], dw, affine.Slots[1]);
                if (derivatives.Bias is int bias) Accumulate(affine.Slots[2], bias, affine.Slots[2]);
                continue;
            }
            if (step.Op == FxOp.Aten && Lookup(step.Call))
            {
                var call = step.Call!;
                int index = call.Slots[1];
                var parameters = LookupParameters(call);
                var axis = new AtenInteger("dim", parameters.Axis);
                FxAtenCall reverse = call.Name switch
                {
                    "embedding" => new("embedding_dense_backward", "", [g, index],
                        new(new AtenInteger("num_weights", saved[x].Shape[0]),
                            new AtenInteger("padding_idx", parameters.Padding),
                            new AtenFlag("scale_grad_by_freq", parameters.Scale))),
                    "index_select" => new("index_select_backward", "", [g, index],
                        new(new AtenIntegers("self_sizes", Array.ConvertAll(saved[x].Shape, v => (long)v)), axis)),
                    _ => new("gather_backward", "", [g, x, index], new(axis, new AtenFlag("sparse_grad", false)))
                };
                Accumulate(x, Append(new(FxOp.Aten, g, Call: reverse)), x);
                continue;
            }
            if (step.Op == FxOp.Aten && Average(step.Call))
            {
                var reverse = AverageBackward(step.Call!, g, x);
                Accumulate(x, Append(new(FxOp.Aten, g, Call: reverse)), x);
                continue;
            }
            if (step.Op == FxOp.Aten && Interpolation(step.Call))
            {
                var call = step.Call!;
                // vec overloads were admitted only with explicit output sizes.
                // Preserve validated optional scales on the ordinary overloads.
                var attributes = call.Arguments.Values.Where(a => a.Name != "scale_factors").ToList();
                attributes.Add(new AtenIntegers("input_size", Array.ConvertAll(saved[x].Shape, v => (long)v)));
                var reverse = new FxAtenCall(call.Name + "_backward", "", [g], new([.. attributes]));
                Accumulate(x, Append(new(FxOp.Aten, g, Call: reverse)), x);
                continue;
            }
            if (step.Op == FxOp.Aten && Border(step.Call))
            {
                var call = step.Call!;
                var padding = call.Arguments.Values.OfType<AtenIntegers>().Single();
                string family = call.Name;
                if (family == "pad")
                {
                    string mode = call.Arguments.Values.OfType<AtenText>().Single().Value;
                    string prefix = mode == "reflect" ? "reflection" : "replication";
                    family = prefix + "_pad" + padding.Values.Length / 2 + "d";
                }
                var reverse = new FxAtenCall(family + "_backward", "", [g, x],
                    new(new AtenIntegers("padding", padding.Values)));
                Accumulate(x, Append(new(FxOp.Aten, g, Call: reverse)), x);
                continue;
            }
            if (step.Op == FxOp.Aten && Classification(step.Call))
            {
                var call = step.Call!;
                int labels = call.Slots[1];
                string family = saved[x].Shape.Length == 4 ? "nll_loss2d" : "nll_loss";
                long ignore = call.Arguments.Values.OfType<AtenInteger>()
                    .SingleOrDefault(p => p.Name == "ignore_index")?.Value ?? -100;
                var settings = new AtenArguments(new AtenInteger("reduction", 1), new AtenInteger("ignore_index", ignore));
                // Materialize only the sum of active weights, without evaluating the loss twice.
                int mass = Append(new(FxOp.Aten, x,
                    Call: new(family + "_forward", "", [x, labels], settings) { Output = 1 }));
                int slope = Append(new(FxOp.Aten, g,
                    Call: new(family + "_backward", "", [g, x, labels, mass], settings)));
                if (call.Name == "cross_entropy_loss")
                {
                    int probabilities = Op(FxOp.Exp, Op(FxOp.LogSoftmax, x, scalar: 1));
                    slope = Op(FxOp.Subtract, slope,
                        Op(FxOp.Multiply, probabilities, Op(FxOp.SumAxisKeep, slope, scalar: 1)));
                }
                Accumulate(x, slope, x);
                continue;
            }
            if (step.Op == FxOp.Aten && Arrangement(step.Call))
            {
                var call = step.Call!;
                var attributes = call.Arguments.Values;
                if (call.Name is "stack" or "pad_sequence")
                {
                    if (steps.Count + call.Slots.Length > TensorRegion.MaximumSteps)
                        throw new InvalidDataException("Stack derivatives exceed the backward operation budget.");
                    bool padding = call.Name == "pad_sequence";
                    bool batchFirst = attributes.Any(a => a is AtenFlag { Name: "batch_first", Value: true });
                    long axis = padding ? batchFirst ? 0 : 1 : attributes.OfType<AtenInteger>().SingleOrDefault()?.Value ?? 0;
                    bool left = attributes.Any(a => a is AtenText { Name: "padding_side", Value: "left" });
                    int maximum = padding ? saved[result].Shape[batchFirst ? 1 : 0] : 0;
                    for (int j = 0; j < call.Slots.Length; ++j)
                    {
                        var args = new AtenArguments(new AtenInteger("dim", axis), new AtenInteger("index", j));
                        int selection = Append(new(FxOp.Aten, g, Call: new("select_copy", "int", [g], args)));
                        if (padding && saved[call.Slots[j]].Shape[0] != maximum)
                        {
                            int length = saved[call.Slots[j]].Shape[0];
                            int start = left ? maximum - length : 0;
                            var crop = new AtenArguments(new AtenInteger("dim", 0), new AtenInteger("start", start),
                                new AtenInteger("end", start + length), new AtenInteger("step", 1));
                            selection = Append(new(FxOp.Aten, selection, Call: new("slice_copy", "Tensor", [selection], crop)));
                        }
                        Accumulate(call.Slots[j], selection, call.Slots[j]);
                    }
                    continue;
                }
                var inverse = attributes.Where(a => a.Name == "dims").ToList();
                if (call.Name == "rot90")
                    inverse.Add(new AtenInteger("k", -((attributes.OfType<AtenInteger>().SingleOrDefault()?.Value ?? 1) % 4)));
                else
                {
                    var shifts = attributes.OfType<AtenIntegers>().Single(a => a.Name == "shifts");
                    inverse.Add(new AtenIntegers("shifts", Array.ConvertAll(shifts.Values, n => checked(-n))));
                }
                var reverse = new FxAtenCall(call.Name, "", [g], new([.. inverse]));
                Accumulate(x, Append(new(FxOp.Aten, g, Call: reverse)), x);
                continue;
            }
            if (step.Op == FxOp.Aten && Columns(step.Call))
            {
                var call = step.Call!;
                bool fold = call.Name == "col2im";
                var arguments = call.Arguments.Values.Where(p => p.Name != "output_size").ToList();
                if (!fold)
                {
                    var shape = saved[x].Shape;
                    arguments.Add(new AtenIntegers("output_size", [shape[^2], shape[^1]]));
                }
                var reverse = new FxAtenCall(fold ? "im2col" : "col2im", "", [g], new([.. arguments]));
                Accumulate(x, Append(new(FxOp.Aten, g, Call: reverse)), x);
                continue;
            }
            if (step.Op == FxOp.Aten && Window(step.Call))
            {
                var call = step.Call!;
                long Parameter(string key) => call.Arguments.Values.OfType<AtenInteger>().Single(p => p.Name == key).Value;
                var attributes = new AtenArguments(new AtenIntegers("input_sizes", Array.ConvertAll(saved[x].Shape, n => (long)n)),
                    new AtenInteger("dim", Parameter("dimension")), new AtenInteger("size", Parameter("size")),
                    new AtenInteger("step", Parameter("step")));
                Accumulate(x, Append(new(FxOp.Aten, g, Call: new("unfold_backward", "", [g], attributes))), x);
                continue;
            }
            if (step.Op == FxOp.Aten && Diagonal(step.Call))
            {
                var call = step.Call!;
                long[] sourceShape = Array.ConvertAll(saved[x].Shape, n => (long)n);
                if (call.Name == "trace")
                {
                    var args = new AtenArguments(new AtenIntegers("sizes", sourceShape));
                    Accumulate(x, Append(new(FxOp.Aten, g, Call: new("trace_backward", "", [g], args))), x);
                    continue;
                }
                long Parameter(string name, long fallback) =>
                    call.Arguments.Values.OfType<AtenInteger>().SingleOrDefault(p => p.Name == name)?.Value ?? fallback;
                var offset = new AtenInteger("offset", Parameter(call.Name == "diag" ? "diagonal" : "offset", 0));
                var first = new AtenInteger("dim1", Parameter("dim1", call.Name == "diag_embed" ? -2 : 0));
                var second = new AtenInteger("dim2", Parameter("dim2", call.Name == "diag_embed" ? -1 : 1));
                if (call.Name == "diagonal_copy" || call.Name == "diag" && sourceShape.Length == 2)
                {
                    var args = new AtenArguments(new AtenIntegers("input_sizes", sourceShape), offset, first, second);
                    Accumulate(x, Append(new(FxOp.Aten, g, Call: new("diagonal_backward", "", [g], args))), x);
                    continue;
                }
                var axes = new AtenArguments(offset, first, second);
                int line = Append(new(FxOp.Aten, g, Call: new("diagonal_copy", "", [g], axes)));
                if (call.Name == "diagonal_scatter")
                {
                    // Replacement discards the original diagonal. Use true zeros even
                    // for a non-finite cotangent, and keep the gradient for src separate.
                    int zero = Append(new(FxOp.Aten, line, Call: new("zeros_like", "", [line], new())));
                    int rest = Append(new(FxOp.Aten, g, Call: new("diagonal_scatter", "", [g, zero], axes)));
                    Accumulate(x, rest, x);
                    Accumulate(call.Slots[1], line, call.Slots[1]);
                }
                else Accumulate(x, line, x);
                continue;
            }
            if (step.Op == FxOp.Aten && BinaryLoss(step.Call))
            {
                var call = step.Call!;
                int target = call.Slots[1];
                var mode = call.Arguments.Values.OfType<AtenInteger>().SingleOrDefault(a => a.Name == "reduction")
                    ?? new AtenInteger("reduction", 1);
                if (call.Name == "soft_margin_loss")
                {
                    int prediction = Append(new(FxOp.Aten, g,
                        Call: new("soft_margin_loss_backward", "", [g, x, target], new(mode))));
                    Accumulate(x, prediction, x);
                    continue;
                }
                int upstream = mode.Value == 1
                    ? Op(FxOp.Divide, g, scalar: saved[x].Data.Length / sizeof(float)) : g;
                int residual = Op(FxOp.Subtract, Op(FxOp.Sigmoid, x), target);
                Accumulate(x, Op(FxOp.Multiply, residual, upstream), x);
                Accumulate(target, Op(FxOp.Multiply, Op(FxOp.Neg, x), upstream), target);
                continue;
            }
            if (step.Op == FxOp.Aten && Regression(step.Call))
            {
                var call = step.Call!;
                int target = call.Slots[1];
                var arguments = call.Arguments.Values;
                var mode = arguments.OfType<AtenInteger>().SingleOrDefault(a => a.Name == "reduction")
                    ?? new AtenInteger("reduction", 1);
                int derivative;
                if (call.Name == "l1_loss")
                {
                    int slope = Op(FxOp.Sign, Op(FxOp.Subtract, x, target));
                    if (mode.Value == 1) slope = Op(FxOp.Divide, slope, scalar: saved[x].Data.Length / sizeof(float));
                    derivative = Op(FxOp.Multiply, slope, g);
                }
                else
                {
                    string key = call.Name == "huber_loss" ? "delta" : "beta";
                    var width = Array.Find(arguments, a => a.Name == key) ?? new AtenNumber(key, 1);
                    AtenArguments settings = call.Name == "mse_loss" ? new(mode) : new(mode, width);
                    derivative = Append(new(FxOp.Aten, g,
                        Call: new(call.Name + "_backward", "", [g, x, target], settings)));
                }
                // Shape binding has already excluded broadcasting. The two
                // derivatives have the sample shape, including for a scalar loss.
                Accumulate(x, derivative, x);
                Accumulate(target, Op(FxOp.Neg, derivative), target);
                continue;
            }
            int dx = step.Op switch
            {
                FxOp.Add or FxOp.Subtract => g,
                FxOp.Neg => Op(FxOp.Neg, g),
                FxOp.Aten when step.Call?.Name is "abs" or "absolute" => Op(FxOp.Multiply, g, Op(FxOp.Sign, x)),
                FxOp.Abs => Op(FxOp.Multiply, g, Op(FxOp.Sign, x)),
                FxOp.Sin => Op(FxOp.Multiply, g, Op(FxOp.Cos, x)),
                FxOp.Cos => Op(FxOp.Multiply, g, Op(FxOp.Neg, Op(FxOp.Sin, x))),
                FxOp.Square => Op(FxOp.Multiply, g, Op(FxOp.Multiply, x, scalar: 2)),
                FxOp.Multiply => Op(FxOp.Multiply, g, step.Other, step.Scalar),
                FxOp.Sum => Op(FxOp.Multiply, g, units[x]),
                FxOp.Mean => Op(FxOp.Multiply, Op(FxOp.Divide, g, scalar: saved[x].Data.Length / 4), units[x]),
                FxOp.Tanh or FxOp.Sigmoid or FxOp.Relu or FxOp.Aten =>
                    Append(FxActivationGradient.Create(step, g, result)),
                FxOp.Exp => Op(FxOp.Multiply, g, result),
                FxOp.Log => Op(FxOp.Divide, g, x),
                FxOp.Divide => Op(FxOp.Divide, g, step.Other, step.Scalar),
                FxOp.Power when step.Scalar == 0 => Op(FxOp.Multiply, g, scalar: 0),
                FxOp.Power when step.Scalar is float p => Op(FxOp.Multiply, Op(FxOp.Multiply, g, scalar: p),
                    Op(FxOp.Power, x, scalar: p - 1)),
                FxOp.Power => Op(FxOp.Multiply, Op(FxOp.Multiply, g, step.Other),
                    Op(FxOp.Power, x, Op(FxOp.Subtract, step.Other!.Value, scalar: 1))),
                FxOp.Transpose2D => Op(FxOp.Multiply, Op(FxOp.Transpose2D, g), scalar: 1),
                FxOp.Softmax => Softmax(g, result, step.Scalar!.Value),
                FxOp.LogSoftmax => Op(FxOp.Subtract, g, Op(FxOp.Multiply, Op(FxOp.Exp, result),
                    Op(FxOp.SumAxisKeep, g, scalar: step.Scalar))),
                FxOp.Sqrt => Op(FxOp.Divide, g, Op(FxOp.Multiply, result, scalar: 2)),
                FxOp.Reciprocal => Op(FxOp.Multiply, g, Op(FxOp.Neg, Op(FxOp.Square, result))),
                FxOp.Tan => Op(FxOp.Multiply, g, PlusOne(Op(FxOp.Square, result))),
                FxOp.Sinh => Op(FxOp.Multiply, g, Op(FxOp.Cosh, x)),
                FxOp.Cosh => Op(FxOp.Multiply, g, Op(FxOp.Sinh, x)),
                FxOp.Asin => Op(FxOp.Divide, g, Op(FxOp.Sqrt, Complement(Op(FxOp.Square, x)))),
                FxOp.Acos => Op(FxOp.Divide, Op(FxOp.Neg, g), Op(FxOp.Sqrt, Complement(Op(FxOp.Square, x)))),
                FxOp.Atan => Op(FxOp.Divide, g, PlusOne(Op(FxOp.Square, x))),
                FxOp.Asinh => Op(FxOp.Divide, g, Op(FxOp.Sqrt, PlusOne(Op(FxOp.Square, x)))),
                FxOp.Acosh => Op(FxOp.Divide, g, Op(FxOp.Sqrt, Op(FxOp.Subtract, Op(FxOp.Square, x), scalar: 1))),
                FxOp.Atanh => Op(FxOp.Divide, g, Complement(Op(FxOp.Square, x))),
                FxOp.Erf => Op(FxOp.Multiply, Op(FxOp.Multiply, g, scalar: 2 / MathF.Sqrt(MathF.PI)),
                    Op(FxOp.Exp, Op(FxOp.Neg, Op(FxOp.Square, x)))),
                _ => throw new NotSupportedException("Missing FX derivative.")
            };
            Accumulate(x, dx, step.Op is FxOp.Sum or FxOp.Mean or FxOp.Transpose2D || step.Call?.Name == "glu" ? x : result);
            if (step.Other is int y)
                Accumulate(y, step.Op switch
                {
                    FxOp.Multiply => Op(FxOp.Multiply, g, x),
                    FxOp.Add => g,
                    FxOp.Divide => Op(FxOp.Neg, Op(FxOp.Multiply, dx, result)),
                    FxOp.Power => Op(FxOp.Multiply, Op(FxOp.Multiply, g, result), Op(FxOp.Log, x)),
                    FxOp.Subtract => Op(FxOp.Neg, g),
                    _ => throw new NotSupportedException("Missing binary derivative.")
                }, result);
        }
        var outputs = new List<int>(selected?.Count ?? (region.InputCount - fixedInputs.Count));
        var emitted = new HashSet<int>();
        // Trim the reverse graph to the requested leaves and retained intermediates. Repeated
        // backward calls accumulate inside the placement policy used by the original segment.
        int count = selected?.Count ?? region.InputCount;
        int nextPrevious = 0;
        for (int i = 0; i < count; ++i)
        {
            int target = selected?[i] ?? i;
            if (selected == null && fixedInputs.Contains(target)) continue;
            if ((uint)target >= gradients.Length || fixedInputs.Contains(target) || gradients[target] is not int slot)
                throw new NotSupportedException("Disconnected gradient.");
            if (accumulated != null && accumulated.ContainsKey(target))
                slot = Op(FxOp.Add, slot, previousStart + nextPrevious++);
            if (slot < data.Count || !emitted.Add(slot)) slot = Op(FxOp.Multiply, slot, scalar: 1);
            outputs.Add(slot);
        }
        return Compact(backwardId, data, steps, [.. outputs]);

        int Op(FxOp op, int x, int? other = null, float? scalar = null) =>
            Append(new(op, x, other, scalar));

        int Append(FxStep step)
        {
            int id = data.Count + steps.Count;
            steps.Add(step);
            return id;
        }

        int Softmax(int seed, int output, float axis)
        {
            int weighted = Op(FxOp.Multiply, seed, output);
            int dot = Op(FxOp.SumAxisKeep, weighted, scalar: axis);
            return Op(FxOp.Multiply, output, Op(FxOp.Subtract, seed, dot));
        }

        int PlusOne(int slot) => Op(FxOp.Add, slot, scalar: 1);

        int Complement(int slot) => Op(FxOp.Add, Op(FxOp.Neg, slot), scalar: 1);

        void Accumulate(int target, int gradient, int broadcast)
        {
            var input = saved[target].Shape;
            var result = saved[broadcast].Shape;
            int extra = result.Length - input.Length;
            if (extra < 0) throw new InvalidDataException("Incompatible gradient rank.");
            for (int i = 0; i < extra; i++) gradient = Op(FxOp.SumAxis, gradient, scalar: 0);
            for (int i = 0; i < input.Length; i++)
                if (input[i] == 1 && result[extra + i] != 1)
                    gradient = Op(FxOp.SumAxisKeep, gradient, scalar: i);
            gradients[target] = gradients[target] is int previous ? Op(FxOp.Add, previous, gradient) : gradient;
        }
    }

    private static bool Lookup(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 2,
            Name: "embedding" or "index_select" or "gather" or "take_along_dim" };

    private static (long Axis, long Padding, bool Scale) LookupParameters(FxAtenCall call)
    {
        var args = call.Arguments.Values;
        return (args.OfType<AtenInteger>().SingleOrDefault(a => a.Name == "dim")?.Value ?? 0,
            args.OfType<AtenInteger>().SingleOrDefault(a => a.Name == "padding_idx")?.Value ?? -1,
            args.Any(a => a is AtenFlag { Name: "scale_grad_by_freq", Value: true }));
    }

    private static bool Average(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1, Name:
            "avg_pool2d" or "avg_pool3d" or "adaptive_avg_pool2d" or "adaptive_avg_pool3d" or
            "_adaptive_avg_pool2d" or "_adaptive_avg_pool3d" };

    private static FxAtenCall AverageBackward(FxAtenCall call, int gradient, int input)
    {
        int rank = call.Name[^2] - '0';
        int[] slots = [gradient, input];
        if (call.Name.Contains("adaptive", StringComparison.Ordinal))
            return new($"_adaptive_avg_pool{rank}d_backward", "", slots, new());
        var attributes = call.Arguments.Values;
        long[] kernel = Spatial("kernel_size", []);
        var args = new AtenArguments(new AtenIntegers("kernel_size", kernel),
            new AtenIntegers("stride", Spatial("stride", kernel)), new AtenIntegers("padding", Spatial("padding", new long[rank])),
            new AtenFlag("ceil_mode", false), new AtenFlag("count_include_pad",
                !attributes.Any(a => a is AtenFlag { Name: "count_include_pad", Value: false })),
            new AtenNone("divisor_override"));
        return new(call.Name + "_backward", "", slots, args);

        long[] Spatial(string name, long[] fallback)
        {
            long[]? sizes = attributes.OfType<AtenIntegers>().SingleOrDefault(v => v.Name == name)?.Values;
            return sizes switch
            {
                null or [] => fallback,
                [long value] => Enumerable.Repeat(value, rank).ToArray(),
                _ => sizes
            };
        }
    }

    private static bool Interpolation(FxAtenCall? call) =>
        call is { Overload: "" or "vec", Output: 0, Map: null, Slots.Length: 1, Name:
            "upsample_nearest1d" or "upsample_nearest2d" or "upsample_nearest3d" or
            "_upsample_nearest_exact1d" or "_upsample_nearest_exact2d" or "_upsample_nearest_exact3d" or
            "upsample_linear1d" or "upsample_bilinear2d" or "upsample_trilinear3d" or
            "upsample_bicubic2d" or "_upsample_bicubic2d_aa" or "_upsample_bilinear2d_aa" };

    private static bool Masked(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1, Name: "_safe_softmax" } or
            { Overload: "", Output: 0, Map: null, Slots.Length: 2, Name: "_masked_softmax" };

    private static bool Border(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1, Name:
            "reflection_pad1d" or "reflection_pad2d" or "reflection_pad3d" or
            "replication_pad1d" or "replication_pad2d" or "replication_pad3d" } ||
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1, Name: "pad" } &&
        call.Arguments.Values.Any(a => a is AtenText { Name: "mode", Value: "reflect" or "replicate" });

    private static bool Classification(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 2,
            Name: "nll_loss" or "nll_loss_nd" or "nll_loss2d" or "cross_entropy_loss" } &&
        !call.Arguments.Values.Any(a => a is AtenInteger { Name: "reduction", Value: not 1 });

    private static bool Arrangement(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1, Name: "roll" or "rot90" } or
            { Overload: "", Output: 0, Map: null, Slots.Length: > 0, Name: "stack" or "pad_sequence" };

    private static bool Columns(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1, Name: "im2col" or "col2im" };

    private static bool Window(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1, Name: "unfold_copy" };

    private static bool Diagonal(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1, Name:
            "diag" or "diagonal_copy" or "diag_embed" or "trace" } or
            { Overload: "", Output: 0, Map: null, Slots.Length: 2, Name: "diagonal_scatter" };

    private static bool BinaryLoss(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 2,
            Name: "soft_margin_loss" or "binary_cross_entropy_with_logits" };

    private static bool Regression(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 2, Name:
            "l1_loss" or "mse_loss" or "huber_loss" or "smooth_l1_loss" };

    // Saved activations belong to autograd. Only the exact dependency closure of
    // the requested derivatives may leave the interpreter for a backward call.
    private static (FxRegion Region, FxTensor[] Inputs) Compact(int id, List<FxTensor> data,
        List<FxStep> steps, int[] outputs)
    {
        var live = new bool[data.Count + steps.Count];
        foreach (int slot in outputs) live[slot] = true;
        for (int i = steps.Count - 1; i >= 0; --i)
        {
            if (!live[data.Count + i]) continue;
            live[steps[i].Input] = true;
            if (steps[i].Other is int other) live[other] = true;
            if (steps[i].Call is { } call)
                foreach (int slot in call.Slots) live[slot] = true;
        }

        var slots = new int[live.Length];
        var inputs = new List<FxTensor>(data.Count);
        for (int i = 0; i < data.Count; ++i)
        {
            if (!live[i]) continue;
            slots[i] = inputs.Count;
            inputs.Add(data[i]);
        }
        var required = new List<FxStep>(steps.Count);
        for (int i = 0; i < steps.Count; ++i)
        {
            if (!live[data.Count + i]) continue;
            slots[data.Count + i] = inputs.Count + required.Count;
            var step = steps[i];
            required.Add(step with
            {
                Input = slots[step.Input],
                Other = step.Other is int y ? slots[y] : null,
                Call = step.Call is { } call ? call with { Slots = Array.ConvertAll(call.Slots, slot => slots[slot]) } : null
            });
        }
        for (int i = 0; i < outputs.Length; ++i) outputs[i] = slots[outputs[i]];
        if (!TensorRegion.ValidSize(inputs.Count, required.Count, outputs.Length))
            throw new NotSupportedException("The backward graph exceeds one region.");
        return (new(id, inputs.Count, required, outputs), inputs.ToArray());
    }
}

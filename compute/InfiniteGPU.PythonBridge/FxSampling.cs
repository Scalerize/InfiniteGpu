using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

/// <summary>Reserve one additional typed input per random node. The extra slots are never
/// exposed to the model. The replayable program consumes these words exactly once.</summary>
internal static class FxSampling
{
    internal static bool IsDraw(FxStep step) => step.Call is { } call && (AtenOperations.IsSample(call.Resolve()) ||
        call.Output == 0 && (call.Name == AtenOperations.FusedDropout || AtenOperations.DrawsSlopes(call.Name,call.Arguments)));

    internal static (FxRegion Region, FxTensor[] Inputs) Reserve(FxRegion source, FxTensor[] inputs,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int count = source.Steps.Count(IsDraw);
        int start = source.InputCount;
        int total = checked(start + count);
        if (count < 1 || inputs.Length != start || !FxRegion.ValidSize(total, source.Steps.Count, source.Outputs.Count))
            throw new InvalidDataException("Invalid distribution reservation.");

        var reserved = new FxTensor[total];
        int remaining = FxTensor.MaximumBytes;
        for (int i = 0; i < start; i++)
        {
            inputs[i].Validate();
            if ((remaining -= inputs[i].Data.Length) < 0) throw TooLarge();
            reserved[i] = inputs[i];
        }
        var steps = new FxStep[source.Steps.Count];
        int next = start;
        for (int i = 0; i < steps.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var step = source.Steps[i];
            step.Validate(start + i);
            var call = step.Call;
            if (IsDraw(step))
            {
                var shape = SampleShape(source, inputs, call!, i);
                var word = call!.Name == AtenOperations.FusedDropout ? FxElementType.UInt8 :
                    AtenOperations.UsesWideSamples(call.Resolve()) || AtenOperations.IsRandomActivation(call.Name)
                    ? FxElementType.Int64 : FxElementType.Int32;
                int bytes = FxTensor.ByteCount(word, shape);
                if ((remaining -= bytes) < 0) throw TooLarge();
                reserved[next++] = new(word, shape, new byte[bytes]);
            }
            steps[i] = step with
            {
                Input = Remap(step.Input),
                Other = step.Other is int slot ? Remap(slot) : null,
                Call = call == null ? null : call with { Slots = Array.ConvertAll(call.Slots, Remap) }
            };
        }
        return (source with { InputCount = total, Steps = steps, Outputs = source.Outputs.Select(Remap).ToArray() }, reserved);

        int Remap(int slot) => slot < start ? slot : checked(slot + count);
        static InvalidDataException TooLarge() => new("Random word inputs exceed the transfer allowance.");
    }

    private static int[] SampleShape(FxRegion region, FxTensor[] inputs, FxAtenCall call, int index)
    {
        if (call.Name == "randperm")
        {
            if (call.Arguments.Values.FirstOrDefault(a => a.Name == "n") is not
                AtenInteger { Value: > 0 and <= SampleTransform.MaximumPermutation } n)
                throw new NotSupportedException("A short, fixed permutation length is required.");
            return [(int)n.Value];
        }
        if (call.Arguments.Values.FirstOrDefault(a => a.Name == "size") is AtenIntegers shape)
            return Array.ConvertAll(shape.Values, CheckedDimension);
        if (call.Slots.Length == 0) throw new InvalidDataException("Missing draw shape.");
        int slot = call.Slots[0];
        if (slot >= inputs.Length && slot - inputs.Length < index &&
            region.Steps[slot - inputs.Length].Call is { Name: "clone", Overload: "", Slots: [var original] })
            slot = original;
        if ((uint)slot >= inputs.Length)
            throw new NotSupportedException("Random tensor templates must have a checked external layout.");
        if (AtenOperations.IsAdaptiveDraw(call.Name))
        {
            var template = inputs[slot];
            if (template.Type != FxElementType.Float32) throw new NotSupportedException("Expected FP32 draw parameters.");
            if (call.Name == "multinomial")
            {
                if (template.Shape.Length is not (1 or 2) ||
                    call.Arguments.Values.FirstOrDefault(e => e.Name == "num_samples") is not
                        AtenInteger { Value: >= 2 and <= 4096 } samples)
                    throw new NotSupportedException("Expected a bounded sample count with replacement.");
                return template.Shape.Length == 1 ? [(int)samples.Value] : [template.Shape[0],(int)samples.Value];
            }
            return [DrawReservation.Words(AtenOperations.AdaptiveLaw(call.Name),template.Data.Length / sizeof(float))];
        }
        return [.. inputs[slot].Shape];

        static int CheckedDimension(long extent) => extent is > 0 and <= int.MaxValue ? (int)extent :
            throw new InvalidDataException("Invalid random tensor dimension.");
    }

    // Reject a forged frame that uses a reserved word input as an ordinary operand
    // or attempts to return the payload instead of the transformation.
    internal static int FirstWord(FxRegion region)
    {
        int count = region.Steps.Count(IsDraw);
        if (count == 0) return region.InputCount;
        int first = region.InputCount - count;
        if (first < 0 || region.Outputs.Any(Reserved) || region.Steps.Any(step => Reserved(step.Input) ||
            step.Other is int right && Reserved(right) || step.Call?.Slots?.Any(Reserved) == true))
            throw new InvalidDataException("A random word port cannot alias a model argument.");
        return first;

        bool Reserved(int index) => index >= first && index < region.InputCount;
    }

    [SupportedOSPlatform("windows")]
    internal static IReadOnlyList<FxTensor> Execute(nint torch, FxRegion source, FxTensor[] inputs,
        IFxExecutor executor, CancellationToken token, DropoutStream? dropout = null)
    {
        var request = Reserve(source, inputs, token);
        var binding = FxBinding.ForExecution(request.Region, request.Inputs, FxBinding.DesktopRegionBytes, false, token);
        // Validate parameter values before reserving any words. Only transport
        // the residues required by the pinned CPU sampling law.
        var limits = new long[request.Inputs.Length - inputs.Length];
        var laws = new SampleLaw[limits.Length];
        var activeLanes = new int[limits.Length];
        var sources = new int[limits.Length];
        var probabilities = new int[limits.Length];
        Array.Fill(probabilities,-1);
        var keeps = new float[limits.Length];
        var draws = source.Steps.Where(IsDraw).Select(s => s.Call!).ToArray();
        int samples = 0;
        foreach (var step in binding.Program.Steps)
        {
            if (step.Operation is TensorSeries { Kind: OperationKind.MaskScale, Variant: true } &&
                step.Contract?.Schema?.Name == AtenOperations.FusedDropout)
            {
                if (dropout == null || samples >= limits.Length || draws[samples].Name != AtenOperations.FusedDropout ||
                    step.Inputs[^1] != inputs.Length + samples) throw new InvalidDataException("Missing dropout stream.");
                keeps[samples] = AtenOperations.Retention(draws[samples].Arguments);
                samples++;
                continue;
            }
            if (step.Operation is not SampleTransform op) continue;
            if (op.Law == SampleLaw.RandomSlope)
            {
                if (samples == 0 || laws[samples-1] != SampleLaw.RandomActivation ||
                    step.Inputs[^1] != inputs.Length + samples - 1) throw new InvalidDataException("Unexpected slope group.");
                continue;
            }
            if (samples >= limits.Length || step.Inputs[^1] != inputs.Length + samples)
                throw new InvalidDataException("A random word was discarded or reordered.");
            laws[samples] = op.Law;
            limits[samples++] = op.Wide ? SampleTransform.WideResolution :
                op.Law == SampleLaw.FloatInteger ? SampleTransform.Resolution + 1 : SampleTransform.Resolution;
            if (op.Law >= SampleLaw.Multinomial)
            {
                int originalInput = step.Inputs[0];
                int p = op.Law == SampleLaw.Binomial ? step.Inputs[1] : -1;
                if ((uint)originalInput >= inputs.Length || p >= inputs.Length)
                    throw new NotSupportedException("Expected prevalidated external parameters for adaptive draws.");
                var tensor = inputs[originalInput];
                DrawReservation.Validate(op.Law,MemoryMarshal.Cast<byte,float>(tensor.Data),
                    p < 0 ? default : MemoryMarshal.Cast<byte,float>(inputs[p].Data),
                    tensor.Shape.Length == 0 ? 1 : tensor.Shape[^1],token);
                sources[samples-1] = originalInput;
                probabilities[samples-1] = p;
                continue;
            }
            if (op.Law == SampleLaw.RandomActivation)
            {
                int x = step.Inputs[0];
                if ((uint)x >= inputs.Length) throw new InvalidDataException("Expected a dense activation.");
                var values = MemoryMarshal.Cast<byte,float>(inputs[x].Data);
                int lanes = 0;
                for (int i = 0; i < values.Length; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (values[i] <= 0) ++lanes;
                }
                activeLanes[samples-1] = lanes;
                continue;
            }
            if (op.Source is not (SampleInputs.Both or SampleInputs.Deviations or SampleInputs.LikeLimit or
                SampleInputs.LikeProbabilities or SampleInputs.Probabilities)) continue;
            int slot = step.Inputs[^2];
            if ((uint)slot >= inputs.Length)
                throw new NotSupportedException("Computed distribution parameters cannot be prevalidated.");
            if (op.Source == SampleInputs.LikeLimit)
            {
                long high = MemoryMarshal.Read<long>(inputs[slot].Data);
                if (high is < 1 or > SampleTransform.Resolution || !long.IsPow2(high))
                    throw new InvalidDataException("Invalid scalar integer upper bound.");
                continue;
            }
            var parameter = MemoryMarshal.Cast<byte, float>(inputs[slot].Data);
            for (int i = 0; i < parameter.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (!float.IsFinite(parameter[i]) || parameter[i] < 0 ||
                    op.Law == SampleLaw.Bernoulli && parameter[i] > 1)
                    throw new InvalidDataException("Invalid normal deviation or probability.");
            }
        }
        if (samples != limits.Length) throw new InvalidDataException("Missing distribution words.");
        using var lifetime = new Frame();
        var generator = lifetime.Attr(torch, "default_generator");
        var before = lifetime.Invoke(generator, "get_state");
        var trial = lifetime.Invoke(generator, "clone_state");
        var counter = keeps.Any(p => p > 0) ? dropout!.Snapshot(lifetime, generator) : null;
        for (int i = inputs.Length; i < request.Inputs.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            int j = i - inputs.Length;
            if (keeps[j] > 0)
            {
                counter!.Fill(keeps[j], request.Inputs[i].Data, token);
                continue;
            }
            if (laws[j] is SampleLaw.StandardGamma or SampleLaw.Dirichlet)
            {
                FillGamma(torch,trial,inputs[sources[j]].Data,request.Inputs[i].Data,laws[j] == SampleLaw.Dirichlet,token);
                continue;
            }
            if (laws[j] is SampleLaw.Poisson or SampleLaw.Binomial)
            {
                // A fixed-size preview bounds data-dependent consumption without
                // advancing the stream by the unused suffix of the reservation.
                using var previewFrame = new Frame();
                var preview = previewFrame.Invoke(trial,"clone_state");
                var raw = request.Inputs[i].Data;
                Fill(torch,preview,raw,limits[j]);
                var words = MemoryMarshal.Cast<byte,long>(raw);
                int used = DrawReservation.CountEvents(laws[j],MemoryMarshal.Cast<byte,float>(inputs[sources[j]].Data),
                    probabilities[j] < 0 ? default : MemoryMarshal.Cast<byte,float>(inputs[probabilities[j]].Data),
                    words,default,token);
                words[used..].Clear();
                if (used != 0) Fill(torch,trial,raw,limits[j],used);
                continue;
            }
            if (laws[j] == SampleLaw.RandomActivation)
            {
                // PyTorch draws for x <= 0 only, including either signed zero.
                if (activeLanes[j] != 0)
                    Fill(torch,trial,request.Inputs[i].Data,limits[j],activeLanes[j]);
                continue;
            }
            if (laws[j] is SampleLaw.LogNormal or SampleLaw.Permutation)
                FillSpecial(torch, trial, request.Inputs[i].Data, laws[j], token);
            else Fill(torch, trial, request.Inputs[i].Data, limits[j]);
        }
        var results = PyTorchSession.ExecuteBound(request.Region, request.Inputs, binding, executor, token);
        token.ThrowIfCancellationRequested();
        var current = lifetime.Invoke(generator, "get_state");
        if (PyObject_IsTrue(lifetime.Invoke(torch, "equal", before, current)) != 1)
            throw new InvalidDataException("Concurrent modification of the CPU random stream.");
        lifetime.Invoke(generator, "set_state", lifetime.Invoke(trial, "get_state"));
        if (counter != null) dropout!.Commit(counter);
        return results;
    }

    // A scalar normal uses the generator's cached second value. Never
    // replace this stream with a vectorized normal kernel.
    private static void FillGamma(nint torch, nint trial, byte[] parameter, byte[] destination,
        bool dirichlet, CancellationToken token)
    {
        using var lifetime = new Frame();
        nint dtype = lifetime.Attr(torch,"float64"), uniform = lifetime.Attr(torch,"rand"),
            normal = lifetime.Attr(torch,"randn");
        double Next(bool gaussian)
        {
            using var f = new Frame();
            var sample = f.CallNamed(gaussian ? normal : uniform,f.Tuple([]),("dtype",dtype),("generator",trial));
            double value = PyFloat_AsDouble(f.Invoke(sample,"item"));
            if (PyErr_Occurred() != 0) throw Frame.Failed();
            return value;
        }
        var concentration = MemoryMarshal.Cast<byte,float>(parameter);
        var proposals = MemoryMarshal.Cast<byte,double>(destination);
        Func<bool,double> next = Next;
        for (int i = 0; i < concentration.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            DrawReservation.ProposeGamma(concentration[i],dirichlet,proposals.Slice(i*3,3),next);
        }
    }

    // The pinned CPU stream uses the scalar double normal (with the cached
    // second sample) for log-normal, and a single 32-bit draw per Fisher-Yates
    // swap. Both are reserved on the trial generator only, after admission.
    private static void FillSpecial(nint torch, nint generator, byte[] destination, SampleLaw law, CancellationToken token)
    {
        using var lifetime = new Frame();
        var bytes = lifetime.Bytes(destination);
        bool logNormal = law == SampleLaw.LogNormal;
        var output = lifetime.CallNamed(lifetime.Attr(torch, "frombuffer"), bytes,
            ("dtype", lifetime.Attr(torch, logNormal ? "float64" : "int32")));
        int length = destination.Length / (logNormal ? sizeof(double) : sizeof(int));
        int stop = logNormal ? length : length - 1;
        for (int first = 0; first < stop;)
        {
            token.ThrowIfCancellationRequested();
            using var f = new Frame();
            // Below 16 the CPU normal kernel follows the scalar double path.
            int count = Math.Min(15, stop - first);
            int limit = logNormal ? 0 : PermutationBlock(length - first, out count);
            var slice = f.Invoke(output, "narrow", f.Integer(0), f.Integer(first), f.Integer(count));
            nint written = logNormal ?
                f.CallNamed(f.Attr(slice, "normal_"), f.Integer(0), ("generator", generator)) :
                f.CallNamed(f.Attr(torch, "randint"), f.Integer(limit), ("size", f.Tuple([f.Integer(count)])),
                    ("generator", generator), ("out", slice));
            if (written != slice) throw new InvalidDataException("Random words were not written in place.");
            first += count;
        }
        nint data = PyByteArray_AsString(bytes);
        if (PyByteArray_Size(bytes) != destination.Length || data == 0)
            throw new InvalidDataException("Invalid CPU word buffer.");
        Marshal.Copy(data, destination, 0, destination.Length);
        if (!logNormal)
        {
            var offsets = MemoryMarshal.Cast<byte, int>(destination);
            for (int i = 0; i < stop; ++i) offsets[i] %= length - i;
        }
    }

    // Group adjacent bounds into one randint call. Every divisor in the
    // block divides its LCM, preserving the original per-lane residue. Stay
    // below the integer backend's 2^28 switch to two-word draws.
    internal static int PermutationBlock(int remaining, out int count)
    {
        if (remaining is < 2 or > SampleTransform.MaximumPermutation)
            throw new ArgumentOutOfRangeException(nameof(remaining));
        int limit = 1;
        count = 0;
        for (int n = remaining; n >= 2; --n)
        {
            int a = limit, b = n;
            while (b != 0) (a,b) = (b, a % b);
            long next = (long)(limit / a) * n;
            if (next >= 1L << 28) break;
            limit = (int)next;
            ++count;
        }
        return limit;
    }

    // Float32 probabilities consume one 24-bit sample. Scalar Bernoulli,
    // geometric, exponential and Cauchy use 53-bit draws. The integer backend
    // consumes the same number of generator outputs for each range.
    private static void Fill(nint torch, nint generator, byte[] destination, long limit, int? active = null)
    {
        using var f = new Frame();
        var bytes = f.Bytes(destination);
        bool wide = limit == SampleTransform.WideResolution;
        var output = f.CallNamed(f.Attr(torch, "frombuffer"), bytes, ("dtype", f.Attr(torch, wide ? "int64" : "int32")));
        if (active is int lanes) output = f.Invoke(output,"narrow",f.Integer(0),f.Integer(0),f.Integer(lanes));
        var shape = f.Tuple([f.Integer(active ?? destination.Length / (wide ? sizeof(long) : sizeof(int)))]);
        var result = f.CallNamed(f.Attr(torch, "randint"), f.Own(PyLong_FromLongLong(limit)),
            ("size", shape), ("generator", generator), ("out", output));
        nint data = PyByteArray_AsString(bytes);
        if (result != output || PyByteArray_Size(bytes) != destination.Length || data == 0)
            throw new InvalidDataException("Invalid CPU word buffer.");
        Marshal.Copy(data, destination, 0, destination.Length);
    }
}

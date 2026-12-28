using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using MatrixRoutine = InfiniteGPU.Compute.Operators.MatrixRoutine;

internal static class PortableCatalogTests
{
    // Use the canonical fixtures and oracle for every declared calibration signature.
    // The local backend and the phone path each consume their own copy of the fixtures.
    private const long Ram = 512L << 20;
    private static readonly IRegionBackend Cpu = OrtRegionBackend.Cpu(1);

    // The test host owns the channel. The Android instrumentation supplies a real
    // bound service, while the desktop tests exercise the same wire in memory.
    internal static void Run(IKernelChannel channel, CancellationToken ct, Action<string> write,
        bool physical = false, Action<string>? progress = null, string comparison = "desktop/phone")
    {
        var runtime = OrtEnv.Instance();
        runtime.DisableTelemetryEvents();
        string version = runtime.GetVersionString();
        if (version is not (KernelRuntimeDto.DesktopVersion or KernelRuntimeDto.CpuVersion))
            throw new InvalidDataException("Unexpected ONNX Runtime for the parity test.");
        write($"Local CPU catalog · ONNX Runtime {version}");
        if (physical)
        {
            progress?.Invoke("ports");
            int port = 0;
            new PortableTensorTests(channel, ct, (call, result) =>
            {
                var graph = call.Region;
                string path = string.Join('+', graph.Steps.Select(step => step.Operation is MatrixRoutine matrix
                    ? matrix.Function.ToString() : step.Operation.Kind.ToString()));
                string inputs = string.Join(',', graph.Values.Take(graph.InputCount).Select(spec => spec.Type));
                string outputs = string.Join(',', graph.Outputs.Select(index => graph.Values[index].Type));
                using var signature = new Fingerprint(call.Model);
                signature.Inputs(call);
                signature.Outputs(graph, result);
                write($"PORT #{port++} {path} {inputs}->{outputs} {result.ObservedTarget.Provider} {signature.Finish()}");
            }).RunAsync().GetAwaiter().GetResult();
        }
        ImmutableArray<RegionMeasurement> Measure(IRegionBackend backend) =>
            RegionCalibration.Measure([new(backend, Ram)], new(Processor.Cpu, false), ct).Measurements;

        progress?.Invoke("reference");
        var baseline = Measure(Cpu);
        progress?.Invoke("channel");
        var probe = new Catalog(channel, physical, progress);
        var mobile = Measure(probe);
        if (mobile.Length == 0 || mobile.Length != baseline.Length || mobile.Length != probe.Rows.Count)
            throw new InvalidDataException("Calibration catalogs disagree.");

        int failed = 0, accepted = 0, calls = 0;
        var excluded = new Dictionary<string, int>();
        var providers = new Dictionary<string, int>();
        for (int i = 0; i < baseline.Length; i++)
        {
            var local = baseline[i];
            var result = mobile[i];
            var row = probe.Rows[i];
            if (local.Operation != result.Operation || local.DataType != result.DataType ||
                local.OutputType != result.OutputType || local.InputBytes != result.InputBytes ||
                local.OutputBytes != result.OutputBytes || local.Work != result.Work)
                throw new InvalidDataException("Calibration signature order changed.");
            string name = $"#{i} {local.Operation} {local.DataType}->{local.OutputType} {local.InputBytes}/{local.OutputBytes} B";
            if (row.Exclusion != null && !result.Supported && row.Calls == 0)
            {
                excluded[row.Exclusion] = 1 + excluded.GetValueOrDefault(row.Exclusion);
                write($"EXCLUDED {name} {row.Exclusion}");
                continue;
            }
            if (!local.Supported || !result.Supported || local.Target != result.Target || row.Calls != 4 ||
                physical && row.Fingerprints == null)
            {
                write($"FAIL {name} reference={local.Status} mobile={result.Status} at={row.Stage} passes={row.Calls} {row.Detail}");
                failed++;
                continue;
            }
            accepted++;
            calls += row.Calls;
            string provider = result.Target.Provider;
            providers[provider] = 1 + providers.GetValueOrDefault(provider);
            write($"OK {name} {provider} passes={row.Calls}");
            if (physical) write($"WIRE #{i} {row.Fingerprints}");
        }
        foreach (var (provider, count) in providers) write($"CPU {provider} {count} cases");
        foreach (var (why, count) in excluded) write($"LIMIT {why} {count} cases");
        if (failed != 0 || accepted == 0 || !providers.ContainsKey("ManagedCpu") || !providers.ContainsKey("CPUExecutionProvider"))
            throw new InvalidDataException($"Phone catalog failed for {failed} cases, {accepted} matched.");
        write($"PASS {comparison} CPU {accepted}/{baseline.Length} fixtures admitted, " +
            $"{calls} verified synthetic private-channel calls, {excluded.Values.Sum()} explicit exclusions.");
    }

    private sealed class Catalog(IKernelChannel channel, bool physical, Action<string>? progress) : IRegionBackend
    {
        public ExecutionTarget Target => Cpu.Target;
        public bool SupportsVariableOutputs => true;
        internal readonly List<Case> Rows = [];

        public IRegionBackend Bind(TensorRegion region)
        {
            if (Rows.Count % 100 == 0) progress?.Invoke($"case-{Rows.Count}");
            var row = new Case(region, channel, physical);
            Rows.Add(row);
            return row;
        }

        public ICompiledRegion Compile(TensorRegion region, CancellationToken ct) =>
            throw new InvalidOperationException("Bind each catalog fixture before executing.");
    }

    private sealed class Case(TensorRegion source, IKernelChannel channel, bool physical) : IRegionBackend
    {
        public ExecutionTarget Target { get; } = Cpu.Bind(source).Target;
        public bool SupportsVariableOutputs => true;
        internal string? Exclusion { get; } = Excluded(source);
        internal int Calls;
        internal string? Fingerprints;
        internal string Stage = "policy";
        internal string? Detail;

        internal bool Trace(Exception error)
        {
            var cause = error.GetBaseException();
            Detail = cause.GetType().Name + " " + string.Join(" > ", new StackTrace(cause, true).GetFrames()
                .Take(5).Select(f => $"{f.GetMethod()?.Name}:{f.GetFileLineNumber()}"));
            return false;
        }

        private static string? Excluded(TensorRegion region)
        {
            if (region.Values.Any(static spec => spec.Dimensions.Length > RegionProgramLimits.Rank)) return "rank";
            if (region.InputCount > PortableRegionGraph.MaximumPorts || region.Outputs.Length > PortableRegionGraph.MaximumPorts)
                return "ports";
            if (region.Steps.Length > WorkerEngineProfileDto.PortableSteps) return "steps";
            if (region.TensorBytes > WorkerEngineProfileDto.PortableTensorBytes) return "bytes";
            if (RegionWork.Estimate(region) > WorkerEngineProfileDto.PortableOperations) return "operations";
            return null;
        }

        public ICompiledRegion Compile(TensorRegion region, CancellationToken ct)
        {
            try { return Prepare(region, ct); }
            catch (Exception error) when (Trace(error)) { throw; }
        }

        private ICompiledRegion Prepare(TensorRegion region, CancellationToken ct)
        {
            if (Exclusion != null) throw new RegionUnavailableException(Target);
            if (!ReferenceEquals(region, source)) throw new InvalidDataException("Changed catalog fixture.");
            Stage = "encode";
            byte[] model = PortableRegionGraph.Compile(region, ct);
            Stage = "profile";
            if (PortableRegionGraph.Describe(region, model, ct).PortableProfile != WorkerEngineProfileDto.PortableRegionProfile)
                throw new InvalidDataException("Missing portable profile.");
            Stage = "decode";
            var restored = PortableRegionGraph.Read(model, ct);
            if (restored.Phase != region.Phase || restored.TensorBytes != region.TensorBytes ||
                restored.Values.Length != region.Values.Length ||
                !restored.Values.Zip(region.Values).All(pair => pair.First.Matches(pair.Second)))
                throw new InvalidDataException("Typed graph did not round-trip.");
            return new Transfer(this, model, restored, channel, physical);
        }
    }

    private sealed class Transfer(Case row, byte[] model, TensorRegion region,
        IKernelChannel channel, bool physical) : ICompiledRegion
    {
        private readonly Fingerprint? _witness = physical ? new(model) : null;
        public ExecutionTarget? ObservedTarget { get; private set; }

        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken ct)
            => RunWithDimensions(inputs, ct, out _);

        public ImmutableArray<byte[]> RunWithDimensions(IReadOnlyList<byte[]> inputs, CancellationToken ct,
            out ImmutableArray<ImmutableArray<long>> dimensions)
        {
            try
            {
                var result = Verify(inputs, ct);
                dimensions = result.OutputDimensions;
                return result.Tensors;
            }
            catch (Exception error) when (row.Trace(error)) { throw; }
        }

        private RegionResult Verify(IReadOnlyList<byte[]> inputs, CancellationToken ct)
        {
            ObservedTarget = null;
            var call = new KernelCall(model, region, [.. inputs], new(1, false, false), Ram, 256L << 20, region.TensorBytes);
            row.Stage = "input";
            call.Validate(ct);
            row.Stage = "private wire";
            _witness?.Inputs(call);
            var result = channel.ExecuteAsync(call, null, ct).GetAwaiter().GetResult();
            row.Stage = "placement";
            call.ValidateResult(result, ct);
            _witness?.Outputs(region, result);
            ObservedTarget = result.ObservedTarget;
            row.Calls++;
            row.Stage = "numeric oracle";
            return result;
        }

        public void Dispose()
        {
            if (_witness == null) return;
            using (_witness) row.Fingerprints = _witness.Finish();
        }
    }

    // Hash only synthetic data. Report shape/format agreement separately from
    // byte equality so rounding differences never replace the numerical oracle.
    private sealed class Fingerprint : IDisposable
    {
        private readonly IncrementalHash _layout = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly IncrementalHash _inputs = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly IncrementalHash _outputs = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        internal Fingerprint(byte[] model) => Append(_layout, model);

        internal void Inputs(KernelCall call)
        {
            for (int i = 0; i < call.Inputs.Length; i++)
            {
                Append(_layout, PortableRegionGraph.Header(call.Region.Values[i]));
                Append(_inputs, call.Inputs[i]);
            }
        }

        internal void Outputs(TensorRegion region, RegionResult result)
        {
            for (int i = 0; i < region.Outputs.Length; i++)
            {
                var spec = region.Values[region.Outputs[i]];
                Append(_layout, region.HasVariableOutputs
                    ? PortableRegionGraph.Header(spec, result.OutputDimensions[i].AsSpan())
                    : PortableRegionGraph.Header(spec));
                Append(_outputs, result.Tensors[i]);
            }
        }

        private static void Append(IncrementalHash hash, byte[] bytes)
        {
            Span<byte> size = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            hash.AppendData(size);
            hash.AppendData(bytes);
        }

        internal string Finish() => $"layout={Convert.ToHexString(_layout.GetHashAndReset())} " +
            $"inputs={Convert.ToHexString(_inputs.GetHashAndReset())} outputs={Convert.ToHexString(_outputs.GetHashAndReset())}";

        public void Dispose()
        {
            _layout.Dispose();
            _inputs.Dispose();
            _outputs.Dispose();
        }
    }
}

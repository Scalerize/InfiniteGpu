using System.Collections.Immutable;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Runtime.LiteRT.LiteNative;

namespace InfiniteGPU.Runtime.LiteRT;

/// <summary>Compiles locally generated graphs. Accelerator sessions require complete delegation to one kind of device.</summary>
public sealed class LiteRtRegionBackend : IRegionBackend
{
    private static readonly Lock Compilation = new();
    private readonly Func<bool> _allowed;
    private readonly int _hardware;
    private readonly string? _directory;

    public ExecutionTarget Target { get; }

    public LiteRtRegionBackend(Processor processor, Func<bool> allowed) : this(processor, allowed, null) { }

    internal LiteRtRegionBackend(Processor processor, Func<bool> allowed, string? nativeDirectory)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        _allowed = allowed;
        _directory = nativeDirectory;
        _hardware = processor switch
        {
            Processor.Cpu => 1,
            Processor.Gpu => 2,
            Processor.Npu => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(processor))
        };
        Target = new(processor, "LiteRT");
    }

    public ICompiledRegion Compile(TensorRegion region, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(region);
        Check(cancellation);
        if (!Environment.Is64BitProcess || region.InputCount > 128 || region.Outputs.Length > 128 ||
            region.TensorBytes > LiteModel.MaxTensorBytes || region.Steps.Length > 256)
            throw new RegionUnavailableException(Target);
        try
        {
            byte[] flatBuffer = LiteModel.Compile(region, cancellation);
            // The NPU compiler plug-ins do not support concurrent compilation.
            lock (Compilation)
            {
                Check(cancellation);
                var session = new Session(this, region);
                try
                {
                    session.Prepare(flatBuffer, cancellation);
                    return session;
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or NotSupportedException or LiteError)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new RegionUnavailableException(Target, ex);
        }
    }

    private void Check(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_allowed()) throw new RegionUnavailableException(Target);
    }

    private sealed class LiteError(int code, string method) : Exception($"LiteRT {method} failed ({code}).");
    private static void Verify(int status, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(status))] string method = "")
    {
        if (status != 0) throw new LiteError(status, method);
    }

    private sealed unsafe class Session(LiteRtRegionBackend owner, TensorRegion region) : ICompiledRegion
    {
        public ExecutionTarget? ObservedTarget => owner.Target;
        private readonly Lock _sync = new();
        private readonly nint[] _inputs = new nint[region.InputCount];
        private readonly nint[] _outputs = new nint[region.Outputs.Length];
        private nint _environment, _options, _model, _compiled, _directory;
        private GCHandle _bytes;
        private bool _disposed;

        internal void Prepare(byte[] model, CancellationToken ct)
        {
            EnvironmentOption* config = stackalloc EnvironmentOption[4];
            // Explicit registration mask. Never pick an accelerator through automatic CPU fallback.
            config[0] = new() { Tag = 24, Kind = 2, Value = owner._hardware };
            int count = 1;
            if (owner._directory is { } path)
            {
                _directory = Marshal.StringToCoTaskMemUTF8(path);
                config[count++] = new() { Tag = 22, Kind = 8, Value = _directory };
                if (owner.Target.Processor == Processor.Npu)
                {
                    config[count++] = new() { Tag = 0, Kind = 8, Value = _directory };
                    config[count++] = new() { Tag = 1, Kind = 8, Value = _directory };
                }
            }
            Verify(LiteRtCreateEnvironment(count, config, out _environment));
            _bytes = GCHandle.Alloc(model, GCHandleType.Pinned);
            Verify(LiteRtCreateModelFromBuffer(_environment, (byte*)_bytes.AddrOfPinnedObject(), (nuint)model.Length, out _model));
            Verify(LiteRtCreateOptions(out _options));
            Verify(LiteRtSetOptionsHardwareAccelerators(_options, owner._hardware));
            owner.Check(ct);
            Verify(LiteRtCreateCompiledModel(_environment, _model, _options, out _compiled));
            owner.Check(ct);
            if (owner.Target.Processor != Processor.Cpu && !HasPlacement())
                throw new RegionUnavailableException(owner.Target, reason: RegionOutcome.PlacementNotVerified);
            for (int i = 0; i < _inputs.Length; i++)
                PrepareBuffer(i, region.Values[i], true, out _inputs[i]);
            for (int i = 0; i < _outputs.Length; i++)
                PrepareBuffer(i, region.Values[region.Outputs[i]], false, out _outputs[i]);
        }

        private bool HasPlacement()
        {
            Verify(LiteRtCompiledModelIsNonCpuFullyAccelerated(_compiled, out byte fully));
            if (fully != 1) return false;
            Verify(LiteRtCompiledModelGetDelegationMetrics(_compiled, out nint metrics));
            Verify(LiteRtGetDelegationMetricsTotalNodeCount(metrics, out int total));
            Verify(LiteRtGetNumDelegationMetricsAccelerators(metrics, out nuint count));
            if (total < 1 || count is 0 or > 32) return false;
            long actual = 0;
            for (nuint i = 0; i < count; i++)
            {
                Verify(LiteRtGetDelegationMetricsAccelerator(metrics, i, out nint accelerator));
                Verify(LiteRtGetAcceleratorDelegationMetricsDelegatedNodeCount(accelerator, out int nodes));
                if (nodes == 0) continue;
                Verify(LiteRtGetAcceleratorDelegationMetricsHardwareType(accelerator, out int type));
                if (type != owner._hardware || nodes < 0) return false;
                actual += nodes;
            }
            return actual == total;
        }

        private void PrepareBuffer(int index, TensorSpec spec, bool input, out nint buffer)
        {
            nint requirements;
            Verify(input ? LiteRtGetCompiledModelInputBufferRequirements(_compiled, 0, (nuint)index, out requirements)
                : LiteRtGetCompiledModelOutputBufferRequirements(_compiled, 0, (nuint)index, out requirements));
            RankedType type = new()
            {
                Element = spec.Type switch { ScalarType.Float32 => 1, ScalarType.Bool => 6, _ => throw new NotSupportedException() },
                RankAndFlags = (uint)spec.Dimensions.Length
            };
            for (int i = 0; i < spec.Dimensions.Length; i++) type.Dimensions[i] = checked((int)spec.Dimensions[i]);
            Verify(LiteRtCreateManagedTensorBufferFromRequirements(_environment, &type, requirements, out buffer));
            Verify(LiteRtGetTensorBufferPackedSize(buffer, out nuint size));
            if (size != (nuint)spec.Bytes) throw new NotSupportedException("Non-canonical tensor buffer size.");
        }

        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken cancellation)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                owner.Check(cancellation);
                if (inputs.Count != _inputs.Length) throw new InvalidDataException("Incorrect input count.");
                for (int i = 0; i < _inputs.Length; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var input = inputs[i];
                    if (input.Length != region.Values[i].Bytes) throw new InvalidDataException("Incorrect tensor size.");
                    Transfer(_inputs[i], input, true);
                }
                owner.Check(cancellation);
                fixed (nint* source = _inputs, destination = _outputs)
                    Verify(LiteRtRunCompiledModel(_compiled, 0, (nuint)_inputs.Length, source, (nuint)_outputs.Length, destination));
                cancellation.ThrowIfCancellationRequested();
                var result = ImmutableArray.CreateBuilder<byte[]>(_outputs.Length);
                for (int i = 0; i < _outputs.Length; i++)
                {
                    byte[] bytes = GC.AllocateUninitializedArray<byte>(region.Values[region.Outputs[i]].Bytes);
                    Transfer(_outputs[i], bytes, false);
                    result.Add(bytes);
                }
                return result.MoveToImmutable();
            }
        }

        private static void Transfer(nint buffer, byte[] bytes, bool write)
        {
            Verify(LiteRtLockTensorBuffer(buffer, out var address, write ? 1 : 0));
            try
            {
                if (address == 0) throw new InvalidDataException("Missing LiteRT mapping.");
                var data = new Span<byte>((void*)address, bytes.Length);
                if (write) bytes.AsSpan().CopyTo(data);
                else data.CopyTo(bytes);
            }
            finally { Verify(LiteRtUnlockTensorBuffer(buffer)); }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var buffer in _outputs) if (buffer != 0) LiteRtDestroyTensorBuffer(buffer);
                foreach (var buffer in _inputs) if (buffer != 0) LiteRtDestroyTensorBuffer(buffer);
                if (_compiled != 0) LiteRtDestroyCompiledModel(_compiled);
                if (_options != 0) LiteRtDestroyOptions(_options);
                if (_model != 0) LiteRtDestroyModel(_model);
                if (_bytes.IsAllocated) _bytes.Free();
                if (_environment != 0) LiteRtDestroyEnvironment(_environment);
                if (_directory != 0) Marshal.FreeCoTaskMem(_directory);
            }
        }
    }
}

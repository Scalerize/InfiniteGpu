using System.Collections.Immutable;
using InfiniteGPU.Mobile.Diagnostics.Vulkan;
using InfiniteGPU.Runtime;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Rank-two FP32 matrix product with optional bias and ReLU, in a single verified dispatch.</summary>
internal sealed class VulkanMatrixBackend(string renderer, Func<bool> allowed, TensorRegion? probe = null) : IRegionBackend
{
    public ExecutionTarget Target => new(Processor.Gpu, "Vulkan");

    private MatrixLayout? Layout { get; init; }

    internal static VulkanMatrixBackend? ForProbe(string renderer, Func<bool> allowed, TensorRegion region) =>
        MatrixLayout.Match(region) is { } layout
            ? new VulkanMatrixBackend(renderer, allowed, region) { Layout = layout }
            : null;

    public ICompiledRegion Compile(TensorRegion region, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // A training diagnostic may only compile the exact region given by the
        // phone's local qualifier. The ordinary factory still supports inference only.
        if (!allowed() || string.IsNullOrWhiteSpace(renderer) ||
            region.Phase != RegionPhase.Inference && !ReferenceEquals(region, probe))
            throw new RegionUnavailableException(Target);
        try
        {
            var layout = ReferenceEquals(region, probe) && Layout is { } current ? current : MatrixLayout.Read(region);
            return new Compiled(layout, renderer, allowed, ct);
        }
        catch (Exception ex) when (ex is VulkanProbeException or TimeoutException or NotSupportedException or
            DllNotFoundException or EntryPointNotFoundException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            throw new RegionUnavailableException(Target, ex);
        }
    }

    /// <summary>The native thread owns the mapping, pipeline and fence until the last dispatch completes.
    /// No driver pointer escapes that thread, even when the caller cancels an in-flight invocation.</summary>
    private sealed class Compiled : ICompiledRegion
    {
        public ExecutionTarget? ObservedTarget => new ExecutionTarget(Processor.Gpu, "Vulkan");

        private sealed record Product(byte[] Left, byte[] Right)
        {
            internal readonly TaskCompletionSource<byte[]> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly object _gate = new();
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MatrixLayout _layout;
        private readonly VulkanProgram<bool> _program;
        private readonly Task _driver;
        private readonly Func<bool> _allowed;
        private Product? _active;
        private volatile bool _stopped;

        internal Compiled(MatrixLayout layout, string renderer, Func<bool> allowed, CancellationToken ct)
        {
            _layout = layout;
            _allowed = allowed;
            _program = new(layout.Code(), layout.LeftBytes, layout.RightBytes + layout.BiasBytes, layout.OutputBytes,
                (uint)(layout.Columns + 7) / 8, (uint)(layout.Rows + 7) / 8, kernel => Process(kernel, renderer));
            _driver = VulkanProbe.RunProgramAsync(_program, GpuProbeBudget.AllocationLimit, CanRun);
            _ = _driver.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            try { Wait(_ready.Task, ct); }
            catch { Stop(); throw; }
        }

        private bool CanRun() => !_stopped && _allowed();

        private bool Process(VulkanKernel kernel, string renderer)
        {
            if (kernel.Renderer != renderer || !CanRun()) throw new VulkanProbeException("GPU unavailable.");
            _ready.TrySetResult();
            while (CanRun())
            {
                Product product;
                lock (_gate)
                {
                    if (_active == null && !_stopped) Monitor.Wait(_gate, TimeSpan.FromSeconds(3));
                    if (_active == null || _stopped) break;
                    product = _active;
                }
                var bytes = kernel.Invoke(product.Left, product.Right);
                lock (_gate) _active = null;
                product.Completion.TrySetResult(bytes);
            }
            return true;
        }

        private void Wait(Task completion, CancellationToken ct)
        {
            Task.WhenAny(completion, _driver).WaitAsync(TimeSpan.FromSeconds(7), ct).GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            if (completion.IsCompletedSuccessfully && CanRun()) return;
            if (_driver.IsCompleted) _driver.GetAwaiter().GetResult();
            throw new VulkanProbeException("GPU execution interrupted.");
        }

        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (inputs.Count != _layout.InputCount || inputs[_layout.Left].Length != _layout.LeftBytes ||
                inputs[_layout.Right].Length != _layout.RightBytes ||
                _layout.Bias >= 0 && inputs[_layout.Bias].Length != _layout.BiasBytes)
                throw new InvalidDataException("Incorrect matrix size.");
            Product product;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopped, this);
                if (_active != null || _driver.IsCompleted || !_allowed()) throw new InvalidDataException("GPU unavailable.");
                // The caller can reuse all inputs immediately on cancellation. Keep private copies
                // and pack the optional bias after B, with no intermediate product readback.
                var left = (byte[])inputs[_layout.Left].Clone();
                byte[] right;
                if (_layout.Bias < 0)
                    right = _layout.Left == _layout.Right ? left : (byte[])inputs[_layout.Right].Clone();
                else
                {
                    right = GC.AllocateUninitializedArray<byte>(_program.RightBytes);
                    inputs[_layout.Right].CopyTo(right, 0);
                    inputs[_layout.Bias].CopyTo(right, _layout.RightBytes);
                }
                _active = product = new(left, right);
                Monitor.Pulse(_gate);
            }
            try
            {
                Wait(product.Completion.Task, ct);
                return [product.Completion.Task.Result];
            }
            catch (Exception ex) when (ex is VulkanProbeException or TimeoutException)
            {
                Stop();
                throw new InvalidDataException("Vulkan matrix execution failed.", ex);
            }
            catch { Stop(); throw; }
        }

        private void Stop()
        {
            lock (_gate)
            {
                _stopped = true;
                Monitor.Pulse(_gate);
            }
        }

        public void Dispose()
        {
            Stop();
            // The driver worker keeps ownership until queue idle or device loss, including after this deadline.
            try { _driver.Wait(TimeSpan.FromMilliseconds(300)); }
            catch (AggregateException) { /* Observed by Wait on failure. */ }
        }
    }
}

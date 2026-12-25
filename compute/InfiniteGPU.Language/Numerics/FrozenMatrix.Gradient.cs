using System.Diagnostics;
using System.Runtime.ExceptionServices;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

internal readonly partial struct FrozenMatrix
{
    // One stage serializes its calls. The backward pass can be a later request with a different token.
    internal sealed class GradientStep
    {
        internal CancellationToken Cancellation { get; set; }
        private ExceptionDispatchInfo? _fault;
        internal bool Failed => Volatile.Read(ref _fault) != null;
        internal void Fail(Exception error) =>
            Interlocked.CompareExchange(ref _fault, ExceptionDispatchInfo.Capture(error), null);
        internal void Check() => Volatile.Read(ref _fault)?.Throw();
        internal void Reset()
        {
            Cancellation = default;
            _fault = null;
        }
    }

    private sealed record Projection(FrozenMatrix Matrix, Tensor? Bias, GradientStep Step, ProjectionTiming? Timing);

    /// <summary>For a frozen projection the derivative needs only the base matrix. Keep its file
    /// reader alive with the stage and read the rows again during backward. No mutable scratch tile
    /// or full-size weight tensor is saved in the graph. The adapters use ordinary autograd.</summary>
    private sealed class InputDerivative : autograd.SingleTensorFunction<InputDerivative>
    {
        public override string Name => nameof(FrozenMatrix);

        public override Tensor forward(autograd.AutogradContext ctx, params object[] vars)
        {
            var projection = (Projection)vars[1];
            ctx.save_data(nameof(Projection), projection);
            var ct = projection.Step.Cancellation;
            var input = (Tensor)vars[0];
            try { return projection.Matrix.Read(input, projection.Bias, ct, false); }
            catch (Exception error)
            {
                // A failed IPC replacement must never unwind through native autograd.
                // Finish creating the node, then rethrow on the managed caller.
                projection.Step.Fail(error);
                return empty(0, dtype: input.dtype, device: input.device);
            }
        }

        public override List<Tensor> backward(autograd.AutogradContext ctx, Tensor grad_output)
        {
            var projection = (Projection)ctx.get_data(nameof(Projection));
            var ct = projection.Step.Cancellation;
            // For an optional rounded activation, use the straight-through estimator. Its surrogate
            // derivative is one, so only the transpose of the decoded frozen weight is required.
            // This method is called by native autograd. Never throw an interrupted tile read
            // through its callback boundary. The stage checks the token as backward returns.
            if (projection.Step.Failed) return [null!, null!];
            try
            {
                var start = projection.Timing == null ? 0 : Stopwatch.GetTimestamp();
                var gradient = projection.Matrix.Read(grad_output, null, ct, true);
                projection.Timing?.Observe(start);
                return [gradient, null!];
            }
            catch (Exception error)
            {
                projection.Step.Fail(error);
                return [null!, null!];
            }
        }
    }
}

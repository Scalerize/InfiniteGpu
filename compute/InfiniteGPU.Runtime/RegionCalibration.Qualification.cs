using System.Diagnostics;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Runtime;

public sealed partial class RegionCalibration
{
    /// <summary>
    /// Continue bounded measurements across idle periods. Retain only the exact
    /// granted backends and synthetic timings, never model data or compiled graphs.
    /// Discard this instance on a change of hardware, budget or permissions.
    /// </summary>
    public sealed class Qualification
    {
        private readonly RegionHardware[] _devices;
        private readonly FamilyPass _inference;
        private readonly FamilyPass? _forward, _backward;
        private readonly Lock _gate = new();

        public Qualification(IEnumerable<RegionHardware> devices, ExecutionPolicy policy, bool training)
        {
            _devices = DevicesForCalibration(devices, policy);
            _inference = new(_devices, RegionPhase.Inference);
            if (!training) return;
            _forward = new(_devices, RegionPhase.Forward);
            _backward = new(_devices, RegionPhase.Backward);
        }

        public bool Pending
        {
            get
            {
                lock (_gate)
                    return _inference.Pending || _forward?.Pending == true || _backward?.Pending == true;
            }
        }

        public (OnnxTimingsDto? Inference, TrainingMeasurements? Training) Advance(
            TimeSpan inferenceBudget, TimeSpan trainingBudget, CancellationToken cancellation)
        {
            if (inferenceBudget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(inferenceBudget));
            if (_forward != null && trainingBudget <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(trainingBudget));
            lock (_gate)
            {
                var inference = _inference.Advance(inferenceBudget, cancellation);
                return (inference, AdvanceTraining(trainingBudget, cancellation));
            }
        }

        internal TrainingMeasurements? AdvanceTraining(TimeSpan budget, CancellationToken cancellation)
        {
            if (_forward == null || _backward == null) return null;
            long started = Stopwatch.GetTimestamp();
            var forward = _forward.Advance(_backward.Pending ? budget / 2 : budget, cancellation);
            var remaining = budget - Stopwatch.GetElapsedTime(started);
            var backward = _backward.Advance(remaining, cancellation);
            var timings = new TrainingRegionTimingsDto(forward, backward);
            return timings.Valid ? new([.. _devices.Select(d => d.Backend)], timings) : null;
        }
    }
}

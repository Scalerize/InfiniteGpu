namespace InfiniteGPU.Backend.Features.Inference.Application;

/// <summary>In-process completion hints for this single-instance host. Final status always comes from SQL.</summary>
public sealed class InferenceSignals
{
    private readonly Dictionary<Guid, List<Subscription>> _subscriptions = [];
    private readonly object _gate = new();
    private int _count;

    internal Subscription? TryListen(Guid task, Guid[] work, int maximum)
    {
        lock (_gate)
        {
            if (_count >= maximum) return null;
            var listener = new Subscription(this, task, work);
            if (!_subscriptions.TryGetValue(task, out var list)) _subscriptions[task] = list = [];
            list.Add(listener);
            _count++;
            return listener;
        }
    }

    private void Remove(Guid task, Subscription subscription)
    {
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(task, out var list) || !list.Remove(subscription)) return;
            _count--;
            if (list.Count == 0) _subscriptions.Remove(task);
        }
    }

    internal void Terminal(Guid task, Guid? work = null)
    {
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(task, out var list))
                foreach (var item in list) item.Acknowledge(work);
        }
    }

    internal sealed class Subscription(InferenceSignals signals, Guid task, Guid[] jobs) : IDisposable
    {
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<Guid> _outstanding = new(jobs);
        internal Task Completed => _completed.Task;

        internal void Acknowledge(Guid? id)
        {
            lock (_outstanding)
                if (id == null || _outstanding.Remove(id.Value) && _outstanding.Count == 0) _completed.TrySetResult();
        }

        public void Dispose() => signals.Remove(task, this);
    }
}

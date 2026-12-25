namespace InfiniteGPU.Backend.Features.Dispatch.Application;

public sealed partial class ActivationBroker
{
    private readonly record struct JoinKey(Guid Plan, Guid Stage, int Item);
    private sealed class Group(int count)
    {
        internal readonly ActivationProposal[] Parts = new ActivationProposal[count];
        internal readonly TaskCompletionSource<ActivationLinkDto[]?> Links =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Arrived;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<JoinKey, Group> _waiting = [];
    private readonly int _joinMilliseconds = options.Value.ActivationJoinMilliseconds;
    private readonly int _batchSize = options.Value.BatchSize;

    // Batch only simultaneous producers with a possible spare receiver. A late window
    // resumes the ordinary path, which can still join the previously stored windows.
    internal async Task<ActivationLinkDto[]?> JoinAsync(ActivationProposal proposal,
        Func<ActivationProposal[], Task<ActivationLinkDto[]?>> assign, CancellationToken ct)
    {
        var partition = proposal.Partition;
        if (_joinMilliseconds == 0 || partition.Window is not { Count: > 1 } window ||
            window.Count > _batchSize || window.Count > proposal.Peers.Length ||
            partition.Index + 2 != partition.Stages.Length) return null;

        var key = new JoinKey(proposal.Work.GroupId!.Value, proposal.Work.StageId!.Value, window.Item);
        Group group;
        bool last;
        lock (_gate)
        {
            if (!_waiting.TryGetValue(key, out group!)) _waiting.Add(key, group = new(window.Count));
            if (group.Parts.Length != window.Count || group.Parts[window.Index] != null) return [];
            group.Parts[window.Index] = proposal;
            last = ++group.Arrived == window.Count;
            if (last) _waiting.Remove(key);
        }

        if (last)
        {
            try { group.Links.TrySetResult(await assign(group.Parts) ?? []); }
            finally { group.Links.TrySetResult([]); }
        }
        else
        {
            // Only the wait for siblings is timed. Once the group is complete no member
            // can race the SQL grant by independently requesting a blob upload.
            try { await group.Links.Task.WaitAsync(TimeSpan.FromMilliseconds(_joinMilliseconds), ct); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                lock (_gate)
                {
                    if (_waiting.GetValueOrDefault(key) == group)
                    {
                        _waiting.Remove(key);
                        group.Links.TrySetResult(null);
                    }
                }
                ct.ThrowIfCancellationRequested();
            }
        }

        var links = await group.Links.Task.WaitAsync(ct);
        return links == null ? null : links.Length == 0 ? [] : [links[window.Index]];
    }
}

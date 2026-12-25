using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

namespace InfiniteGPU.Backend.Features.Dispatch.Application;

/// <summary>The current server owns only its own SignalR connections. SQL owns the leases.</summary>
internal static class LiveWorkers
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<Guid, WorkerConnection> Connections = [];
    private static readonly LinkedList<Guid> Rotation = [];
    private static readonly Dictionary<Guid, LinkedListNode<Guid>> Positions = [];

    public static void Register(WorkerConnection worker)
    {
        lock (Gate)
        {
            if (!Connections.TryGetValue(worker.Id, out var current)) Positions[worker.Id] = Rotation.AddLast(worker.Id);
            else if (current.RegisteredAtUtc > worker.RegisteredAtUtc) return;
            Connections[worker.Id] = worker;
        }
    }

    public static bool Remove(WorkerConnection worker)
    {
        lock (Gate)
        {
            if (Connections.GetValueOrDefault(worker.Id) != worker) return false;
            Connections.Remove(worker.Id);
            Rotation.Remove(Positions[worker.Id]);
            Positions.Remove(worker.Id);
            return true;
        }
    }

    public static bool IsCurrent(WorkerConnection worker)
    {
        lock (Gate) return Connections.GetValueOrDefault(worker.Id) == worker;
    }

    public static int Count
    {
        get { lock (Gate) return Connections.Count; }
    }

    public static int PublicCount
    {
        get { lock (Gate) return Connections.Values.Count(worker => worker.Capabilities?.PersonalOnly != true); }
    }

    internal static bool SupportsLanguage(Guid[] devices)
    {
        lock (Gate)
        {
            foreach (var id in devices)
                if (Connections.TryGetValue(id, out var worker) && worker.Capabilities?.SupportsLanguage == true)
                    return true;
            return false;
        }
    }

    public static HashSet<Guid> Identifiers()
    {
        lock (Gate) return Connections.Keys.ToHashSet();
    }

    public static int PublicProviders
    {
        get
        {
            lock (Gate) return Connections.Values.Where(worker => worker.Capabilities?.PersonalOnly != true)
                .Select(worker => worker.ProviderId).Distinct(StringComparer.Ordinal).Count();
        }
    }

    public static Guid[] Next(int take)
    {
        lock (Gate)
        {
            var ids = new Guid[Math.Min(Connections.Count, take)];
            for (var index = 0; index < ids.Length; index++)
            {
                var node = Rotation.First!;
                ids[index] = node.Value;
                Rotation.RemoveFirst();
                Rotation.AddLast(node);
            }
            return ids;
        }
    }
}

using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Domain;

namespace InfiniteGPU.Backend.Features.Dispatch.Application;

/// <summary>The current server owns only its own SignalR connections. SQL owns the leases.</summary>
internal static partial class LiveWorkers
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<Guid, WorkerConnection> Connections = [];
    private static readonly Dictionary<string, HashSet<Guid>> Accounts = new(StringComparer.Ordinal);
    private static readonly LinkedList<Guid> Rotation = [];
    private static readonly Dictionary<Guid, LinkedListNode<Guid>> Positions = [];
    private static int _inferenceWorkers;
    private static int _languageWorkers;
    internal static bool CanRefit => Volatile.Read(ref _inferenceWorkers) != 0;
    internal static bool HasLanguage => Volatile.Read(ref _languageWorkers) != 0;

    private static int LanguageWorker(WorkerConnection? worker) =>
        worker?.Capabilities?.SupportsLanguage == true ? 1 : 0;

    private static int InferenceWorker(WorkerConnection? worker) =>
        worker?.Capabilities is { ProtocolVersion: HardwareCapabilitiesDto.ProfileProtocol, Engines: not null } profile &&
            (profile.SupportsPipelines || profile.Engines.OnnxInference) ? 1 : 0;

    public static void Register(WorkerConnection worker)
    {
        lock (Gate)
        {
            if (!Connections.TryGetValue(worker.Id, out var current)) Positions[worker.Id] = Rotation.AddLast(worker.Id);
            else if (current.RegisteredAtUtc > worker.RegisteredAtUtc) return;
            if (current != null && (current.ProviderId != worker.ProviderId || current.ConnectionId != worker.ConnectionId))
                ForgetRegion(worker.Id);
            if (current != null && current.ProviderId != worker.ProviderId) RemoveFromAccount(current);
            if (!Accounts.TryGetValue(worker.ProviderId, out var ids)) Accounts.Add(worker.ProviderId, ids = []);
            ids.Add(worker.Id);
            _inferenceWorkers += InferenceWorker(worker) - InferenceWorker(current);
            _languageWorkers += LanguageWorker(worker) - LanguageWorker(current);
            Connections[worker.Id] = worker;
        }
    }

    public static bool Remove(WorkerConnection worker)
    {
        lock (Gate)
        {
            if (Connections.GetValueOrDefault(worker.Id) != worker) return false;
            _inferenceWorkers -= InferenceWorker(worker);
            _languageWorkers -= LanguageWorker(worker);
            RemoveFromAccount(worker);
            ForgetRegion(worker.Id);
            Connections.Remove(worker.Id);
            Rotation.Remove(Positions[worker.Id]);
            Positions.Remove(worker.Id);
            return true;
        }
    }

    private static void RemoveFromAccount(WorkerConnection worker)
    {
        var devices = Accounts[worker.ProviderId];
        devices.Remove(worker.Id);
        if (devices.Count == 0) Accounts.Remove(worker.ProviderId);
    }

    public static bool IsCurrent(WorkerConnection worker)
    {
        lock (Gate) return Connections.GetValueOrDefault(worker.Id) == worker;
    }

    internal static HardwareCapabilitiesDto? CapabilitiesFor(Guid id, string provider, string? connection)
    {
        lock (Gate) return Connections.TryGetValue(id, out var worker) &&
            worker.ProviderId == provider && worker.ConnectionId == connection ? worker.Capabilities : null;
    }

    internal static WorkerConnection[] Phones(int limit)
    {
        lock (Gate) return Connections.Values.Where(w => w.Capabilities?.DeviceKind == ClientDeviceKind.Phone)
            .Take(limit).ToArray();
    }

    internal static Guid[] ExcludePhones(Guid[] devices)
    {
        lock (Gate) return Array.FindAll(devices, id =>
            Connections.GetValueOrDefault(id)?.Capabilities?.DeviceKind != ClientDeviceKind.Phone);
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

    internal static bool? DirectLanguage(Guid id)
    {
        lock (Gate) return Connections.GetValueOrDefault(id)?.Capabilities?.DirectLanguage;
    }

    private static bool AllowsGuidance(HardwareCapabilitiesDto? capabilities) => capabilities is
    {
        SupportsPipelines: true, PipelineRuntime: Compute.Hub.PipelineBundle.Runtime,
        DirectActivations: true, ProtocolVersion: HardwareCapabilitiesDto.ProfileProtocol
    };

    internal static bool SupportsGuidance(Guid id, string? connection = null)
    {
        lock (Gate) return Connections.TryGetValue(id, out var worker) &&
            (connection == null || connection == worker.ConnectionId) && AllowsGuidance(worker.Capabilities);
    }

    internal static Guid[] GuidanceDevices(Guid[] devices)
    {
        lock (Gate) return Array.FindAll(devices, id =>
            Connections.TryGetValue(id, out var worker) && AllowsGuidance(worker.Capabilities));
    }

    // Never infer consent from platform, account, model support or an earlier connection.
    internal static bool AllowsActivations(WorkerLease lease)
    {
        lock (Gate) return Connections.TryGetValue(lease.DeviceId, out var worker) &&
            worker.ProviderId == lease.ProviderId && worker.ConnectionId == lease.ConnectionId &&
            worker.Capabilities is { SupportsPipelines: true, DirectActivations: true };
    }

    internal static Guid[] ActivationPeers(WorkerLease source, string requester, int take,
        bool mixed = false, bool guidance = false)
    {
        lock (Gate)
        {
            if (!AllowsActivations(source)) return [];
            // Apply the ownership boundary before limiting the candidate pool. Otherwise a
            // busy public queue could hide the user's own second PC behind unrelated devices.
            bool personal = source.ProviderId == requester;
            IEnumerable<Guid> pool = personal && !mixed ? Accounts[requester] : Rotation;
            return pool.Where(id =>
            {
                var peer = Connections[id];
                return id != source.DeviceId && peer.Capabilities is { SupportsPipelines: true, DirectActivations: true } &&
                    (!guidance || AllowsGuidance(peer.Capabilities)) &&
                    (peer.ProviderId == requester ? personal || mixed : (mixed || !personal) && !peer.Capabilities.PersonalOnly);
            }).Take(take).ToArray();
        }
    }

    public static Guid[] Identifiers(string? owner = null)
    {
        lock (Gate) return owner == null ? [.. Connections.Keys] :
            Accounts.TryGetValue(owner, out var owned) ? [.. owned] : [];
    }

    internal static Guid[] OwnedBy(IEnumerable<string> owners, int? take = null)
    {
        lock (Gate)
        {
            var result = new List<Guid>();
            foreach (var owner in owners)
            {
                if (!Accounts.TryGetValue(owner, out var devices)) continue;
                foreach (var id in devices)
                {
                    result.Add(id);
                    if (result.Count == take) return result.ToArray();
                }
            }
            return result.ToArray();
        }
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

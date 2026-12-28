using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

/// <summary>A public data source for a module reviewed in the desktop. The caller cannot supply a program.</summary>
internal sealed record ModuleCheckpoint(string Model, string File, string? Revision)
{
    internal string Description => $"{Model}@{Revision}/{File}";

    internal async Task<ModuleCheckpoint> PinAsync(HubClient client, CancellationToken ct)
    {
        Validate();
        if (Revision != null) return this;
        string pin = await client.PinComponentAsync(Model, ct).ConfigureAwait(false);
        var selected = this with { Revision = pin[^40..] };
        selected.Validate();
        return selected;
    }

    private void Validate()
    {
        if (!HubRevision.ValidName(Model) || string.IsNullOrWhiteSpace(File) || !HubClient.IsProgramFile(File) ||
            Revision != null && !HubRevision.ValidCommit(Revision))
            throw new InvalidDataException("Choose a public model and its checkpoint file or index.");
    }

    // Only the native review flow can provide approved files. On submission require the same
    // immutable reference, account, import, application runtime and reviewed source digest.
    internal async Task<TrainingMaterial> PrepareAsync(HubClient client, LocalModuleBundle? module,
        string? digest, long maximum, CancellationToken ct)
    {
        Validate();
        if (Revision == null || maximum <= 0)
            throw new InvalidDataException("Review the pinned checkpoint before training.");
        byte[] options = Encoding.UTF8.GetBytes("module/sgd/2\n" + Description);
        if (module == null)
            return new() { Digest = digest!, Options = options, Checkpoint = this };

        if (!module.RequiresCheckpoint)
            throw new InvalidDataException("Select the parameters to train in request.json.");
        var snapshot = await client.SnapshotForModuleAsync(Model, Revision, File, module.SourceBytes, maximum, ct)
            .ConfigureAwait(false);
        var linked = module.WithExternalState(snapshot);
        var identity = Encoding.ASCII.GetBytes(linked.Identity() + "\n" + snapshot.Fingerprint());
        return new()
        {
            Digest = System.Convert.ToHexStringLower(SHA256.HashData(identity)), Options = options,
            Module = linked, Checkpoint = this,
            Frozen = new(snapshot, linked.RequestBytes, maximum, linked, linked.Parameters)
        };
    }
}

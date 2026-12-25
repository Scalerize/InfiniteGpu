using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Compute.Storage;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

internal sealed class AdapterExport(LanguageStore store, AdapterStorage storage, HttpClient client) : ITaskAdapterExport
{
    internal static void Register(IServiceCollection services) =>
        services.AddHttpClient<AdapterExport>().RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });

    public async Task WriteAsync(string owner, Guid taskId, Stream destination, CancellationToken ct)
    {
        var shards = await store.CheckpointsAsync(taskId, owner, ct);
        if (shards.Length == 0) throw new KeyNotFoundException("No completed adapter for this task.");
        var (stage, source) = storage.Resolve(owner, taskId, shards);
        await AdapterArchive.ExportToAsync(stage, source.Parts, client, SignedAddress, destination, ct);
    }

    // Only AdapterStorage constructs these URLs, using the released lease and the owner's storage key.
    private static Uri SignedAddress(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Query.Length == 0 ||
            address.UserInfo.Length != 0 || address.Fragment.Length != 0 ||
            address.Scheme != Uri.UriSchemeHttps && !(address.IsLoopback && address.Scheme == Uri.UriSchemeHttp))
            throw new InvalidDataException("Invalid adapter storage address.");
        return address;
    }
}

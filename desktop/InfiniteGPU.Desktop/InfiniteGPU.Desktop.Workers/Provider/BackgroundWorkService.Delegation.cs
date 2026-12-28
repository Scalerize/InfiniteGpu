using System;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Runtime.Delegation;

namespace InfiniteGPU.Desktop.Services;

public sealed partial class BackgroundWorkService
{
    internal RegionApi CreateRegionApi()
    {
        var account = _preferencesFile ?? throw new UnauthorizedAccessException();
        string Credential()
        {
            var token = Volatile.Read(ref _authToken);
            if (string.IsNullOrWhiteSpace(token) || !ReferenceEquals(_preferencesFile, account))
                throw new UnauthorizedAccessException("The delegation account has changed.");
            return token;
        }

        bool Direct() => ReferenceEquals(_preferencesFile, account) && DirectActivationsEnabled && IsSharingEnabled;
        return new RegionApi(_httpClient, Credential, new RegionArtifacts(_httpClient.BaseAddress!, _artifacts, Credential, Direct));
    }

    private sealed class RegionArtifacts(Uri origin, ArtifactClient client, Func<string> credential, Func<bool> direct) : IRegionArtifacts
    {
        public bool IsStorage(Uri address) => address.UserInfo.Length == 0 &&
            address.Fragment.Length == 0 && client.IsStorage(address);

        public Task<byte[]> DownloadAsync(string reference, int limit, CancellationToken cancellation) =>
            client.DownloadGraphAsync(reference, credential(), limit, cancellation);

        public ValueTask<IRegionDelivery?> BeginDeliveryAsync(Guid quote, Guid task, int[] lengths,
            Func<int, ReadOnlyMemory<byte>, int>? measuredLength, CancellationToken ct)
            => RegionDelivery.BeginAsync(origin, credential, direct, quote, task, lengths, ct, measuredLength);
    }
}

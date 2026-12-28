using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Runtime.Delegation;

namespace InfiniteGPU.Desktop.Services.Delegation;

/// <summary>Account, system file handles, payment authorization and the owning dispatcher.</summary>
internal interface IPythonSessionHost
{
    bool Available { get; }
    bool HasAccess { get; }
    bool Closing { get; }
    CancellationToken Lifetime { get; }
    Task UpdateAccountAsync(string? token);
    bool TryOpenDialog();
    void EndDialog();
    Task<LocalModuleBundle?> PickAsync(CancellationToken ct);
    string[] ResolveInputs(IReadOnlyList<object> files);
    Task<byte[]> ReadAsync(string path, int remaining, CancellationToken ct);
    RegionApi CreateApi();
    Task<bool> ConfirmAsync(RegionQuoteDto quote, CancellationToken ct);
    Task<string> SaveAsync(byte[] archive, CancellationToken ct);
    void Enqueue(Action update);
    void NotifyProgress();
}

using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Render generated token IDs in the native language worker without a capture image or model weights.</summary>
[SupportedOSPlatform("windows")]
internal static class VocabularyWorker
{
    private static readonly SemaphoreSlim Slot = new(1, 1);
    private sealed record Reply(bool Ok, string Text);
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 2,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task<string> DecodeAsync(Action<string> prepare, CancellationToken ct)
    {
        await Slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var token = timeout.Token;
            using var worker = await Task.Run(() => AppContainerWorker.StartVocabulary(prepare, token), token)
                .ConfigureAwait(false);
            var reply = await worker.ReadReportAsync<Reply>(Protocol, token).ConfigureAwait(false);
            if (worker.Process.ExitCode != 0 || reply is not { Ok: true, Text.Length: <= 131072 } ||
                reply.Text.Contains('\0')) throw new InvalidDataException("This vocabulary could not decode the generated token IDs.");
            return reply.Text;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out while decoding the generated text.");
        }
        finally { Slot.Release(); }
    }
}

using System.Net;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Node;

internal sealed partial class ProviderConnection
{
    internal async Task UploadCodesAsync(IMessageChannel control, FileStream source, int sequence, int frames,
        CancellationToken ct)
    {
        long length = source.Length;
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(source, ct));
        source.Position = 0;
        await control.SendAsync(MessageKind.SaveCodes, default, ct);
        var grant = (await control.ReceiveAsync(16384, ct)).Read<UploadTarget>(MessageKind.Upload);
        using var request = new HttpRequestMessage(HttpMethod.Put, ValidateStorage(grant.UploadUri));
        request.Headers.Add("x-ms-blob-type", "BlockBlob");
        request.Content = new StreamContent(source);
        request.Content.Headers.ContentType = new("application/octet-stream");
        request.Content.Headers.ContentLength = length;
        using var response = await _blob.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await control.SendJsonAsync(MessageKind.Codes, new CodebookReceipt(sequence, frames, length, digest), ct);
        (await control.ReceiveAsync(0, ct)).Ensure(MessageKind.CodesAccepted);
    }

    internal async Task<(string[] Text, MediaInput[] Inputs)> LoadMediaAsync(IMessageChannel control,
        WorkerAssignment self, string directory, CancellationToken ct)
    {
        var job = self.Job;
        var definition = self.Definition;
        long remaining = job.Workload.LeaderMediaFileBytes;
        if (self.Index != 0 || !definition.First || remaining <= 0 || self.Prompt != null || job.Epochs != 0 ||
            job.Resume || job.DatasetBytes != 0 || job.SequenceCount is < 1 or > 128 ||
            job.JsonLines != (job.SequenceCount > 1))
            throw new InvalidDataException("Invalid decoder media batch.");

        var inputs = new MediaInput[job.SequenceCount];
        var text = new string[inputs.Length];
        byte[] buffer = GC.AllocateUninitializedArray<byte>(65536);
        for (int row = 0; row < inputs.Length; row++)
        {
            await control.SendAsync(MessageKind.GetMedia, default, ct);
            var prompt = (await control.ReceiveAsync(ClusterProtocol.ControlBytes, ct)).Read<MediaPrompt>(MessageKind.Media);
            var input = MediaInput.Describe(definition, prompt);
            remaining -= input.Bytes;
            // The final rows may be text-only. They keep their position but have no artifact to fetch.
            if (remaining < 0 || row == inputs.Length - 1 && remaining != 0)
                throw new InvalidDataException("Unexpected media resource size.");
            var addresses = Array.ConvertAll(prompt.Files, file => ValidateStorage(file.Url));
            for (int part = 0; part < prompt.Files.Length; part++)
            {
                string path = Path.Combine(directory, MediaInput.FileName(row, part));
                using var response = await _blob.GetAsync(addresses[part], HttpCompletionOption.ResponseHeadersRead, ct);
                await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await CopyMediaAsync(prompt.Files[part], response, target, buffer, ct);
            }
            text[row] = prompt.Text;
            inputs[row] = input;
        }
        return (text, inputs);
    }

    internal static async Task CopyMediaAsync(MediaFile file, HttpResponseMessage response, Stream target,
        byte[] buffer, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength != file.Bytes ||
            response.Content.Headers.ContentEncoding.Count != 0 || response.Content.Headers.ContentRange != null)
            throw new InvalidDataException("Invalid media response.");
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long remaining = file.Bytes;
        while (true)
        {
            int read = await source.ReadAsync(buffer, ct);
            if (read == 0) break;
            if (read > remaining) throw new InvalidDataException("Unexpected trailing media bytes.");
            remaining -= read;
            sha.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        if (remaining != 0 || !CryptographicOperations.FixedTimeEquals(sha.GetHashAndReset(), Convert.FromHexString(file.Sha256)))
            throw new InvalidDataException("Truncated or corrupt media activation.");
    }
}

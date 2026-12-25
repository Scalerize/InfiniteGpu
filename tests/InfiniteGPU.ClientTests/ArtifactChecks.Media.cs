using System.Net;
using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;

internal static partial class ArtifactChecks
{
    internal static async Task MediaAsync(CancellationToken ct)
    {
        const int length = 300017;
        var settings = new ExecutionSettings { StorageHost = Storage, MaxInputMiB = 1, MaxArtifactMiB = 1, TransferSeconds = 30 };
        var upload = Key with { InputName = "audio", FileType = TaskUploadFileType.Input, FileExtension = "wav" };
        var handler = new MediaHandler(upload, length);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.invalid/") };
        var client = new ArtifactClient(http, settings);
        var directory = Directory.CreateTempSubdirectory("InfiniteGPU-Media-");
        string path = Path.Combine(directory.FullName, "input.audio");
        var data = new byte[length];
        for (int i = 0; i < length; ++i) data[i] = (byte)i;
        var artifact = new PipelineActivation(Key.ToString(), Convert.ToHexStringLower(SHA256.HashData(data)), length);
        Task Read(long? limit) => client.DownloadMediaAsync(upload.ToString(), path, limit, Secret, ct);

        async Task Fails<T>(Func<Task> action) where T : Exception
        {
            try { await action(); }
            catch (T)
            {
                Check(!File.Exists(path), "A failed transfer left a partial file.");
                return;
            }
            throw new InvalidOperationException("The transfer was expected to fail.");
        }

        try
        {
            foreach (long? declared in new long?[] { null, length })
            {
                handler.Declared = declared;
                await Read(length);
                Check((await File.ReadAllBytesAsync(path, ct)).AsSpan().SequenceEqual(data), "The staged bytes changed.");
                Check(handler.Body is { Calls: > 1, Largest: <= 131072 }, "The entire asset was buffered.");
                File.Delete(path);
                await Fails<InvalidDataException>(() => Read(length - 1));
                if (declared.HasValue) Check(handler.Body!.Calls == 0, "A declared oversize file was read.");
            }
            handler.Declared = length + 1;
            await Fails<EndOfStreamException>(() => Read(null));
            handler.Declared = length - 1;
            await Fails<InvalidDataException>(() => Read(null));
            handler.Declared = null;
            handler.Bytes = 0;
            await Fails<EndOfStreamException>(() => Read(null));
            handler.Bytes = (1 << 20) + 1;
            await Fails<InvalidDataException>(() => Read(2 << 20));
            handler.Bytes = length;
            handler.Offsite = true;
            await Fails<InvalidDataException>(() => Read(length));
            handler.Offsite = false;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handler.Interrupt = cancel;
            await Fails<OperationCanceledException>(() => client.DownloadMediaAsync(upload.ToString(), path, length, Secret, cancel.Token));
            Check(handler.Body!.Calls == 2, "The interruption did not exercise a partially written transfer.");
            handler.Interrupt = null;

            await client.DownloadVerifiedAsync(artifact, path, Secret, ct);
            bool preserved = false;
            try { await Read(length); }
            catch (IOException) { preserved = true; }
            Check(preserved && (await File.ReadAllBytesAsync(path, ct)).AsSpan().SequenceEqual(data), "A pre-existing file changed.");
            File.Delete(path);
            await Fails<InvalidDataException>(() => client.DownloadVerifiedAsync(artifact with { Sha256 = Digest("other") }, path, Secret, ct));
            handler.Bytes--;
            await Fails<EndOfStreamException>(() => client.DownloadVerifiedAsync(artifact, path, Secret, ct));
            Console.WriteLine("PASS bounded media streaming, authenticated redirect, field/local limits, EOF, cancellation, SHA and cleanup.");
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class MediaHandler(ArtifactAddress address, int bytes) : HttpMessageHandler
    {
        internal long? Declared { get; set; }
        internal int Bytes { get; set; } = bytes;
        internal bool Offsite { get; set; }
        internal CancellationTokenSource? Interrupt { get; set; }
        internal MediaBody? Body { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.RequestUri!.Host == "api.invalid")
            {
                Check(request.Headers.Authorization?.Parameter == Secret, "Missing local authorization.");
                var key = request.RequestUri.PathAndQuery == Key.ToString() ? Key : address;
                Check(request.RequestUri.PathAndQuery == key.ToString(), "Unexpected input reference.");
                var target = new Uri(Offsite ? "https://other.invalid/source" : Target(key));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = target } });
            }
            Check(request.RequestUri!.Host == Storage && request.Headers.Authorization == null, "Credentials left the API.");
            Body = new MediaBody(Bytes, Interrupt);
            var content = new StreamContent(Body);
            if (Declared.HasValue) content.Headers.ContentLength = Declared;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class MediaBody(int size, CancellationTokenSource? interrupt) : Stream
    {
        internal int Calls { get; private set; }
        internal int Largest { get; private set; }
        public override bool CanSeek => false;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get; set; }
        public override ValueTask<int> ReadAsync(Memory<byte> target, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (++Calls == 2) interrupt?.Cancel();
            Largest = Math.Max(Largest, target.Length);
            int count = (int)Math.Min(Math.Min(target.Length, 79999), size - Position);
            for (int i = 0; i < count; ++i) target.Span[i] = (byte)(Position + i);
            Position += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

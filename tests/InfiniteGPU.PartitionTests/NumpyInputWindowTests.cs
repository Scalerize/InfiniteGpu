using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class NumpyInputWindowTests(ITestOutputHelper log)
{
    private sealed record File(string Name, byte[] Bytes, int Type = 1, string? Digest = null);

    private sealed record Read(string Name, int Start, int Size, bool Partial);

    // Every logical artifact read must go through the API. Only the storage
    // request gets a Range, and no credentials may cross the redirect.
    private sealed class Storage(params File[] files) : HttpMessageHandler
    {
        private readonly Guid _task = Guid.NewGuid(), _subtask = Guid.NewGuid();
        internal readonly List<Read> Reads = [];
        internal int Grants { get; private set; }
        internal bool IgnoreRanges { get; init; }
        internal string Host { get; init; } = "data.example";
        internal Action<int, HttpResponseMessage>? Transform { get; init; }

        internal string Json => JsonSerializer.Serialize(new
        {
            inference = new
            {
                bindings = files.Select(f => new
                {
                    tensorName = f.Name, sha256 = f.Digest,
                    fileUrl = ArtifactReference.Create(_task, _subtask, TaskUploadFileType.Input, f.Name, "npy")
                })
            }
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

        internal byte[] ModelBytes
        {
            get
            {
                var model = Model();
                foreach (var f in files) model.Graph.Input.Add(Tensor(f.Name, f.Type, "rows", "width"));
                return model.ToByteArray();
            }
        }

        internal HttpClient Client() => new(this, false) { BaseAddress = new Uri("https://api.example/") };

        internal Task<List<NamedOnnxValue>> ReadAsync(HttpClient client, int index, int count,
            string[]? names = null, string? auth = "example", CancellationToken token = default)
        {
            var settings = new ExecutionSettings { MaxInputMiB = 1, StorageHost = "data.example", TransferSeconds = 15 };
            var parser = new InputParsingService(new ArtifactClient(client, settings), new TokenizerService(), settings);
            return count == 1 ? parser.BuildNamedInputsAsync(Json, token, auth, ModelBytes) :
                parser.BuildBatchAsync(Json, index, count, names, ModelBytes, auth, token);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            Assert.Equal(HttpMethod.Get, request.Method);
            if (uri.Host == "api.example")
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Null(request.Headers.Range);
                Assert.Empty(request.Headers.IfMatch);
                Assert.True(ArtifactReference.TryParse(uri.PathAndQuery, out var address));
                Assert.Equal(_task, address.TaskId);
                Assert.Equal(_subtask, address.SubtaskId);
                Grants++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                {
                    Headers = { Location = new Uri($"https://{Host}/{address.InputName}") }
                });
            }

            Assert.Equal("data.example", uri.Host);
            Assert.Null(request.Headers.Authorization);
            string key = uri.AbsolutePath.TrimStart('/');
            byte[] source = files.Single(f => f.Name == key).Bytes;
            var tag = new EntityTagHeaderValue($"\"immutable-{key}\"");
            var range = request.Headers.Range == null ? null : Assert.Single(request.Headers.Range.Ranges);
            bool partial = range != null && !IgnoreRanges;
            int start = partial ? checked((int)range!.From!.Value) : 0;
            int end = partial ? (int)Math.Min(source.Length - 1, range!.To!.Value) : source.Length - 1;
            if (start == 0) Assert.Empty(request.Headers.IfMatch);
            else Assert.Equal(tag, Assert.Single(request.Headers.IfMatch));
            if (range != null) Assert.Equal("identity", Assert.Single(request.Headers.AcceptEncoding).Value);
            var result = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                RequestMessage = request, Headers = { ETag = tag },
                Content = new ByteArrayContent(source, start, end - start + 1)
            };
            result.Content.Headers.ContentLength = end - start + 1;
            if (partial) result.Content.Headers.ContentRange = new(start, end, source.Length);
            Reads.Add(new(key, start, end - start + 1, partial));
            Transform?.Invoke(Reads.Count, result);
            return Task.FromResult(result);
        }
    }

    private static File Feed(string name = "data", int rows = 7, int width = 512) =>
        new(name, NumpyTensor.Encode(Enumerable.Range(0, rows * width).Select(i => (float)i).ToArray(),
            [rows, width], 4 << 20));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RowsMatchWholeFilesAndProtectSharedInputs(bool mixed)
    {
        var channels = Feed();
        var ids = new File("ids", NumpyTensor.Encode(Enumerable.Range(0, 7 * 19).Select(i => (long)-i).ToArray(),
            [7, 19], 1 << 20), 7);
        var shared = Feed("context", 7, 59);
        File[] files = mixed ? [channels, ids, shared] : [channels, ids];
        string[]? names = mixed ? [channels.Name, ids.Name] : null;
        using var remote = new Storage(files);
        using var client = remote.Client();
        var original = await remote.ReadAsync(client, 0, 1);
        Assert.All(remote.Reads, r => Assert.False(r.Partial));
        long whole = remote.Reads.Sum(r => r.Size) * 3;
        remote.Reads.Clear();
        for (int i = 0; i < 3; i++)
        {
            var expected = InferenceTensors.Slice(original, i, 3, names);
            var batch = await remote.ReadAsync(client, i, 3, names);
            Assert.Equal(expected.Count, batch.Count);
            for (int j = 0; j < expected.Count; j++)
            {
                var first = InferenceTensors.Copy(expected[j], 1 << 20);
                var actual = InferenceTensors.Copy(batch[j], 1 << 20);
                Assert.Equal(first.Dimensions, actual.Dimensions);
                Assert.Equal(TensorCodec.Raw(first.Data!, out int a).ToArray(), TensorCodec.Raw(actual.Data!, out int b).ToArray());
                Assert.Equal(a, b);
            }
        }
        Assert.Equal(4 * files.Length, remote.Grants);
        if (mixed) Assert.All(remote.Reads.Where(r => r.Name == "context"), r => Assert.False(r.Partial));
        long partial = remote.Reads.Sum(r => r.Size);
        Assert.True(partial * 2 < whole);
        foreach (var file in files.Take(2))
        {
            var reads = remote.Reads.Where(r => r.Name == file.Name).ToArray();
            Assert.All(reads, r => Assert.True(r.Partial));
            Assert.Equal(3, reads.Count(r => r.Start == 0));
            int cursor = reads[0].Size;
            foreach (var read in reads.Where(r => r.Start > 0))
            {
                Assert.Equal(cursor, read.Start);
                cursor += read.Size;
            }
            Assert.Equal(file.Bytes.Length, cursor);
        }
        log.WriteLine($"NPY, shared={mixed}, whole={whole}, ranged={partial}, requests={remote.Reads.Count}.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task LongHeaderAndSmallFile(int version)
    {
        const int offset = 704;
        byte[] source = Feed().Bytes;
        int original = NumpyTensor.PayloadOffset(source), start = version == 1 ? 10 : 12;
        var padded = Enumerable.Repeat((byte)' ', source.Length - original + offset).ToArray();
        source.AsSpan(0, 10).CopyTo(padded);
        padded[6] = (byte)version;
        if (version == 1) BinaryPrimitives.WriteUInt16LittleEndian(padded.AsSpan(8), (ushort)(offset - start));
        else BinaryPrimitives.WriteInt32LittleEndian(padded.AsSpan(8), offset - start);
        source.AsSpan(10, original - 11).CopyTo(padded.AsSpan(start));
        padded[offset - 1] = (byte)'\n';
        source.AsSpan(original).CopyTo(padded.AsSpan(offset));
        using var remote = new Storage(new File("large", padded), Feed("small", 7, 2));
        using var client = remote.Client();
        var values = await remote.ReadAsync(client, 2, 3);
        Assert.Equal(Enumerable.Range(4 * 512, 3 * 512).Select(i => (float)i).ToArray(), values[0].AsTensor<float>().ToArray());
        Assert.Equal(Enumerable.Range(4 * 2, 3 * 2).Select(i => (float)i).ToArray(), values[1].AsTensor<float>().ToArray());
        Assert.Equal(4, remote.Reads.Count);
        Assert.Equal(offset, remote.Reads[0].Size + remote.Reads[1].Size);
        Assert.Equal(offset + 4 * 512 * sizeof(float), remote.Reads[2].Start);
    }
}

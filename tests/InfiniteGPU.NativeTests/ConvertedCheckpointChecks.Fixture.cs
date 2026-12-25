using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

/// <summary>Write an independent sharded Flax representation of a known decoder and split one kernel across records.</summary>
internal static partial class ConvertedCheckpointChecks
{
    private static async Task SyntheticAsync(DirectoryInfo root)
    {
        var native = root.CreateSubdirectory("native");
        var source = root.CreateSubdirectory("sharded");
        HybridTextChecks.WriteFixture(native.FullName, true, false);
        foreach (string config in new[] { "config.json", "tokenizer.json" })
            File.Copy(Path.Combine(native.FullName, config), Path.Combine(source.FullName, config));
        var archive = new SafeTensorArchive(native.FullName);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        bool chunked = false;
        for (int i = 0; i < 2; i++)
        {
            string file = $"flax_model-{i + 1:00000}-of-00002.msgpack";
            using var output = File.Create(Path.Combine(source.FullName, file));
            var group = archive.Tensors.Where((_, index) => index % 2 == i).ToArray();
            output.WriteByte(0xde);
            Number(output, (uint)group.Length, 2);
            foreach (var tensor in group)
            {
                string name = "params/" + tensor.Name.Replace('.', '/');
                bool kernel = tensor.Dimensions.Length >= 2 && !name.EndsWith("embed_tokens/weight", StringComparison.Ordinal);
                if (name.EndsWith("/weight", StringComparison.Ordinal))
                    name = name[..^6] + (kernel ? "kernel" : tensor.Dimensions.Length == 1 ? "scale" : "embedding");
                Key(output, name);
                map.Add(name, file);
                using var input = File.OpenRead(tensor.File);
                input.Position = tensor.Offset;
                byte[] data = new byte[checked((int)tensor.Length)];
                input.ReadExactly(data);
                int width = tensor.DType == "F32" ? 4 : 2;
                string dtype = width == 4 ? "float32" : "bfloat16";
                long[] dimensions = tensor.Dimensions;
                if (kernel)
                {
                    int channels = (int)dimensions[0], columns = (int)dimensions[1];
                    int area = data.Length / width / channels / columns;
                    var reordered = new byte[data.Length];
                    for (int j = 0; j < channels; j++)
                    for (int k = 0; k < columns; k++)
                    for (int p = 0; p < area; p++)
                        Array.Copy(data, ((j * columns + k) * area + p) * width, reordered,
                            ((p * columns + k) * channels + j) * width, width);
                    data = reordered;
                    dimensions = [.. dimensions.AsSpan(2), columns, channels];
                }
                if (kernel && !chunked)
                {
                    chunked = true;
                    output.WriteByte(0x83);
                    Key(output, "__msgpack_chunked_array__");
                    output.WriteByte(0xc3);
                    Key(output, "shape");
                    output.WriteByte((byte)(0x80 + dimensions.Length));
                    for (int n = 0; n < dimensions.Length; n++)
                    {
                        Key(output, n.ToString());
                        output.WriteByte((byte)dimensions[n]);
                    }
                    Key(output, "chunks");
                    output.WriteByte(0x82);
                    int split = 3 * width;
                    Key(output, "0");
                    ArrayValue(output, [3], dtype, data.AsSpan(0, split));
                    Key(output, "1");
                    ArrayValue(output, [(data.Length - split) / width], dtype, data.AsSpan(split));
                }
                else ArrayValue(output, dimensions, dtype, data);
            }
        }
        string index = Path.Combine(source.FullName, "flax_model.msgpack.index.json");
        File.WriteAllBytes(index, JsonSerializer.SerializeToUtf8Bytes(new { weight_map = map }));
        await VerifyAsync(source.FullName, root.CreateSubdirectory("indexed"), archive);
        await RejectAsync(source.FullName, new(MaxHeaderBytes: 64));
        using (var probe = new HubClient(new RepositoryFixture(source.FullName)))
        {
            var pinned = await probe.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
            await RejectAsync(source.FullName, new HubReadPolicy(MaxHeaderBytes: 64).ForWorker(pinned.CheckpointHeaders()));
        }
        using (var unbounded = new HubClient(new IgnoreRange(new RepositoryFixture(source.FullName))))
        {
            try
            {
                await unbounded.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default,
                    new HubReadPolicy().ForWorker(null));
                throw new InvalidOperationException("Accepted a complete file instead of a partial response.");
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.OK) { }
        }
        string key = map.Keys.First();
        map[key] = "../other.msgpack";
        File.WriteAllBytes(index, JsonSerializer.SerializeToUtf8Bytes(new { weight_map = map }));
        await RejectAsync(source.FullName, new());
        map[key] = "flax_model-00002-of-00002.msgpack";
        File.WriteAllBytes(index, JsonSerializer.SerializeToUtf8Bytes(new { weight_map = map }));
        await RejectAsync(source.FullName, new());
        File.Delete(index);
        // A legacy pickle alongside portable weights must never be evaluated or displace them.
        File.WriteAllBytes(Path.Combine(source.FullName, "pytorch_model.bin"), [0x80, 2, 0x8a, 10, 0x6c, 0xfc, 0x9c, 0x46]);
        File.WriteAllBytes(Path.Combine(source.FullName, "tf_model.h5"), [0, 1, 2, 3]);
        await VerifyAsync(source.FullName, root.CreateSubdirectory("numbered"), archive);
        File.WriteAllBytes(Path.Combine(native.FullName, "tf_model.h5"), [0, 1, 2, 3]);
        File.WriteAllBytes(Path.Combine(native.FullName, "flax_model.msgpack"), [1, 2, 3]);
        using (var trace = new Trace(new RepositoryFixture(native.FullName)))
        using (var hub = new HubClient(trace))
        {
            var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
            Require(trace.GetRequests() == 0 && bundle.Files.All(f => !HubClient.IsConverted(f.Name)),
                "A native checkpoint triggered inspection of an unused alternate format.");
        }
        await RejectRecordsAsync();
        CheckVocabularyBounds();
        await TestTilesAsync(root);
        await Hdf5Async();
    }

    private static void CheckVocabularyBounds()
    {
        const string vocab = """{"a":0,"b":1,"ab":2}""";
        const string merges = "#version: 0.2\na b\n";
        byte[] valid = BytePairVocabulary.Build(Encoding.UTF8.GetBytes(vocab), Encoding.UTF8.GetBytes(merges), 2048, 3);
        Reject(vocab, merges, valid.Length - 1);
        Reject(vocab, "a x", 2048);
        Reject(vocab, "a", 2048);
        Reject("""{"a":0,"b":0,"ab":1}""", merges, 2048);
        Reject("""{"a":0,"b":1,"ab":3}""", merges, 2048);
        Reject("""{"a":0,"a":1,"ab":2}""", merges, 2048);

        static void Reject(string table, string rules, int limit)
        {
            try
            {
                BytePairVocabulary.Build(Encoding.UTF8.GetBytes(table), Encoding.UTF8.GetBytes(rules), limit, 3);
                throw new InvalidOperationException("Accepted invalid BPE metadata.");
            }
            catch (InvalidDataException) { }
        }
    }

    private sealed class IgnoreRange(HttpMessageHandler source) : DelegatingHandler(source)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".msgpack", StringComparison.Ordinal))
                request.Headers.Range = null;
            return base.SendAsync(request, ct);
        }
    }

    private static async Task RejectAsync(string root, HubReadPolicy policy)
    {
        using var hub = new HubClient(new RepositoryFixture(root));
        try
        {
            await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default, policy);
            throw new InvalidOperationException("Accepted an invalid Flax index or header.");
        }
        catch (InvalidDataException) { }
    }

    private static void ArrayValue(Stream output, long[] dimensions, string dtype, ReadOnlySpan<byte> payload)
    {
        using var header = new MemoryStream();
        header.WriteByte(0x93);
        header.WriteByte((byte)(0x90 + dimensions.Length));
        foreach (long axis in dimensions)
        {
            header.WriteByte(0xce);
            Number(header, (uint)axis, 4);
        }
        Key(header, dtype);
        header.WriteByte(0xc6);
        Number(header, (uint)payload.Length, 4);
        output.WriteByte(0xc9);
        Number(output, checked((uint)(payload.Length + header.Length)), 4);
        output.WriteByte(1);
        header.WriteTo(output);
        output.Write(payload);
    }

    private static void Number(Stream file, uint value, int width)
    {
        Span<byte> data = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(data, value);
        file.Write(data[^width..]);
    }

    private static void Key(Stream file, string value)
    {
        byte[] key = Encoding.UTF8.GetBytes(value);
        file.WriteByte(0xd9);
        file.WriteByte(checked((byte)key.Length));
        file.Write(key);
    }

    private static async Task RejectRecordsAsync()
    {
        using var data = new MemoryStream();
        data.WriteByte(0x81);
        Key(data, "x");
        int offset = (int)data.Length;
        ArrayValue(data, [2, 2], "float32", new byte[16]);
        byte[] source = data.ToArray();
        foreach (string kind in new[] { "shape", "type", "rank", "extension", "size", "trailing", "truncated" })
        {
            byte[] bytes = source.ToArray();
            switch (kind)
            {
                case "shape": Array.Fill(bytes, (byte)255, offset + 9, 4); break;
                case "type": bytes[offset + 20] = (byte)'!'; break;
                case "rank": bytes[offset + 7] = 0xdd; break;
                case "extension": bytes[offset + 5] = 2; break;
                case "size": Array.Fill(bytes, (byte)255, offset + 1, 4); break;
                case "trailing": bytes = [.. bytes, 0]; break;
                case "truncated": bytes = bytes[..^1]; break;
            }
            var directory = new FlaxDirectory("model", bytes.Length, 4096);
            var input = new FlaxMessagePack(bytes.Length, 4096, (pos, buffer, _) =>
            {
                bytes.AsMemory((int)pos, buffer.Length).CopyTo(buffer);
                return ValueTask.CompletedTask;
            }, 0, null, default);
            try
            {
                await directory.ReadAsync(input);
                throw new InvalidOperationException("Unexpected valid Flax record " + kind);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { }
        }
        Console.WriteLine("PASS malformed arrays, index ownership and metadata budgets");
    }
}

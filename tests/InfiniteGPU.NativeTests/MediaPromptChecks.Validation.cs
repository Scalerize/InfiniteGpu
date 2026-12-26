using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    private static void CheckInputs(DirectoryInfo model, StageDefinition definition, Row[] rows)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Media-Validation-");
        try
        {
            string root = temp.FullName;
            string Source(int row, int part = 0) => Path.Combine(model.FullName, MediaInput.FileName(row, part));
            string Target(int row, int part = 0) => Path.Combine(root, MediaInput.FileName(row, part));
            File.Copy(Path.Combine(model.FullName, "tokenizer.json"), Path.Combine(root, "tokenizer.json"));
            var descriptors = rows.Select(x => MediaInput.Describe(definition, x.Prompt)).ToArray();
            var photo = descriptors[0];
            var movie = descriptors[1];
            var sound = descriptors[2];
            string path = Target(0);
            byte[] data = File.ReadAllBytes(Source(0));
            File.WriteAllBytes(path, data);
            Reject(() => MediaInput.Validate(definition, null));
            Reject(() => MediaInput.Validate(definition with { Layers = new(1, 1) }, descriptors));
            Reject(() => MediaInput.Validate(definition, [photo, movie]));
            // Required media cannot be silently reinterpreted as a text-only request.
            foreach (var row in rows)
                Reject(() => MediaInput.Describe(definition, row.Prompt with { Text = "v4", Files = [] }));
            Reject(() => MediaInput.Describe(definition, rows[0].Prompt with { Files = [new("file", 1, "bad")] }));
            Reject(() => MediaInput.Describe(definition, rows[0].Prompt with { Layout = photo.Layout with { Width = 1 } }));
            Reject(() => Open(photo with { Bytes = photo.Bytes - 1 }));
            Reject(() => Open(photo with { Layout = photo.Layout with { Boundary = photo.Layout.Boundary + 1 } }));
            Reject(() => Open(photo with { Layout = photo.Layout with { Merge = 3 } }));
            foreach (var (offset, value) in new (int, int)[]
            {
                (0, 0), (9, 1), (13, 2), (17, 1), (21, -1), (25, photo.Layout.Width + 1),
                (data.Length - 12, 1), (data.Length - 8, int.MaxValue), (data.Length - 4, 0)
            })
            {
                var invalid = data.ToArray();
                BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(offset), value);
                File.WriteAllBytes(path, invalid);
                Reject(() => Open(photo));
            }
            File.WriteAllBytes(path, data.AsSpan(0, 32));
            Reject(() => Open(photo with { Bytes = 32 }));
            File.WriteAllBytes(path, data);
            Reject(() => Copy(photo, placeholder: false));
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(29), float.NaN);
            File.WriteAllBytes(path, data);
            Reject(() => Copy(photo, placeholder: true));
            for (int i = 0; i < movie.Parts; i++)
                File.Copy(Source(1, movie.Parts - 1 - i), Target(0, i), true);
            Reject(() => Open(movie));

            // Keep the text IDs for the batch, but never materialize two frame indices or two KV sessions.
            const int count = 128;
            for (int i = 0; i < count; i++) File.Copy(Source(2), Target(i), true);
            var markers = MediaMarkers.Read(JsonSerializer.SerializeToElement(new
            {
                vision_start_token = new { content = "v14" }, vision_end_token = "v15"
            }));
            var layout = sound.Layout with { Markers = markers };
            var batch = Enumerable.Repeat(sound with { Layout = layout }, count).ToArray();
            var work = definition.Workload with { LeaderMediaFileBytes = sound.Bytes * count };
            var leader = definition with { Workload = work };
            MediaInput.Validate(leader, batch);
            Reject(() => MediaInput.Validate(leader, [.. batch, sound]));
            using var tokenizer = new ProjectedPromptTokenizer(root, leader, batch);
            Reject(() => tokenizer.Encode($"v{layout.Token}"));
            var prompts = Enumerable.Range(0, count).Select(i => tokenizer.Encode(i % 2 == 0 ? "" : "v5 v7")).ToArray();
            int first = Array.IndexOf(prompts[0], layout.Token);
            int length = rows[2].Values.Length / layout.Width;
            if (first < 1 || prompts[0][first - 1] != 14 || prompts[0][first + length] != 15)
                throw new InvalidDataException("Lost checkpoint marker tokens.");
            foreach (var ids in prompts)
            {
                var session = Guid.NewGuid();
                for (int start = 0; start < ids.Length; start += work.ChunkTokens)
                {
                    int n = Math.Min(ids.Length - start, work.ChunkTokens);
                    using var chunk = zeros([n, layout.Width], ScalarType.Float32);
                    tokenizer.Apply(new(DecoderOp.Decode, session, start, Tokens: ids[start..(start + n)]), chunk, default);
                    var output = MemoryMarshal.Cast<byte, float>(chunk.bytes);
                    for (int i = 0; i < n; i++)
                    {
                        var vector = output.Slice(i * layout.Width, layout.Width);
                        int row = start + i - first;
                        if ((uint)row < (uint)length
                            ? !vector.SequenceEqual(rows[2].Values.AsSpan(row * layout.Width, layout.Width))
                            : vector.ContainsAnyExcept(0f))
                            throw new InvalidDataException("Incorrect projected row in a long batch.");
                    }
                }
                using var token = zeros([1, layout.Width], ScalarType.Float32);
                tokenizer.Apply(new(DecoderOp.Decode, session, ids.Length, Tokens: [layout.Token]), token, default);
                if (token.bytes.ContainsAnyExcept((byte)0)) throw new InvalidDataException("Replayed generated placeholder.");
                tokenizer.Release(session);
            }
            Console.WriteLine("PASS 128 media prompts, marker binding, exact chunk boundaries and invalid inputs");

            void Open(MediaInput input)
            {
                using var projection = new ProjectedMedia(root, 0, input, definition.Workload.ContextTokens);
                projection.Index(default);
            }

            void Copy(MediaInput input, bool placeholder)
            {
                using var projection = new ProjectedMedia(root, 0, input, definition.Workload.ContextTokens);
                projection.Index(default);
                using var chunk = zeros([1, input.Layout.Width], ScalarType.Float32);
                projection.Copy(0, [placeholder ? input.Layout.Token : 2], chunk, default);
            }
        }
        finally { temp.Delete(true); }

        static void Reject(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { return; }
            throw new InvalidOperationException("Accepted a malformed media activation or descriptor.");
        }
    }
}

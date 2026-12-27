using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using System.Text;
using System.Text.Json;

internal static partial class DenoisingChecks
{
    // Independent integer-plane and scale-tile vectors. No Python or external
    // checkpoint is needed to exercise partial CPU row reads and validation.
    private static async Task ProjectionRowsAsync(CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Projection-");
        try
        {
            foreach (var encoding in new[] { ProjectionEncoding.Int8, ProjectionEncoding.SixBit, ProjectionEncoding.TensorCore })
                await ProjectionRowsAsync(root.CreateSubdirectory(encoding.ToString()).FullName, encoding, ct);
            await InvalidMarkersAsync(Path.Combine(root.FullName, "marker.bin"), ct);
            FitqTiles();
            await LosslessTilesAsync(Path.Combine(root.FullName, "flat.bin"), ct);
            Console.WriteLine("PASS all FITQ 1.0 codes, lossless partial rows, lookup and stream bounds.");
            Console.WriteLine("PASS integer rotation, six-bit planes, blocked NVFP4 and marker bounds.");
        }
        finally { root.Delete(true); }
    }

    private static async Task InvalidMarkersAsync(string path, CancellationToken ct)
    {
        foreach (var json in new[]
        {
            """{"format":"int8_tensorwise","format":"int8_tensorwise"}""",
            """{"format":"int8_tensorwise","convrot":true,"params":{"convrot":false}}""",
            """{"format":"int8_tensorwise","convrot":true,"convrot_groupsize":8}""",
            """{"format":"int8_tensorwise","convrot":true,"convrot_groupsize":256}""",
            """{"format":"int8_tensorwise","convrot":"true"}""",
            """{"format":"int8_tensorwise","unknown":1}""",
            """{"format":"nvfp4"}""",
            new string(' ', 513)
        })
        {
            var payload = Encoding.UTF8.GetBytes(json);
            await File.WriteAllBytesAsync(path, payload, ct);
            var marker = new WeightSlice("module.comfy_quant", path, 0, payload.Length, "U8", [payload.Length]);
            await ExpectFailureAsync(() =>
            {
                _ = ProjectionMarker.Rotation(marker, "int8_tensorwise", 64);
                return Task.CompletedTask;
            });
        }
    }

    private static async Task ProjectionRowsAsync(string directory, ProjectionEncoding encoding, CancellationToken ct)
    {
        const string prefix = "blocks.0.attn.qkv_proj";
        const string key = prefix + ".weight";
        const int rows = 257, width = 64;
        var tensors = new List<WeightSlice>();
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void Add(string name, string type, long[] shape, byte[] payload)
        {
            name = prefix + "." + name;
            tensors.Add(new(name, "", 0, payload.Length, type, shape));
            payloads.Add(name, payload);
        }
        byte[] channels = Enumerable.Repeat(.5f, rows).SelectMany(x => BitConverter.GetBytes(x)).ToArray();
        switch (encoding)
        {
            case ProjectionEncoding.Int8:
                Add("weight", "I8", [rows, width], Enumerable.Repeat(new byte[] { 3, 7, 252, 9 }, rows * width / 4)
                    .SelectMany(x => x).ToArray());
                Add("weight_scale", "F32", [rows, 1], channels);
                AddMarker("""{"format":"int8_tensorwise","params":{"convrot":true,"convrot_groupsize":4}}""");
                break;
            case ProjectionEncoding.SixBit:
                var row = Enumerable.Repeat(new byte[] { 0x73, 0x9c }, width / 4).SelectMany(x => x)
                    .Concat(Enumerable.Repeat((byte)0x9a, width / 4)).ToArray();
                Add("weight", "I8", [rows, row.Length], Enumerable.Repeat(row, rows).SelectMany(x => x).ToArray());
                Add("weight_s_rel", "F8_E4M3", [rows, width / 32], Enumerable.Repeat((byte)56, rows * 2).ToArray());
                Add("weight_s_channel", "F32", [rows], channels);
                AddMarker("""{"format":"w6a8_int8","group_size":32,"convrot_groupsize":4}""");
                break;
            case ProjectionEncoding.TensorCore:
                var scales = new byte[384 * 4];
                for (int tile = 0, i = 0; tile < 3; ++tile)
                    for (int lane = 0; lane < 32; ++lane)
                        for (int part = 0; part < 4; ++part)
                            for (int g = 0; g < 4; ++g)
                                scales[i++] = (byte)(56 + 8 * Power(tile * 128 + part * 32 + lane, g));
                Add("weight", "U8", [rows, width / 2], Enumerable.Repeat((byte)0x2c, rows * width / 2).ToArray());
                Add("weight_scale", "F8_E4M3", [384, 4], scales);
                Add("weight_scale_2", "F32", [], BitConverter.GetBytes(.5f));
                AddMarker("""{"format":"nvfp4"}""");
                break;
        }
        var original = tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        if (ProjectionCalibration.Packed(original, null, PackedVideoState.IsProjection) != encoding)
            throw new InvalidDataException("Incorrect packed layout.");
        original.Remove(prefix + ".comfy_quant");
        await ExpectFailureAsync(() =>
        {
            _ = ProjectionCalibration.Packed(original, null, PackedVideoState.IsProjection);
            return Task.CompletedTask;
        });
        var mapped = tensors.Select(t => t with { Name = CalibratedProjection.Name(t.Name, encoding) }).ToArray();
        await using (var stage = await StageArchive.CreateAsync(directory, mapped, 65536, ct))
        {
            for (int i = 0; i < tensors.Count; ++i)
                await stage.WriteAsync(mapped[i].Name, 0, payloads[tensors[i].Name], ct);
            stage.Complete();
        }
        var archive = new SafeTensorArchive(directory);
        var config = ProjectionCalibration.Describe("config.json", new { schema = 1 }, encoding);
        var index = new BlockMatrixIndex(archive.Tensors, JsonElement.Parse(config.Content!));
        using var reader = CalibratedRows.Open(archive, key, index.For(key)) ??
            throw new InvalidDataException("Missing row reader.");
        if (reader.Rows != rows || reader.Columns != width) throw new InvalidDataException("Invalid logical shape.");
        var data = new float[136 * width];
        reader.ReadRows(121, 136, data, ct);
        float[] rotated = [-.75f, 5.75f, .25f, 2.25f];
        for (int i = 0; i < data.Length; ++i)
        {
            float expected = encoding == ProjectionEncoding.TensorCore
                ? (i % 2 == 0 ? .5f : -1f) * (1 << Power(121 + i / width, i % width / 16)) : rotated[i % 4];
            if (data[i] != expected) throw new InvalidDataException($"Invalid {encoding} row value at {i}.");
        }
        void AddMarker(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            Add("comfy_quant", "U8", [bytes.Length], bytes);
        }
        static int Power(int r, int g) => (r + 2 * (r / 32) + r / 128 + g) % 4;
    }
}

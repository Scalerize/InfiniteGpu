using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Desktop.Services;

/// <summary>Exercise the installed pipeline entry point with a synthetic, offline checkpoint and no network capability.</summary>
internal static class PipelineProjectionCheck
{
    private const int Rows = 256;
    private const int Width = 3 * 16 * 16;
    private const long Workspace = 128L << 20;
    private const long Limit = 1024L << 20;

    internal static async Task RunAsync(long luid)
    {
        var gpu = new ProjectionAdapter(luid, 64L << 20, false);
        await RunOneAsync("CPU", null, Workspace, false);
        await RunOneAsync("no workspace", gpu, 0, false);
        await RunOneAsync("DirectX", gpu, Workspace, true);
        await RunOneAsync("automatic", gpu with { Automatic = true }, Workspace, null);
    }

    private static async Task RunOneAsync(string mode, ProjectionAdapter? projection, long workspace, bool? expectedGpu)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        using var worker = AppContainerWorker.StartPipeline(Limit);
        using var kill = ct.Register(worker.Stop);
        var errors = worker.Error.CopyToAsync(Stream.Null, ct);
        var directory = Directory.CreateDirectory(Path.Combine(worker.TempDirectory, "model"));
        WriteFixture(directory.FullName, worker.TempDirectory);
        var request = JsonSerializer.Serialize(new
        {
            threads = 1,
            projection,
            parameters = new
            {
                pipeline = new
                {
                    model = "test/projections", revision = new string('a', 40), pipeline = "image-feature-extraction",
                    modelBytes = directory.GetFiles().Sum(f => f.Length), inputs = Array.Empty<string>(),
                    outputs = Array.Empty<string>(), maxNewTokens = 1, runtime = "dotnet-pipelines-v1"
                },
                inputs = new { }, matrixWorkspaceBytes = workspace
            }
        }, JsonSerializerOptions.Web);
        await worker.Input.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), ct);
        await worker.Input.FlushAsync(ct);
        using var reader = new StreamReader(worker.Output);
        var line = await reader.ReadLineAsync(ct);
        await worker.Process.WaitForExitAsync(ct);
        await errors;
        if (worker.Process.ExitCode != 0 || line == null)
            throw new InvalidDataException($"Offline projection exited with {worker.Process.ExitCode:X8} ({mode}): {line}");
        using var response = JsonDocument.Parse(line);
        var result = response.RootElement;
        var values = result.GetProperty("json")[0];
        if (!result.GetProperty("ok").GetBoolean() || values.GetArrayLength() != Rows)
            throw new InvalidDataException("Incorrect pipeline output.");
        for (int i = 0; i < Rows; ++i)
            if (Math.Abs(values[i].GetSingle() - (i + 1) / 8f) > 1e-5)
                throw new InvalidDataException("Incorrect projection value.");
        var report = result.TryGetProperty("accelerator", out var usage)
            ? usage.Deserialize<ProjectionUsage>(JsonSerializerOptions.Web) : null;
        bool accelerated = report is { ForwardCalls: 1, BackwardCalls: 0, Recovered: false };
        if (expectedGpu.HasValue && expectedGpu.Value != accelerated ||
            report != null && (projection == null || workspace == 0 || report.Recovered ||
                report.ForwardCalls is < 0 or > 1 || report.BackwardCalls != 0 ||
                report.ReservedBytes > ProcessBudget.ProjectionBytes(Limit, Limit - workspace, projection.BudgetBytes)))
            throw new InvalidDataException($"Incorrect {mode} placement: {report}");
        Console.WriteLine($"PASS AppContainer {mode}, {Rows} exact values, " +
            $"GPU calls {report?.ForwardCalls ?? 0}, reserved {report?.ReservedBytes ?? 0} bytes.");
    }

    private static void WriteFixture(string directory, string root)
    {
        var shape = new ImageDimensions(3, 32, 32);
        var layers = new ImageLayers(shape,
        [
            new(ImageOperation.AveragePool, "", new(3, 16, 16), Size: new(2, 2), Stride: new(2, 2), Dilation: new(1, 1)),
            new(ImageOperation.Flatten, "", new(Width, 0, 0)),
            new(ImageOperation.Linear, "projection", new(Rows, 0, 0), "relu")
        ]);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        File.WriteAllText(Path.Combine(directory, "config.json"), JsonSerializer.Serialize(new
        {
            model_type = ImageLayers.Implementation, image_layers = layers
        }, options));
        // A 1 x 1 white RGB pixel. After resizing and normalization all three channels are one.
        File.WriteAllBytes(Path.Combine(root, "input.image"), Convert.FromHexString(
            "424D3A0000000000000036000000280000000100000001000000010018000000000004000000" +
            "00000000000000000000000000000000FFFFFF00"));
        float[] weights = new float[Rows * Width];
        for (int i = 0; i < Rows; ++i) weights[i * Width + i] = (i + 1) / 8f;
        string header = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["projection.weight"] = new { dtype = "F32", shape = new[] { Rows, Width },
                data_offsets = new[] { 0, weights.Length * sizeof(float) } }
        });
        var json = Encoding.UTF8.GetBytes(header.PadRight((header.Length + 7) & ~7));
        using var file = File.Create(Path.Combine(directory, "model.safetensors"));
        file.Write(BitConverter.GetBytes((long)json.Length));
        file.Write(json);
        file.Write(MemoryMarshal.AsBytes(weights.AsSpan()));
    }
}

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed class FrontendProbe(Guid taskId, int batches)
{
    private sealed record Result(string Name, int[] Shape, string Sha256);
    private readonly List<Result> _expected = [];

    public void Add(string name, int[] shape, float[] values) =>
        _expected.Add(new Result(name, shape, Convert.ToHexStringLower(
            SHA256.HashData(MemoryMarshal.AsBytes(values.AsSpan())))));

    private static string ProbePath([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "verify-ui.mjs");

    internal async Task VerifyAsync(Uri api, int storagePort, string token, CancellationToken ct)
    {
        var helper = ProbePath();
        if (!File.Exists(helper)) throw new FileNotFoundException("Run the UI probe from the test project build.");
        var info = new ProcessStartInfo("node")
        {
            ArgumentList = { "--experimental-strip-types", helper },
            RedirectStandardInput = true, CreateNoWindow = true, UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(helper)!
        };
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start the UI probe.");
        try
        {
            var input = new { api, storagePort, taskId, batches, token, expected = _expected };
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(input, JsonSerializerOptions.Web));
            child.StandardInput.Close();
            await child.WaitForExitAsync(ct);
            if (child.ExitCode != 0) throw new InvalidOperationException("The TypeScript result check failed.");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
    }
}

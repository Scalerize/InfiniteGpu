using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Pipelines.Runtime;

/// <summary>Capture the worker request and its expected outputs for replay inside AppContainer.</summary>
internal static class OfflineStageReference
{
    internal static void Save(string work, PipelineRequest request, PipelineReply reply, string? export = null)
    {
        string destination = export ?? work;
        var json = JsonSerializerOptions.Web;
        File.WriteAllBytes(Path.Combine(destination, "request.json"), JsonSerializer.SerializeToUtf8Bytes(request, json));
        if (reply.Format is "wav" or "ply" or "json" or "mp4" or "png")
        {
            using var stream = File.OpenRead(Path.Combine(work, "result.bin"));
            string key = reply.Format == "wav" ? "pcm" : reply.Format;
            File.WriteAllBytes(Path.Combine(destination, $"expected.{key}.sha256"), SHA256.HashData(stream));
        }
        else if (reply.Format != "igpa")
            File.WriteAllBytes(Path.Combine(destination, "expected.json"), JsonSerializer.SerializeToUtf8Bytes(reply, json));
        else if (reply.Windows is > 1)
            for (int i = 0; i < reply.Windows; ++i) SaveActivation($".{i}");
        else SaveActivation("");

        void SaveActivation(string part) =>
            File.Copy(Path.Combine(work, $"result{part}.bin"), Path.Combine(destination, $"expected{part}.activation"));
    }
}

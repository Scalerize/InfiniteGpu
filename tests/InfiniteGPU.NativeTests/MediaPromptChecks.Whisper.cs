using System.Security.Cryptography;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    // Match the same decoder against itself before and after splitting. Synthetic frames
    // remove microphone, speech recognition and machine-specific audio dependencies.
    internal static async Task WhisperTinyAsync(string source, CancellationToken ct)
    {
        VerifyFile(Path.Combine(source, "model.safetensors"), "7EBD0E69E78190FFE1438491FA05CC1F5C1AA3A4C4DB3BC1723ADBB551EA2395");
        VerifyFile(Path.Combine(source, "config.json"), "FFDCCEC4F3211F4C63310F2B7098F309FE70F3952CEDC5E4D11E43F5B2379B98");
        VerifyFile(Path.Combine(source, "tokenizer.json"), "27FC476BFE7F17299480BE2273FC0608E4D5A99ABA2AB5DEC5374B4482D1A566");
        set_num_threads(1);
        var fixture = Directory.CreateTempSubdirectory("ig-whisper-");
        try
        {
            string root = fixture.FullName;
            WriteFrames(root, ct);
            await ConditionalAsync([source, root, "en", "8", "3", "384,384", "--prefix-only"], ct);
            await ConditionalAsync([source, root, "-", "8", "4", "384,384,384", "--joined", "--prefix-only",
                "--stream", "--page", "4"], ct);
        }
        finally { fixture.Delete(true); }

        static void VerifyFile(string path, string expected)
        {
            using var stream = File.OpenRead(path);
            if (Convert.ToHexString(SHA256.HashData(stream)) != expected)
                throw new InvalidDataException($"Unexpected Whisper fixture {Path.GetFileName(path)}.");
        }

        static void WriteFrames(string directory, CancellationToken ct)
        {
            const int rows = 1500, width = 384, encoderEnd = 5;
            string[] digests =
            [
                "670B99120CEBFD4B0955E075B3A8FAD376F6CB85D987350D8D55038409EF7E04",
                "29CD56CC2C6433055E8B772B12986E599A10C04849879171D1E593076CC09F07"
            ];
            File.WriteAllBytes(Path.Combine(directory, "model.safetensors"), HubClient.CompactHeader([]));
            using var weights = new ModelWeights(new SafeTensorArchive(directory), ct);
            var limits = new PipelineRuntimeLimits();
            var job = new PipelineJob("test/whisper", "", "feature-extraction", 0, [], [], 1, PipelineBundle.Runtime, limits);
            PipelineStage[] stages = [new(0, encoderEnd, 0, 0), new(encoderEnd, 1, 0, 0)];
            var context = new StageContext(directory, directory, weights, new(job, [], new(stages, 0)), limits, ct);
            var data = new float[rows * width];
            for (int part = 0; part < digests.Length; part++)
            {
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i < data.Length; ++i)
                    data[i] = ((17 * i + 733 * part + 7 * (i / width)) % 101 - 50) * (1f / 64f);
                using var scope = NewDisposeScope();
                using (var output = new ActivationStream(context, true))
                    output.Write(tensor(data).reshape(1, rows, width));
                string path = Path.Combine(directory, $"input.{part}.activation");
                File.Move(context.OutputPath, path);
                VerifyFile(path, digests[part]);
            }
        }
    }
}

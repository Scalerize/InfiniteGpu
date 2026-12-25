using System.Buffers.Binary;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Speech;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        private async Task AudioUploadsAsync(Guid template, string? flac)
        {
            var pipeline = app.Services.GetRequiredService<IOptions<PipelineLimits>>().Value;
            int prefix = pipeline.MediaProbeKiB << 10;
            Require(prefix > 0);
            string route = $"/v1/templates/{template}";

            async Task<ModelRun> Upload(byte[] data, string extension = "wav")
            {
                var slot = new { field = "audio", extension };
                var ticket = await PostAsync(_restricted, route + "/inputs", 200, slot);
                var uploadId = await PutAsync(ticket, data);
                return new(new() { ["audio"] = JsonSerializer.SerializeToElement(new { uploadId }) }, Version: 1);
            }

            // The original RIFF length no longer matches the object. A bad block alignment and a
            // complete PNG uploaded as WAV must likewise fail before lease creation.
            var badAlignment = (byte[])Wave.Clone();
            badAlignment[32]++;
            foreach (var bytes in new[] { Wave[..^1], badAlignment, Image })
            {
                var invalid = await Upload(bytes);
                foreach (string endpoint in new[] { "/quotes", "/runs" })
                {
                    var error = await PostAsync(_restricted, route + endpoint, 422, invalid);
                    Require(error.GetProperty("error").GetString()?.Contains("Invalid audio file", StringComparison.Ordinal) == true);
                }
            }

            // A valid data chunk may lie outside the configured probe. Leave the final check
            // to the isolated reader and reserve the original duration limit for this request.
            var extended = new byte[Wave.Length + 8 + prefix];
            Wave.AsSpan(0, 36).CopyTo(extended);
            BinaryPrimitives.WriteInt32LittleEndian(extended.AsSpan(4), extended.Length - 8);
            "JUNK"u8.CopyTo(extended.AsSpan(36));
            BinaryPrimitives.WriteInt32LittleEndian(extended.AsSpan(40), prefix);
            Wave.AsSpan(36).CopyTo(extended.AsSpan(44 + prefix));
            var valid = await Upload(extended);
            var quote = await PostAsync(_restricted, route + "/quotes", 200, valid);
            Require(quote.GetProperty("quoteId").GetString() != null);
            Console.WriteLine("PASS signed audio uploads, bad type, alignment and truncation rejected on both routes, short probe accepted.");
            if (flac == null) return;

            var recording = await File.ReadAllBytesAsync(flac, ct);
            if (FlacHeader.Probe(recording, recording.Length, out var wave) != AudioProbeResult.Complete || wave.Frames == 0)
                throw new InvalidDataException("This upload check expects FLAC with a sample count.");
            await PostAsync(_restricted, route + "/quotes", 422, await Upload(Wave, "flac"));
            var item = await Upload(recording, "flac");
            quote = await PostAsync(_restricted, route + "/quotes", 200, item);
            var submitted = await PostAsync(_restricted, route + "/runs", 202,
                item with { QuoteId = quote.GetProperty("quoteId").GetString() });
            var id = submitted.GetProperty("taskId").GetGuid();
            var work = await ReceiveAsync(id);
            var job = Present(JsonSerializer.Deserialize<PipelineParameters>(work.Subtask.ParametersJson, JsonSerializerOptions.Web));
            Require(job.Pipeline.Limits?.CompressedAudioFrames == wave.Frames);
            await ReadAsProviderAsync(Present(job.Inputs["audio"].GetString()), recording);
            await CompleteAsync(work, new[] { new { tensorName = "text", payloadType = "Text", payload = "fixture" } }, false);
            await ResultsAsync(_restricted, id, 1);
            Console.WriteLine($"PASS FLAC upload, quote, run and provider file with {wave.Frames} reserved frames.");
        }
    }
}

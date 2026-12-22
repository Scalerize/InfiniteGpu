#if DISPATCH_REAL_PIPELINES
using System.Text.Json;

namespace InfiniteGPU.DispatchTests;

// Keep these examples aligned with PipelineTests/test_adapters.py. This suite passes the
// original media through the local upload API and verifies the final public response.
internal static class RealPipelineExamples
{
    // A solid red 192 x 192 PNG with a single indexed colour.
    private static readonly byte[] Red = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAMAAAADAAQMAAABoEv5EAAAAA1BMVEX/AAAZ4gk3AAAAHElE" +
        "QVR42u3BMQEAAADCoPVPbQ0PoAAAAADg1wASwAABzDtabAAAAABJRU5ErkJggg==");
    private static readonly string[] Labels = ["sine wave", "traffic", "shouting"];

    internal static (Dictionary<string, JsonElement> Inputs, string? Field, byte[]? Media) Example(
        string model, byte[]? speech)
    {
        var inputs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        const string question = "What color is the image?";
        switch (model)
        {
            case "minilm":
            case "vits":
                inputs["text"] = JsonSerializer.SerializeToElement("Hello, welcome to the test.");
                if (model == "minilm") inputs["other"] = inputs["text"];
                return (inputs, null, null);
            case "smolvlm":
                inputs["prompt"] = JsonSerializer.SerializeToElement(question);
                return (inputs, "image", Red);
            case "blip":
            case "vilt":
                inputs["question"] = JsonSerializer.SerializeToElement(model == "blip" ? question :
                    string.Concat(Enumerable.Repeat("What color? ", 60)));
                return (inputs, "image", Red);
            case "layoutlm":
                inputs["question"] = JsonSerializer.SerializeToElement("What is the invoice number?");
                inputs["word_boxes"] = Invoice();
                return (inputs, null, null);
            case "clap":
                inputs["labels"] = JsonSerializer.SerializeToElement(Labels);
                return (inputs, "audio", Tone());
            case "whisper":
            case "parakeet":
                return (inputs, "audio", Present(speech));
            default:
                throw new ArgumentOutOfRangeException(nameof(model));
        }
    }

    private static JsonElement Invoice()
    {
        string[] words = ["Invoice", "number:", "12345", "Date", "2026", "Total", "USD", "42"];
        return JsonSerializer.SerializeToElement(words.Select((word, i) =>
        {
            int x = 40 + 100 * (i % 3), y = 30 + 110 * (i / 3);
            return new object[] { word, new[] { x, y, x + 80, y + 75 } };
        }));
    }

    private static byte[] Tone()
    {
        const int rate = 16000, samples = rate * 2, bytes = samples * sizeof(short);
        using var buffer = new MemoryStream(44 + bytes);
        using var writer = new BinaryWriter(buffer);
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // Mono
        writer.Write(rate);
        writer.Write(rate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        for (int i = 0; i < samples; i++)
            writer.Write((short)(12000 * Math.Sin(i * (440 * Math.Tau / rate))));
        return buffer.ToArray();
    }

    internal static void Verify(string model, JsonElement value, ExecutionMetricsDto metrics, int limit)
    {
        switch (model)
        {
            case "minilm":
                Require(value.GetProperty("score").GetDouble() > .99);
                break;
            case "smolvlm":
                Require(!string.IsNullOrWhiteSpace(value.GetString()));
                break;
            case "blip":
            case "vilt":
                Require(string.Equals(value.GetProperty("answer").GetString(), "red", StringComparison.OrdinalIgnoreCase));
                if (model == "blip")
                    Require(metrics.InputUnits > 0 && metrics.OutputUnits > 0 && metrics.OutputUnits <= limit);
                else
                    Require(metrics.InputUnits == 40 && value.GetProperty("score").GetDouble() is >= 0 and <= 1);
                break;
            case "layoutlm":
                Require(value.GetProperty("answer").GetString() == "12345" &&
                    value.GetProperty("start").GetInt32() == 2 && value.GetProperty("end").GetInt32() == 2);
                break;
            case "clap":
                var scores = value.EnumerateArray().Select(entry => entry.GetProperty("score").GetDouble()).ToArray();
                Require(scores.Length == Labels.Length && scores.All(score => score is >= 0 and <= 1));
                Require(scores.SequenceEqual(scores.OrderDescending()) && Math.Abs(scores.Sum() - 1) < .00001);
                Require(value[0].GetProperty("label").GetString() == "sine wave");
                Require(Labels.ToHashSet(StringComparer.Ordinal).SetEquals(
                    value.EnumerateArray().Select(entry => Present(entry.GetProperty("label").GetString()))));
                break;
            case "whisper":
            case "parakeet":
                var transcript = Present(value.GetString());
                Require(transcript.Contains("hello", StringComparison.OrdinalIgnoreCase));
                if (model == "parakeet") Require(transcript.Contains("test", StringComparison.OrdinalIgnoreCase));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(model));
        }
    }
}
#endif

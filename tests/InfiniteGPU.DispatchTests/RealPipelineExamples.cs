#if DISPATCH_REAL_PIPELINES
using System.Text.Json;
using InfiniteGPU.Compute.Speech;

namespace InfiniteGPU.DispatchTests;

// This suite passes the
// original media through the local upload API and verifies the final public response.
internal static class RealPipelineExamples
{
    // A solid red 192 x 192 PNG with a single indexed colour.
    private static readonly byte[] Red = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAMAAAADAAQMAAABoEv5EAAAAA1BMVEX/AAAZ4gk3AAAAHElE" +
        "QVR42u3BMQEAAADCoPVPbQ0PoAAAAADg1wASwAABzDtabAAAAABJRU5ErkJggg==");
    private static readonly string[] Labels = ["human speech", "traffic", "shouting"];

    internal static (Dictionary<string, JsonElement> Inputs, string? Field, byte[]? Media) Example(
        string model, byte[]? speech)
    {
        var inputs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        const string question = "What color is the image?";
        switch (model)
        {
            case "sd":
            case "sd-edit":
                inputs["prompt"] = JsonSerializer.SerializeToElement("A red circle rolling on a wooden table.");
                return model == "sd" ? (inputs, null, null) : (inputs, "image", Red);
            case "svd":
                return (inputs, "image", Red);
            case "wan":
            case "wan-image":
                inputs["prompt"] = JsonSerializer.SerializeToElement("A red circle rolling on a wooden table.");
                return model == "wan" ? (inputs, null, null) : (inputs, "image", Red);
            case "mask":
                inputs["text"] = JsonSerializer.SerializeToElement("Paris is the capital of [MASK].");
                return (inputs, null, null);
            case "similarity":
            case "paraphrase":
                inputs["text"] = JsonSerializer.SerializeToElement("The train to Paris leaves at eight.");
                inputs["other"] = JsonSerializer.SerializeToElement("At eight o'clock the train departs for Paris.");
                return (inputs, null, null);
            case "reviews":
                inputs["text"] = JsonSerializer.SerializeToElement("Ce produit est excellent, je suis ravi de mon achat. Je le recommande sans hésiter !");
                return (inputs, null, null);
            case "distil":
                inputs["text"] = JsonSerializer.SerializeToElement("I loved the performance. It was wonderful.");
                return (inputs, null, null);
            case "siglip":
                if (Environment.GetEnvironmentVariable("INFINITEGPU_SIGLIP_COCO") is { } reference)
                {
                    inputs["labels"] = JsonSerializer.SerializeToElement(new[] { "a photo of 2 cats", "a photo of 2 dogs" });
                    return (inputs, "image", File.ReadAllBytes(reference));
                }
                inputs["labels"] = JsonSerializer.SerializeToElement(new[] { "a red square", "a blue square", "a green square" });
                return (inputs, "image", Red);
            case "catsvit":
            case "seg":
            case "swin":
            case "depth":
            case "resnet":
            case "detr":
                return (inputs, "image", Environment.GetEnvironmentVariable("INFINITEGPU_COCO_CATS") is { } path
                    ? File.ReadAllBytes(path) : Red);
            case "vit":
                return (inputs, "image", Red);
            case "t5":
                inputs["text"] = JsonSerializer.SerializeToElement("translate English to French: Can you tell me where the train station is?");
                return (inputs, null, null);
            case "smolvideo2":
            case "smolvideo":
                inputs["prompt"] = JsonSerializer.SerializeToElement("What color is the moving circle?");
                return (inputs, "video", VideoFixture.Bytes());
            case "videomae":
                return (inputs, "video", VideoFixture.Bytes());
            case "xclip":
                inputs["labels"] = JsonSerializer.SerializeToElement(new[] { "a red ball", "a dog", "a car" });
                return (inputs, "video", VideoFixture.Bytes());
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
                return (inputs, "audio", Present(speech));
            case "ast":
            case "speech":
            case "wav2vec":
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

    internal static void Verify(string model, JsonElement value, ExecutionMetricsDto metrics, int limit, bool longSpeech)
    {
        if (longSpeech)
        {
            string text = Present(value.GetString());
            int first = text.IndexOf("welcome", StringComparison.OrdinalIgnoreCase);
            int middle = text.IndexOf("river", StringComparison.OrdinalIgnoreCase);
            int last = text.LastIndexOf("evening", StringComparison.OrdinalIgnoreCase);
            Require(first >= 0 && middle > first && last > middle);
        }
        switch (model)
        {
            case "smolvideo2":
            case "speech":
                Require(!string.IsNullOrWhiteSpace(value.GetString()));
                break;
            case "mask":
                Require(value.GetArrayLength() == 5 && value[0].GetProperty("token_str").GetString() == "france" &&
                    value[0].GetProperty("token").GetInt32() == 2605);
                break;
            case "swin":
                Require(value.GetArrayLength() == 5 && value[0].GetProperty("score").GetDouble() is > 0 and <= 1);
                if (Environment.GetEnvironmentVariable("INFINITEGPU_COCO_CATS") != null)
                    Require(Present(value[0].GetProperty("label").GetString()).Contains("tabby", StringComparison.OrdinalIgnoreCase));
                break;
            case "similarity":
                Require(value.GetProperty("score").GetDouble() is >= -1 and <= 1);
                break;
            case "paraphrase":
                Require(value.GetProperty("score").GetDouble() is > .7 and <= 1);
                break;
            case "reviews":
                Require(value[0].GetProperty("label").GetString() == "5 stars");
                break;
            case "catsvit":
                Require(value.GetArrayLength() == 5 && value[0].GetProperty("score").GetDouble() is > 0 and <= 1);
                break;
            case "distil":
                Require(value.GetRawText().Contains("POSITIVE", StringComparison.Ordinal));
                break;
            case "wav2vec":
                Require(Present(value.GetString()).Contains("welcome", StringComparison.OrdinalIgnoreCase));
                break;
            case "ast":
                Require(value.GetArrayLength() > 0 && value[0].GetProperty("score").GetDouble() is > 0 and <= 1);
                break;
            case "detr":
                Require(value.ValueKind == JsonValueKind.Array);
                if (Environment.GetEnvironmentVariable("INFINITEGPU_COCO_CATS") != null)
                {
                    var cats = value.EnumerateArray().Where(o => o.GetProperty("label").GetString() == "cat")
                        .OrderBy(o => o.GetProperty("box").GetProperty("xmin").GetInt32()).ToArray();
                    Require(cats.Length == 2 && cats.All(c => c.GetProperty("score").GetDouble() > .99) &&
                        Math.Abs(cats[0].GetProperty("box").GetProperty("xmin").GetInt32() - 13) <= 4 &&
                        Math.Abs(cats[1].GetProperty("box").GetProperty("xmin").GetInt32() - 345) <= 4);
                }
                break;
            case "videomae":
            case "resnet":
            case "vit":
                Require(value.GetArrayLength() == 5 && value[0].GetProperty("score").GetDouble() is > 0 and <= 1);
                break;
            case "t5":
                Require(Present(value.GetString()).Contains("gare", StringComparison.OrdinalIgnoreCase));
                break;
            case "smolvideo":
                Require(Present(value.GetString()).Contains("red", StringComparison.OrdinalIgnoreCase));
                break;
            case "siglip":
                if (Environment.GetEnvironmentVariable("INFINITEGPU_SIGLIP_COCO") != null)
                {
                    // Same COCO JPEG and captions as the upstream SigLIP integration test.
                    Require(value.GetArrayLength() == 2 && value[0].GetProperty("label").GetString() == "a photo of 2 cats");
                    Require(Math.Abs(value[0].GetProperty("score").GetDouble() - .31937) < .001);
                    Require(Math.Abs(value[1].GetProperty("score").GetDouble() - .000032463) < .000001);
                    break;
                }
                Require(value.GetArrayLength() == 3 && value[0].GetProperty("label").GetString() == "a red square" &&
                    value.EnumerateArray().All(item => item.GetProperty("score").GetDouble() is >= 0 and <= 1));
                break;
            case "xclip":
                Require(value.GetArrayLength() == 3 && Math.Abs(value.EnumerateArray().Sum(x => x.GetProperty("score").GetDouble()) - 1) < 1e-5);
                break;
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
                Require(value[0].GetProperty("label").GetString() == "human speech");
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

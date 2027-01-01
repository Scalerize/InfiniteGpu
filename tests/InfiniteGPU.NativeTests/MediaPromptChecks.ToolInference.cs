using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;
using SkiaSharp;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    // One ordinary requester prompt, an optional function and a known image.
    // The test never executes the response as code or contacts a tool server.
    private const string ToolChat = """
        <|im_start|>system
        # Tools

        You have access to the following functions:

        <tools>
        {"type":"function","function":{"name":"report_color","parameters":{"type":"object","properties":{"color":{"type":"string","enum":["red","green","blue"]}},"required":["color"],"additionalProperties":false},"description":"Report the dominant color of the supplied image."}}
        </tools>

        To request a function, reply only with one or more complete calls in this format:

        <tool_call>
        <function=example_function_name>
        <parameter=example_parameter_1>
        value_1
        </parameter>
        </function>
        </tool_call>

        Include all required parameters. Write string values directly and other values as JSON. For an ordinary answer, respond normally without tool tags.
        Call at most one function.<|im_end|>
        <|im_start|>user
        <|vision_start|><|image_pad|><|vision_end|>Use report_color to report the dominant color in this image. First reply with the function call only. After you receive its result, reply with only the receipt number.<|im_end|>
        <|im_start|>assistant
        <think>

        </think>
        """ + "\n\n";

    internal static async Task ToolInferenceAsync(string[] args)
    {
        if (args is ["--prepare", var output])
        {
            if (Directory.Exists(output) || File.Exists(output)) throw new ArgumentException("Expected a fresh output directory.");
            PrepareToolImage(Directory.CreateDirectory(output).FullName);
            Console.WriteLine("Prepared a red PNG and one rendered image tool prompt. No model was run.");
            return;
        }
        if (args is not [var source, .. var options] || options is not ([] or ["--video" or "--text"]) || !Directory.Exists(source))
            throw new ArgumentException("Expected an offline Qwen3.5-0.8B checkpoint directory [--video|--text] or --prepare <fresh directory>.");
        bool video = options is ["--video"], text = options is ["--text"];
        set_num_threads(1);

        MediaToolChecks.Pinned(source);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var ct = limit.Token;
        const string filename = "model.safetensors-00001-of-00001.safetensors";
        await using (var file = File.OpenRead(Path.Combine(source, filename)))
        {
            if (file.Length != 1746942600 ||
                Convert.ToHexString(await SHA256.HashDataAsync(file, ct)) !=
                    "04B1C301231DD422B8860DB31311AB2721511346A32CB1E079C4C4E5F1FE4696")
                throw new InvalidDataException("Expected Qwen/Qwen3.5-0.8B at 2fc06364715b967f1860aea9cf38778875588b17.");
        }

        // Local fixture transport serves only the given checkpoint. ProjectAsync
        // checks the single-pass projection against a two-stage indexed execution.
        string task = video ? "video-text-to-text" : text ? "text-generation" : "image-text-to-text";
        const int outputLimit = 64;
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-MediaTool-");
        try
        {
            var root = temp.FullName;
            string projection = Path.Combine(root, "projection");
            if (!text)
            {
                string input = video ? PrepareToolClip(root) : PrepareToolImage(root);
                await ProjectAsync([source, task, input, projection, "2", "32", "1", "--indexed"], ct);
            }
            using var hub = new HubClient(new RepositoryFixture(source));
            var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
            var revision = bundle.Decoder ?? throw new InvalidDataException("No paired language decoder.");
            var config = revision.Config;
            if (!config.IsEnd(248046) || !config.IsEnd(248044)) throw new InvalidDataException("Missing chat terminator.");
            if (!bundle.Supports(task)) throw new InvalidDataException("This checkpoint does not support the requested operation.");
            var grid = bundle.Network!.GridPrompt!;
            var layout = MediaLayout.ForGrid(grid, video, bundle.Markers) with { ToolChat = !text };
            MediaFile[] files = text ? [] : StageMedia(root, ProjectionFiles(projection));
            string chat = ToolChat.ReplaceLineEndings("\n");
            if (video) chat = chat.Replace("<|image_pad|>", "<|video_pad|>").Replace("image", "video");
            if (text) chat = chat.Replace("<|vision_start|><|image_pad|><|vision_end|>", "The flag is blue. ")
                .Replace("image", "flag");
            var prompt = MediaPrompt.Create(layout, chat, files);
            await File.WriteAllBytesAsync(Path.Combine(root, "tokenizer.json"), await hub.TokenizerAsync(revision, ct), ct);
            string response = await ToolTurnAsync(hub, revision, source, root, prompt, outputLimit, ct);
            string color = video ? "green" : text ? "blue" : "red";
            string expected = $"<tool_call>\n<function=report_color>\n<parameter=color>\n{color}\n</parameter>\n</function>\n</tool_call>";
            if (response != expected) throw new InvalidDataException($"Unexpected media tool call: {response}");
            Console.WriteLine($"PASS real local {task} Qwen3.5-0.8B report_color({color}), verified EOS.");

            // Created only after the call has been validated. A fresh decoder and
            // the original projection must reproduce this otherwise unknown result.
            string receipt = RandomNumberGenerator.GetInt32(10000000, 100000000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var continuation = prompt with
            {
                Text = chat + response + "<|im_end|>\n<|im_start|>user\n<tool_response>\n" +
                    "{\"receipt\":" + receipt + "}\n</tool_response><|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n"
            };
            string answer = await ToolTurnAsync(hub, revision, source, root, continuation, 24, ct);
            if (answer != receipt) throw new InvalidDataException($"Expected receipt {receipt}, got {answer}.");
            Console.WriteLine($"PASS {task} tool continuation, exact new receipt {receipt}, verified EOS.");
        }
        finally { temp.Delete(true); }
    }

    private static async Task<string> ToolTurnAsync(HubClient hub, HubRevision revision, string source, string root,
        MediaPrompt prompt, int outputLimit, CancellationToken ct)
    {
        const int chunk = 96;
        var config = revision.Config;
        var lookup = new Workload(prompt.Layout.Positions, 1, InferenceOnly: true)
            { LeaderMediaFileBytes = prompt.Files.Sum(f => f.Bytes) };
        var first = new StageDefinition(config, lookup, new(0, 1));
        var media = prompt.Files.Length == 0 ? null : MediaInput.Describe(first, prompt);
        using var plain = media == null ? new DecoderTokenizer(root, root) : null;
        int[] ids;
        if (plain != null) ids = plain.Encode(prompt.Text);
        else
        {
            using var tokenizer = new ProjectedPromptTokenizer(root, first, [media!], ct);
            ids = tokenizer.Encode(prompt.Text);
        }

        var work = new Workload(checked(ids.Length + outputLimit - 1), chunk, InferenceOnly: true,
            WeightBytes: config.Dtype == "bfloat16" ? 2 : 4, Frames: outputLimit,
            ReturnToEmbedding: config.Shape.Tied, SourceWeightBytes: config.SourceWeightBytes)
            { StreamWeights = true, LeaderMediaFileBytes = media?.Bytes ?? 0 }.WithTokenizer(revision.VocabularyBytes, 16);
        var definition = new StageDefinition(config, work, new(0, config.NumHiddenLayers));
        using var projected = media == null ? null : new ProjectedPromptTokenizer(root, definition, [media], ct);
        IDecoderTokenizer reader = (IDecoderTokenizer?)plain ?? projected!;
        if (!reader.Encode(prompt.Text).SequenceEqual(ids)) throw new InvalidDataException("Prompt changed.");
        var slices = await LocalWeightsAsync(hub, revision, new SafeTensorArchive(source), definition, [], ct);
        var stage = new DecoderStage(definition, new Union(slices), definition.PeakBytes);
        await using var pipeline = new DecoderPipeline([stage]);
        projected?.Attach(stage);
        var generated = new List<int>(outputLimit);
        var watch = Stopwatch.StartNew();
        int? end = null;
        await foreach (var token in pipeline.GenerateBatchAsync([ids], outputLimit, ct))
        {
            if (token.Final && config.IsEnd(token.Token.Id)) end = token.Token.Id;
            else generated.Add(token.Token.Id);
        }
        using var process = Process.GetCurrentProcess();
        string response = reader.Decode(generated).Trim().ReplaceLineEndings("\n");
        Console.WriteLine($"{ids.Length} prompt, {generated.Count} response, EOS {end?.ToString() ?? "missing"}, " +
            $"{watch.Elapsed.TotalSeconds:F2}s, peak {process.PeakWorkingSet64 >> 20} MiB.");
        if (end == null) throw new InvalidDataException("A length-limited response cannot authorize a tool.");
        return response;
    }

    private static string PrepareToolClip(string root)
    {
        string clip = Path.Combine(root, "green.mp4");
        using var writer = new OpenCvSharp.VideoWriter(clip, OpenCvSharp.FourCC.FromFourChars('m', 'p', '4', 'v'),
            4, new OpenCvSharp.Size(128, 128));
        if (!writer.IsOpened()) throw new InvalidOperationException("MP4 encoder unavailable.");
        using var data = new OpenCvSharp.Mat(128, 128, OpenCvSharp.MatType.CV_8UC3);
        for (int i = 0; i < 8; i++)
        {
            data.SetTo(new OpenCvSharp.Scalar(0, 255, 0));
            OpenCvSharp.Cv2.Circle(data, new OpenCvSharp.Point(12 + i * 14, 64), 8, new OpenCvSharp.Scalar(0, 100, 0), -1);
            writer.Write(data);
        }
        return clip;
    }

    private static string PrepareToolImage(string root)
    {
        string image = Path.Combine(root, "red.png");
        using var bitmap = new SKBitmap(128, 128);
        bitmap.Erase(SKColors.Red);
        using (var file = File.Create(image)) bitmap.Encode(file, SKEncodedImageFormat.Png, 100);
        File.WriteAllText(Path.Combine(root, "prompt.txt"), ToolChat.ReplaceLineEndings("\n"));
        return image;
    }
}

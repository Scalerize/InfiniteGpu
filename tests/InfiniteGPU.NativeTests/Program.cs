using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Speech;

if (args is ["tensor-parallel"])
{
    await TensorParallelChecks.VerifyAsync();
    return;
}

if (args is ["tensor-sections"])
{
    await TensorSectionChecks.VerifyAsync();
    return;
}

if (args is ["delta-ple-phases", .. var deltaPhaseOptions])
{
    await WeightPhaseChecks.DeltaAsync(deltaPhaseOptions.SingleOrDefault(), CancellationToken.None);
    return;
}

if (args is ["byte-level-tokens", var tokenizerFolder, .. var variants])
{
    await ByteLevelChecks.VerifyAsync(tokenizerFolder, variants.SingleOrDefault());
    return;
}

if (args is ["relative-scores", .. var scoreOptions])
{
    TorchSharp.torch.set_num_threads(1);
    using var mode = TorchSharp.torch.inference_mode();
    RelativeScoreChecks.Verify();
    if (scoreOptions is [var length, var rows, var heads, var width, var repeats])
        RelativeScoreChecks.Measure(int.Parse(length), int.Parse(rows), int.Parse(heads), int.Parse(width), int.Parse(repeats));
    return;
}

if (args is ["position-rows", .. var positionOptions])
{
    PositionTableChecks.Verify(positionOptions.Contains("--large"));
    await PositionTableChecks.VerifyTransfersAsync(CancellationToken.None);
    return;
}

if (args is ["paired-vocabulary", .. var vocabularyArgs])
{
    await PairedVocabularyChecks.VerifyAsync(vocabularyArgs, CancellationToken.None);
    return;
}

if (args is ["sequence-routing", var sequencePath, .. var routeOptions])
{
    await TransferAudit.VerifySequenceAsync(sequencePath, routeOptions, CancellationToken.None);
    return;
}

if (args is ["conditional-text", .. var textConditional])
{
    await ConditionalTextChecks.VerifyAsync(textConditional, CancellationToken.None);
    return;
}
if (args is ["whisper-tiny", var whisperSource])
{
    await MediaPromptChecks.WhisperTinyAsync(whisperSource, CancellationToken.None);
    return;
}
if (args is ["conditional-checks", .. var conditionalArgs])
{
    await MediaPromptChecks.ConditionalAsync(conditionalArgs, CancellationToken.None);
    return;
}

if (args is ["short-attention", var attentionRuns, var attentionThreads])
{
    ShortAttentionBench.Verify(int.Parse(attentionRuns), int.Parse(attentionThreads));
    return;
}

if (args is ["normalization-bench", var rmsRuns, var rmsThreads])
{
    NormalizationBench.Verify(int.Parse(rmsRuns), int.Parse(rmsThreads));
    return;
}

if (args is ["trace-decoder", var traceSource, var traceText])
{
    await QuantizedDecoderReference.TraceAsync(traceSource, traceText);
    return;
}

if (args is ["gguf-encoder", var encoderRepository])
{
    await GgufEncoderChecks.VerifyAsync(encoderRepository, CancellationToken.None);
    return;
}

if (args is ["frequency-reference", var frequencyModel])
{
    await QuantizedDecoderReference.CheckScalingAsync(frequencyModel);
    return;
}

if (args is ["quantized-reference", var referenceModel, var referencePrompt, var tokensToCheck])
{
    await QuantizedDecoderReference.CheckAsync(referenceModel, referencePrompt, int.Parse(tokensToCheck));
    return;
}

if (args is ["variable-placement", var report, .. var baseline])
{
    VariablePlacementChecks.Run(report, baseline.SingleOrDefault());
    return;
}

if (args is ["media-budget", var budgetPath, var budgetHeaders, var budgetTask, var budgetSettings,
    var budgetContext, var budgetCache, .. var budgetCapacities])
{
    int outputs = 64;
    if (budgetCapacities is ["--tokens", var outputLength, .. var memoryLimits])
    {
        outputs = int.Parse(outputLength);
        budgetCapacities = memoryLimits;
    }
    MediaPromptChecks.Budget(budgetPath, budgetHeaders, budgetTask, budgetSettings, int.Parse(budgetContext),
        int.Parse(budgetCache), budgetCapacities.Select(int.Parse).ToArray(), outputs);
    return;
}

if (args is ["stage-cache", var cacheModel, var cacheFirst, var cacheCount, .. var readers])
{
    await WeightPhaseChecks.StageCacheAsync(cacheModel, int.Parse(cacheFirst), int.Parse(cacheCount),
        readers.Select(int.Parse).ToArray(), CancellationToken.None);
    return;
}

if (args is ["phase-budget", var phaseCheckpoint, .. var phaseHeaders])
{
    await WeightPhaseChecks.BudgetAsync(phaseCheckpoint, phaseHeaders.SingleOrDefault(), CancellationToken.None);
    return;
}

if (args is ["weight-phases", var phasePath, var phaseTokens, var phaseSteps, .. var phaseOptions])
{
    int rows = Array.IndexOf(phaseOptions, "--rows");
    long? allowance = rows < 0 ? null : long.Parse(phaseOptions[rows + 1]);
    await WeightPhaseChecks.RunAsync(phasePath, int.Parse(phaseTokens), int.Parse(phaseSteps),
        phaseOptions.Contains("--inject"), phaseOptions.Contains("--repeat"), phaseOptions.Contains("--routes"),
        allowance, phaseOptions.Contains("--traffic"), CancellationToken.None);
    return;
}

if (args is ["media-partial-cache", var cacheSnapshot, var cacheHeaders, var cacheTask, var cachePrefix, var cacheLayers])
{
    await MediaPromptChecks.PartialCacheAsync(cacheSnapshot, cacheHeaders, cacheTask, cachePrefix,
        int.Parse(cacheLayers), CancellationToken.None);
    return;
}

if (args is ["media-prefix", var snapshotPath, var headerPath, var weightsPath, var prefixTask, var projection, var layers])
{
    await MediaPromptChecks.PrefixAsync(snapshotPath, headerPath, weightsPath, prefixTask, projection, int.Parse(layers));
    return;
}

if (args is ["media-projection", var mediaSnapshot, var mediaHeaders, var mediaTask, var mediaInput, .. var mediaText])
{
    MediaPromptChecks.Replay(mediaSnapshot, mediaHeaders, mediaTask, mediaInput, mediaText.SingleOrDefault());
    return;
}

if (args is ["media-project", .. var projectionOptions])
{
    await MediaPromptChecks.ProjectAsync(projectionOptions, CancellationToken.None);
    return;
}

if (args is ["codebook-probe", .. var codebookOptions])
{
    await MediaPromptChecks.CodebookAsync(codebookOptions, CancellationToken.None);
    return;
}

if (args is ["media-decode", .. var mediaDecode])
{
    await MediaPromptChecks.DecodeAsync(mediaDecode);
    return;
}

if (args is ["--media-tools", .. var toolMedia])
{
    await MediaPromptChecks.ToolInferenceAsync(toolMedia);
    return;
}

if (args is ["media-tool-checks"] or ["media-tool-checks", _])
{
    MediaToolChecks.Run();
    if (args.Length == 2) MediaToolChecks.Pinned(args[1]);
    return;
}
if (args is ["media-prompt-checks", .. var mediaOptions])
{
    await MediaPromptChecks.RunAsync(mediaOptions);
    return;
}

if (args is ["media-fixtures", var mediaDestination])
{
    if (Directory.Exists(mediaDestination)) throw new ArgumentException("Expected a fresh export path.");
    var root = Directory.CreateDirectory(mediaDestination);
    HybridPipelineFixture.Write(root.CreateSubdirectory("plain").FullName, false);
    HybridPipelineFixture.Write(root.CreateSubdirectory("packed").FullName, true);
    MixedPrecisionChecks.WriteModel(root.CreateSubdirectory("gated"), true);
    HybridSpeechFixture.Write(root.CreateSubdirectory("voice").FullName, false);
    HybridSpeechFixture.Write(root.CreateSubdirectory("voice-tensor").FullName, false, singleLayer: true);
    return;
}

if (args is ["temporal-embedding-checks", .. var temporalOptions])
{
    await TemporalEmbeddingChecks.RunAsync(temporalOptions, CancellationToken.None);
    return;
}

if (args is ["encoder-operations"])
{
    await EncoderOperationChecks.RunAsync(CancellationToken.None);
    return;
}

if (args is ["sequence-classifier-checks", .. var sequenceOptions])
{
    await SequenceClassifierChecks.RunAsync(sequenceOptions, CancellationToken.None);
    return;
}

if (args is ["layer-checks"])
{
    await ImageLayerChecks.RunAsync();
    return;
}

if (args is ["grid-checks", .. var gridOptions])
{
    await MediaPromptChecks.GridAsync(gridOptions);
    return;
}

if (args is ["folded-patches", .. var foldArgs])
{
    await FoldedPatchChecks.RunAsync(foldArgs, CancellationToken.None);
    return;
}

if (args is ["hybrid-paths", .. var paths])
{
    await HybridPipelineChecks.RunAsync(paths, CancellationToken.None);
    return;
}

if (args is ["flax-cache" or "checkpoint-cache", var conversionSource, var conversionTask, var conversionFolder, .. var conversionInputs])
{
    await ConvertedCheckpointChecks.PipelineAsync(conversionSource, conversionTask, conversionFolder, conversionInputs.SingleOrDefault());
    return;
}

if (args is ["flax-checks" or "checkpoint-checks"] or ["flax-checks" or "checkpoint-checks", _])
{
    await ConvertedCheckpointChecks.RunAsync(args.Length == 2 ? args[1] : null);
    return;
}

if (args is ["hybrid-lora-checks"] or ["hybrid-lora-checks", _])
{
    await AdapterLayoutChecks.RunAsync(args.Length == 2 ? args[1] : null);
    return;
}

if (args is ["hybrid-text-checks"])
{
    await HybridTextChecks.RunAsync();
    return;
}

if (args is ["hybrid-code-checks"])
{
    HybridCodeChecks.Run();
    return;
}

if (args is ["hybrid-speech-checks", .. var speechOptions])
{
    await HybridSpeechChecks.RunAsync(speechOptions, CancellationToken.None);
    return;
}

if (args is ["hybrid-audio-checks", .. var hybridAudioOptions])
{
    HybridAudioChecks.Run(hybridAudioOptions);
    return;
}

if (args is ["conformer-checks", .. var conformerOptions])
{
    await ConformerChecks.RunAsync(conformerOptions, CancellationToken.None);
    return;
}

if (args is ["ctc-checks", .. var ctcOptions])
{
    await CtcChecks.RunAsync(ctcOptions, CancellationToken.None);
    return;
}

if (args is ["waveform-checks", var waveformSource, var waveformClip])
{
    await WaveformChecks.RunAsync(waveformSource, waveformClip, CancellationToken.None);
    return;
}

if (args is ["speech-head-checks", var speechSource, var speechWave])
{
    await SpeechEncoderChecks.RunAsync(speechSource, speechWave, CancellationToken.None);
    return;
}

if (args is ["audio-patch-checks", var recordedSpeech])
{
    AudioPatchChecks.Verify(recordedSpeech, CancellationToken.None);
    return;
}

if (args is ["audio-bounds"] or ["audio-bounds", _, _])
{
    AudioBoundaryChecks.Verify();
    SpeechPromptChecks.Verify();
    SourceLayoutChecks.Verify();
    if (args.Length == 3) FlacChecks.Verify(args[1], args[2]);
    return;
}

if (args is ["vocoder-bands", .. var vocoderArgs])
{
    VocoderPartitionChecks.Verify(vocoderArgs.SingleOrDefault());
    return;
}

if (args is ["codec-checks", .. var codecOptions])
{
    await CodecChecks.RunAsync(codecOptions, CancellationToken.None);
    return;
}

if (args is ["audio-text-checks", .. var contrastiveOptions])
{
    await AudioTextChecks.RunAsync(contrastiveOptions, CancellationToken.None);
    return;
}

if (args is ["acoustic-checks", .. var acousticOptions])
{
    await AcousticChecks.RunAsync(acousticOptions, CancellationToken.None);
    return;
}

if (args is ["delta-adapters", var deltaFolder, .. var deltaFlags])
{
    TorchSharp.torch.set_num_threads(1);
    await AdapterLayoutChecks.CheckAsync(new DirectoryInfo(deltaFolder), "delta", deltaFlags.Contains("--save"));
    return;
}

if (args is ["resident-storage"])
{
    await ResidentStorageChecks.VerifyAsync();
    return;
}

if (args is ["cpu-storage", var tensorKib, var matrixCount, var exactStorage])
{
    CpuStorageChecks.Measure(int.Parse(tensorKib), int.Parse(matrixCount), bool.Parse(exactStorage));
    return;
}

if (args is ["cpu-storage"])
{
    CpuStorageChecks.Verify();
    return;
}

if (args is ["sdpa-memory", var sdpaMode, var sdpaContext, var sdpaChunk, var sdpaThreads, .. var sdpaPrecision])
{
    AttentionMemoryChecks.Run(sdpaMode, int.Parse(sdpaContext), int.Parse(sdpaChunk), int.Parse(sdpaThreads),
        sdpaPrecision is ["bf16"]);
    return;
}

if (args is ["causal-convolution", var convolutionThreads])
{
    ConvolutionChecks.Verify(int.Parse(convolutionThreads));
    return;
}

if (args is ["tokenizer-windows"])
{
    TokenizerWindowChecks.Verify();
    return;
}

if (args is ["attention-masks"])
{
    DecoderMaskChecks.Verify();
    RollingAttentionChecks.Verify();
    return;
}

if (args is ["training-head", var headPath, var featureCount, var headThreads])
{
    TokenLossChecks.CheckCheckpoint(headPath, int.Parse(featureCount), int.Parse(headThreads));
    return;
}

if (args is ["training-loss"])
{
    TokenLossChecks.Verify();
    return;
}

if (args is ["training-loss", var reuseGradient, var batchRows, var vocabularySize])
{
    TokenLossChecks.Benchmark(bool.Parse(reuseGradient), int.Parse(batchRows), int.Parse(vocabularySize));
    return;
}

if (args is ["delta-vector", .. var vectorThreads])
{
    DeltaChecks.VectorBenchmark(int.Parse(vectorThreads.SingleOrDefault() ?? "1"));
    return;
}

if (args is ["delta-gradients"])
{
    DeltaChecks.Gradients();
    return;
}

if (args is ["delta-long", var deltaLong, var longPrompt, var longChunk])
{
    await DeltaChecks.LongAsync(deltaLong, int.Parse(longPrompt), int.Parse(longChunk), CancellationToken.None);
    return;
}

if (args is ["delta-storage-training", var deltaTrain])
{
    await DeltaChecks.TrainingAsync(deltaTrain, CancellationToken.None);
    return;
}

if (args is ["delta-checks", var deltaCheckpoint])
{
    await DeltaChecks.RunAsync(deltaCheckpoint, CancellationToken.None);
    return;
}

if (args is ["sentencepiece", .. var tokenizerOptions])
{
    await SentencePieceChecks.RunAsync(tokenizerOptions, CancellationToken.None);
    return;
}

if (args is ["adapter-stream"])
{
    await AdapterStreamCheck.RunAsync(CancellationToken.None);
    return;
}

if (args is ["packed-bench", var packedPath, var packedRepeats, var packedThreads, .. var packedOptions]
    && packedOptions.Length <= 1)
{
    PackedProjectionBench.Run(packedPath, int.Parse(packedRepeats), int.Parse(packedThreads),
        packedOptions.Length == 1 ? int.Parse(packedOptions[0]) : 1);
    return;
}

if (args is ["gguf", var inputPath, .. var details])
{
    await GgufChecks.PrintAsync(inputPath, details.Length == 0 ? null : long.Parse(details[0]),
        details.ElementAtOrDefault(1), CancellationToken.None);
    return;
}

if (args is ["survey-hub", var listFile, var reportDirectory, .. var surveyOptions])
{
    await HubSurvey.RunAsync(listFile, reportDirectory, surveyOptions, CancellationToken.None);
    return;
}

if (args is ["probe-hub", var settings, var id, var revision])
{
    await HubProbe.RunAsync(settings, id, revision, CancellationToken.None);
    return;
}

if (args is ["image-classifiers", .. var classifierOptions])
{
    await ImageClassificationChecks.RunAsync(classifierOptions, CancellationToken.None);
    return;
}

if (args is ["patch-detectors", .. var detectorOptions])
{
    await PatchDetectionChecks.RunAsync(detectorOptions, CancellationToken.None);
    return;
}

if (args is ["dual-attention", .. var dualAttentionOptions])
{
    await DualAttentionChecks.RunAsync(dualAttentionOptions, CancellationToken.None);
    return;
}

if (args is ["activation-read", .. var activationSizes])
{
    ActivationReaderChecks.Run(activationSizes.Length == 0 ? 0 : int.Parse(activationSizes.Single()));
    return;
}

if (args is ["lito-windows", .. var windowOptions])
{
    LiToWindowAudit.Run(windowOptions);
    return;
}

if (args is ["triplane", .. var planeOptions])
{
    if (planeOptions.Length == 0) await TriplaneChecks.TestAsync(CancellationToken.None);
    else await TriplaneChecks.ExportAsync(planeOptions, CancellationToken.None);
    return;
}

if (args is ["spatial-audit", .. var spatialOptions])
{
    await TransferAudit.VerifySpatialAsync(spatialOptions, CancellationToken.None);
    return;
}

if (args is ["hybrid-vision"])
{
    HybridVisionChecks.Run();
    return;
}

if (args is ["depth-images", .. var depthImageOptions])
{
    await DepthImageChecks.RunAsync(depthImageOptions, CancellationToken.None);
    return;
}

if (args is ["axial-images", .. var axialImageOptions])
{
    await AxialImageChecks.RunAsync(axialImageOptions, CancellationToken.None);
    return;
}

if (args is ["contrastive-vision", .. var contrastiveVisionOptions])
{
    await TransferAudit.VerifyContrastiveAsync(contrastiveVisionOptions, CancellationToken.None);
    return;
}

if (args is ["patch-video", .. var patchVideoOptions])
{
    await PatchVideoChecks.RunAsync(patchVideoOptions, CancellationToken.None);
    return;
}

if (args is ["recurrent-video", .. var videoOptions])
{
    await RecurrentVideoChecks.RunAsync(videoOptions, CancellationToken.None);
    return;
}

if (args is ["lito-checks", .. var litoOptions])
{
    LiToChecks.Run(litoOptions);
    return;
}

if (args is ["mixed-checks", .. var mixedOptions])
{
    MixedPrecisionChecks.Run(mixedOptions);
    return;
}

if (args is ["denoising", .. var denoisingArgs])
{
    await DenoisingChecks.RunAsync(denoisingArgs, CancellationToken.None);
    return;
}

if (args is ["flow-checks", .. var flowArgs])
{
    FlowChecks.Run(flowArgs);
    return;
}

if (args is ["spatial"])
{
    SpatialImageChecks.Verify();
    return;
}

if (args is ["audit", var snapshot, var count, .. var remote])
{
    await TransferAudit.VerifyAsync(snapshot, int.Parse(count), remote, CancellationToken.None);
    return;
}

if (args is ["prepare", var sourceRepository, var destination])
{
    await RepositoryFixture.PrepareAsync(sourceRepository, destination, CancellationToken.None);
    return;
}

if (args is ["descriptors", var payload, var description, var shapes])
{
    var descriptors = InfiniteGPU.Compute.Models.TorchStateDictionary.Read(File.ReadAllBytes(payload));
    File.WriteAllText(description, JsonSerializer.Serialize(descriptors.Description, new JsonSerializerOptions { WriteIndented = true }));
    File.WriteAllLines(shapes, descriptors.Tensors.Select(entry =>
        $"{entry.Key} {entry.Value.Storage.DType} [{string.Join(',', entry.Value.Dimensions)}] {entry.Value.Storage.Key}"));
    Console.WriteLine($"{descriptors.Tensors.Count} tensors, {descriptors.Tensors.Values.DistinctBy(v => v.Storage.Key).Sum(t => t.Storage.Count * t.Storage.Width)} bytes");
    return;
}

if (args is ["checkpoint-headers", .. var headerPaths] && headerPaths.Length > 0)
{
    await ConvertedCheckpointChecks.HeadersAsync(headerPaths);
    return;
}

if (args is ["archive", var archiveRoot])
{
    CheckpointChecks.VerifyTorch(archiveRoot);
    return;
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

var pronunciation = EnglishPronunciation.Convert("Hello, GPU 42!");
Require(pronunciation.StartsWith("həlˈoʊ, dʒiː piː juː", StringComparison.Ordinal), pronunciation);
var longText = string.Join(" ", Enumerable.Repeat("a", 1600));
Require(EnglishPronunciation.Convert(longText).Split(' ').Length == 1600, "Phonemizer truncated input.");
Require(SpeechText.Split("ab cd. ef gh", 8).SequenceEqual(["ab cd.", "ef gh"]), "Sentence boundaries.");
Require(SpeechText.Split("👋👋", 1).SequenceEqual(["👋", "👋"]), "Invalid surrogate split.");
var spline = new float[] { -6, -1.5f, 0, 0.125f, 4, 9 };
var original = spline.ToArray();
var parameters = new float[spline.Length * 29];
for (int i = 0; i < parameters.Length; i++)
    if (i % 29 >= 20) parameters[i] = MathF.Log(MathF.Exp(0.999f) - 1);
VitsModel.InverseSpline(spline, parameters, 10, 5, 192);
Require(spline.Zip(original).All(p => Math.Abs(p.First - p.Second) < 1e-5), "Spline identity.");
Console.WriteLine("Pronunciation, windows and inverse spline OK.");
if (args.Length == 0)
{
    AudioChecks.Verify();
    return;
}
if (args is ["schemas", var rootDirectory])
{
    await SchemaChecks.VerifyAsync(rootDirectory, CancellationToken.None);
    return;
}
if (args is ["projection-retention", var retentionPath, var retentionStages, var retentionTokens,
    var retentionThreads, var repetitions])
{
    await ProjectionRetentionChecks.Run(retentionPath, int.Parse(retentionStages), int.Parse(retentionTokens),
        int.Parse(retentionThreads), int.Parse(repetitions));
    return;
}
if (args is ["dense" or "stream" or "dense-same" or "stream-same", var densePath, var prompt, var parts, var limit, var workers])
{
    await DenseTests.CheckAsync(densePath, prompt, int.Parse(parts), int.Parse(limit), int.Parse(workers),
        args[0].StartsWith("stream", StringComparison.Ordinal), args[0].EndsWith("-same", StringComparison.Ordinal));
    return;
}
if (args is ["tile", var checkpointPath, var cores, var frames])
{
    VocoderTests.Check(checkpointPath, int.Parse(cores), int.Parse(frames));
    return;
}
if (args is ["video", var path])
{
    VideoChecks.Run(path);
    return;
}
if (args is ["check", var checkpoint, var task, var input, .. var testOptions])
{
    ModelChecks.Run(checkpoint, task, input, testOptions);
    return;
}
if (args is not ["vits", var model, .. var options]) throw new ArgumentException("Expected vits model-directory [request.json] [threads].");
string text = options.Length == 0 ? "Hello, this is a test of the speech model." :
    JsonSerializer.Deserialize<ModelRun>(File.ReadAllText(options[0]), JsonSerializerOptions.Web)!.Inputs!["text"].GetString()!;
int threads = options.Length > 1 ? int.Parse(options[1]) : 4;
var limits = new PipelineRuntimeLimits { MaxAudioOutputSeconds = 1200, MaxOutputMiB = 64 };
var job = new PipelineJob("kakao-enterprise/vits-ljs", "", "text-to-audio", 0, [], [], 128, PipelineBundle.Runtime, limits);
var tokenizer = new VitsTokenizer(model);
var windows = tokenizer.Windows(text, limits.SpeechWindowCharacters).ToArray();
Console.WriteLine($"{text.Length} chars, {EnglishPronunciation.Convert(text).Length} IPA, {windows.Length} windows, {windows.Sum(w => w.Length)} input IDs.");
var full = Run([]);
var stages = new PipelineStage[] { new(0, 4, 0, 0), new(4, 5, 0, 0), new(9, 4, 0, 0) };
var split = Run(stages);
if (options.Length > 2)
{
    Require(full == Run(stages, options[2]), "Selective stage downloads differ.");
    Console.WriteLine("Selective tensor downloads match the original whole checkpoint.");
}
Require(full == split, "Partitioned audio differs from local audio.");
Console.WriteLine("Single and three-stage PCM match exactly.");

string Run(PipelineStage[] stages, string? ranges = null)
{
    var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Native-");
    try
    {
        var result = Path.Combine(temp.FullName, "result.bin");
        for (int i = 0; i < Math.Max(1, stages.Length); i++)
        {
            var parameters = new PipelineParameters(job, new() { ["text"] = JsonSerializer.SerializeToElement(text) },
                stages.Length == 0 ? null : new(stages, i));
            string stageModel = ranges == null ? model : Path.Combine(ranges, "vits-" + (char)('a' + i));
            var reply = PipelineRunner.RunModel(temp.FullName, stageModel, parameters, limits, threads, CancellationToken.None);
            Console.WriteLine($"Stage {i} {reply.Seconds:F3}s {reply.Format} {new FileInfo(result).Length:N0} bytes peak={Process.GetCurrentProcess().PeakWorkingSet64 >> 20}MiB");
            if (i + 1 < stages.Length) File.Move(result, Path.Combine(temp.FullName, "input.activation"), true);
        }
        var audio = File.ReadAllBytes(result);
        var rate = PcmWave.ReadRate(audio, audio.Length);
        var samples = MemoryMarshal.Cast<byte, short>(audio.AsSpan(PcmWave.HeaderSize));
        long energy = 0;
        foreach (var sample in samples) energy += sample * sample;
        Require(rate == 22050 && energy > samples.Length, "Invalid PCM signal.");
        Console.WriteLine($"Duration {samples.Length / (double)rate:F2}s, RMS {Math.Sqrt(energy / (double)samples.Length):F2}.");
        return Convert.ToHexString(SHA256.HashData(audio));
    }
    finally { temp.Delete(true); }
}

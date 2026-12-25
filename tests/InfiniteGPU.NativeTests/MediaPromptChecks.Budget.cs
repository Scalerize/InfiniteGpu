using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;

internal static partial class MediaPromptChecks
{
    /// <summary>Exercise the complete decoder plan from real shard directories. No parameter payload is read.</summary>
    internal static void Budget(string source, string headers, string task, string settings,
        int context, int cacheMiB, int[] capacities, int outputs)
    {
        const long mib = 1L << 20;
        using var root = JsonDocument.Parse(File.ReadAllBytes(settings),
            new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var pipelines = root.RootElement.GetProperty("TaskLimits").GetProperty("Pipelines");
        int frames = task == "video-text-to-text" ? Math.Min(pipelines.GetProperty("VideoFramesPerPrompt").GetInt32(),
            pipelines.GetProperty("MaxVideoFrames").GetInt32()) : 0;
        var policy = pipelines.Deserialize<InfiniteGPU.Contracts.Models.PipelineRuntimeLimits>();
        var (slices, config, layout) = Inspect(source, headers, task, frames, limits: policy);
        int groups = layout.Kind == MediaKind.GatedVideo ? layout.Frames : 1;
        int projected = checked(groups * layout.FixedRows);
        long overhead = layout.Kind == MediaKind.GatedVideo
            ? checked(9L * Math.Min(groups, pipelines.GetProperty("MaxParallelWindows").GetInt32()) + 52L * groups)
            : layout.VariableGrid ? 61L : 29L;
        var options = root.RootElement.GetProperty("Language");
        int Option(string name) => options.GetProperty(name).GetInt32();
        var limits = root.RootElement.GetProperty("TaskLimits").GetProperty("Language");
        var shape = config.Shape;
        int frame = checked((int)(Option("FrameMiB") * mib));
        if (capacities.Length == 0 || context > shape.Context || outputs < 1 ||
            outputs > limits.GetProperty("MaxNewTokens").GetInt32())
            throw new InvalidDataException("Invalid decoder capacity profile.");
        long vocabulary = LocalVocabulary.JsonPath(source) is { } path ? new FileInfo(path).Length :
            LocalVocabulary.Build(source, vocabularySize: shape.Vocabulary).LongLength;
        var revision = new HubRevision("local/checkpoint", new string('a', 40),
            slices.Select(t => t.File).Distinct().Skip(1).Any(), config) { VocabularyBytes = vocabulary };
        var offers = capacities.Select((capacity, i) => new WorkerOffer($"PC{i}", capacity * mib,
            20e9, 100e6, .001, Cached: false, CacheLimitBytes: cacheMiB * mib)).ToArray();
        // One UTF-8 byte per character, six JSON bytes after escaping. Exercise the worst-case control size.
        string prompt = new('\u0001', limits.GetProperty("MaxPromptBytes").GetInt32());
        var directory = slices.ToDictionary(t => t.Name, StringComparer.Ordinal);
        Check("text", 0, 0);
        if (projected > 0 && context > projected) Check("projected", 0, projected);
        Check("LoRA", 4, 0);
        Check("LoRA-only", 4, 0, trainingOnly: true);

        void Check(string mode, int rank, int rows, bool trainingOnly = false)
        {
            long row = DecoderPayload.MaximumRowBytes(shape, rows > 0);
            int chunk = (int)Math.Min(Math.Min(context, Option("ChunkTokens")), (frame - DecoderPayload.FrameOverhead) / row);
            if (chunk < 1) throw new InvalidDataException("One activation row exceeds the test frame.");
            long matrix = Option("MatrixWorkspaceMiB") * mib;
            var work = new Workload(context, chunk, AdapterRank: rank, Frames: rank > 0 ? 1 : outputs,
                SourceWeightBytes: config.SourceWeightBytes, ReturnToEmbedding: shape.Tied,
                RuntimeBytes: Option("RuntimeMiB") * mib,
                MatrixWorkspaceBytes: MatrixShape.DecoderBytes(shape, chunk, matrix, rank > 0))
            {
                LeaderMediaFileBytes = rows == 0 ? 0 : checked(overhead + (long)rows * shape.Width * sizeof(float)),
                TrainingOnly = trainingOnly
            }.WithTokenizer(vocabulary, Option("VocabularyExpansion"));
            var routing = new PlacementOptions(EstimatedInputTokens: rows + 2)
            {
                AllowWeightPhases = options.TryGetProperty("AllowWeightPhases", out var enabled) && enabled.GetBoolean(),
                AllowWeightRows = revision.HasNativeRows
            };
            var attempt = PipelinePlanner.Fit(shape, work, offers, capacities.Length, routing, false, default);
            if (attempt.Placement is not { Stages: var stages })
            {
                Console.WriteLine($"{mode} does not fit {string.Join("/", capacities)} MiB, cache {cacheMiB} MiB per PC.");
                return;
            }
            work = attempt.Workload;
            var ranges = stages.Select(s => s.Layers).ToArray();
            var job = new ClusterJob(Guid.Empty, revision, work, ranges, rank > 0 ? 0 : work.Frames, rank > 0 ? 1 : 0,
                rank > 0 ? .001 : 0, limits.GetProperty("MaxTrainingSteps").GetInt32(), frame);
            var request = new WorkerAssignment(job, 0, Guid.Empty, prompt, Option("StartupSeconds"),
                Option("WorkSeconds"), Option("IdleSeconds"));
            byte[] control = JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web);
            var loaded = JsonSerializer.Deserialize<WorkerAssignment>(control, JsonSerializerOptions.Web)!;
            loaded.Job.Model.Validate();
            loaded.Job.ValidatePurpose();
            int addresses = DecoderPayload.AddressesPerRow(shape.Delta?.Streams?.Lexical,
                new(ranges[0].End, shape.Layers - ranges[0].End));
            int Packet(int count) => DecoderCodec.Encode(new DecoderReply(Activations: new float[checked(count * shape.StateWidth)])
            {
                LookupRows = addresses == 0 ? null : new int[checked(count * addresses)],
                RotaryPositions = work.PositionBytes(shape) == 0 ? null : new int[checked(3 * count)]
            }).Length;
            long packet = Packet(work.ChunkTokens);
            long single = Packet(1);
            if (loaded.Job.Model.Config.Shape != shape || control.Length > ClusterProtocol.ControlBytes || packet > frame)
                throw new InvalidDataException("Decoder control or activation does not fit.");
            Console.WriteLine($"{mode}: {context} context, {work.ChunkTokens} chunk, {work.AttentionPageTokens} page, " +
                $"matrix {work.MatrixWorkspaceBytes}, checkpoint {work.CheckpointActivations}, vocabulary {work.LeaderTokenizerBytes}, " +
                $"media {work.LeaderMediaFileBytes}, control {control.Length}, frame {packet}, " +
                $"one row {single}, phases {work.PhaseWeights}, sliced rows {work.SliceWeightRows}, outputs {job.MaxNewTokens}.");
            long payload = 0;
            foreach (var stage in stages)
            {
                var range = stage.Layers;
                var definition = new StageDefinition(config, work, range);
                var worker = offers.Single(item => item.Id == stage.Worker);
                definition.Validate(worker.MemoryBytes);
                var weights = WeightLayout.ForStage(shape, range, work.ReturnToEmbedding)
                    .Select(x => directory[x.Name]).ToArray();
                long bytes = weights.Sum(t => t.Length);
                int header = HubClient.CompactHeader(weights).Length;
                long disk = PipelinePlanner.DiskBytes(shape, work, range);
                if (bytes != PipelinePlanner.StoredBytes(shape, work, range) || disk > worker.CacheLimitBytes ||
                    header > definition.PeakBytes || definition.PeakBytes != stage.PeakBytes)
                    throw new InvalidDataException("Stage exceeds its assigned storage or memory.");
                payload += bytes;
                long adapter = rank == 0 ? 0 : new AdapterCheckpoint(definition).Length;
                Console.WriteLine($"  {stage.Worker} [{range.Start}..{range.End}) weights {bytes}, header {header}, " +
                    $"disk {disk / (double)mib:F2} MiB, peak {definition.PeakBytes / (double)mib:F2} MiB, " +
                    $"adapter {adapter}, group {PipelinePlanner.CheckpointLayers(shape, work, range)}.");
            }
            if (payload != PipelinePlanner.ModelBytes(shape, config.SourceWeightBytes))
                throw new InvalidDataException("Unexpected total decoder transfer.");
        }
    }
}

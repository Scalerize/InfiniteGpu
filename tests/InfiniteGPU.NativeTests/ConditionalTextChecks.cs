using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

internal static class ConditionalTextChecks
{
    internal static async Task VerifyAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var path, var prompt, var limit, var output, var chunk, var offers, .. var options])
            throw new ArgumentException("Expected a text-to-text repository, prompt, source window, token budget, prefill, worker MiB and optional decoder flags.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-ConditionalText-");
        try
        {
            string Local(string name) => temp.CreateSubdirectory(name).FullName;
            bool restricted = options.Contains("--restrictions");
            if (restricted)
            {
                string clone = Local("rules");
                foreach (string file in new[] { "config.json", "model.safetensors", "tokenizer.json" })
                    File.Copy(Path.Combine(path, file), Path.Combine(clone, file));
                File.WriteAllText(Path.Combine(clone, "generation_config.json"), """
                    {"forced_bos_token_id":5, "no_repeat_ngram_size":2, "suppress_tokens":[0],
                     "begin_suppress_tokens":[1], "bad_words_ids":[[5],[4,4]]}
                    """);
                path = clone;
            }
            using var hub = new HubClient(new RepositoryFixture(path));
            var policy = new HubReadPolicy();
            var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
                RepositoryFixture.Revision, ct), policy, ct);
            if (restricted && bundle.Decoder?.Config is not
                { CrossAttention.PrefixTokens: 2, Generation: { BadWordsIds.Length: 2, NoRepeatNgramSize: 2 } })
                throw new InvalidDataException("A paired decoder ignored the generation settings.");
            const string task = "text2text-generation";
            int budget = int.Parse(output);
            var active = bundle.ForTask(task, budget);
            var network = active.Network ?? throw new InvalidDataException("Missing encoder network.");
            int boundary = network.Blocks - 1;
            var limits = new PipelineRuntimeLimits { MaxEmbeddingTokens = int.Parse(limit), PrefillChunkTokens = int.Parse(chunk) };
            var job = new PipelineJob(bundle.Repository, bundle.Revision, task, 0, [], [], budget, PipelineBundle.Runtime, limits);
            var inputs = new Dictionary<string, JsonElement> { ["text"] = JsonSerializer.SerializeToElement(prompt) };
            string full = Local("full");
            await hub.MaterializeAsync(active, new(0, network.Blocks), policy, full, ct);
            var reference = PipelineRunner.RunModel(Local("single"), full, new(job, inputs), limits, 1, ct);
            if (!reference.Ok || reference.Text == null) throw new InvalidDataException(reference.Error);
            int rows = Math.Min(limits.MaxEmbeddingTokens, network.Positions);
            var expected = SourceLayout.ForTokens(checked((int)reference.InputUnits), rows);
            int branches = Math.Min(expected.Windows, limits.MaxParallelWindows);
            if (branches < 1) throw new InvalidDataException("Missing encoder windows.");
            if (expected.Windows > 1)
            {
                bool rejected = false;
                try
                {
                    var small = job with { MaxNewTokens = expected.Windows - 1 };
                    var reply = PipelineRunner.RunModel(Local("insufficient"), full, new(small, inputs), limits, 1, ct);
                    rejected = !reply.Ok && reply.Error?.Contains(expected.Windows.ToString(), StringComparison.Ordinal) == true;
                }
                catch (InvalidDataException e) when (e.Message.Contains(expected.Windows.ToString(), StringComparison.Ordinal))
                { rejected = true; }
                if (!rejected) throw new InvalidDataException("An insufficient shared text budget silently skipped trailing input.");
            }
            PipelineStage[] stages =
            [
                new(0, 1, 0, 0), new(1, boundary - 1, 0, 0), new(boundary, 1, 0, 0)
            ];
            if (options.Contains("--stream-input"))
                for (int i = 0; i < stages.Length; i++)
                    stages[i] = stages[i] with { StreamFromBytes = ProjectionTiles.All };
            var chain = new OfflineStageChain(job, inputs, stages, branches, 1, true, Local, _ => { })
                { MaximumConcurrentBranches = 1 };
            for (int i = 0; i < stages.Length; i++)
            {
                var stage = stages[i];
                string tensors = Local("weights-" + i);
                await hub.MaterializeAsync(active, new(stage.First, stage.Count), policy, tensors, ct);
                var actual = new SafeTensorArchive(tensors);
                if (i < stages.Length - 1 && actual.Tensors.Any(t => t.Name.Contains("decoder.", StringComparison.Ordinal)))
                    throw new InvalidDataException("A text encoder was assigned decoder tensors.");
                var result = chain.Run(i, tensors, true, ct);
                if (i == stages.Length - 1 && (result.Text != reference.Text || result.InputUnits != reference.InputUnits))
                    throw new InvalidDataException("A text window or layer cut changed the local result.");
            }
            Console.WriteLine($"PASS direct text vs {stages.Length} stages, {expected.Windows} windows, " +
                $"{reference.InputUnits} input tokens, {reference.OutputUnits} output tokens, {reference.Text.Length} chars.");
            if (!File.Exists(Path.Combine(full, "tokenizer.json")))
            {
                var decoder = bundle.Decoder ?? throw new InvalidDataException("Missing conditional decoder.");
                await File.WriteAllBytesAsync(Path.Combine(full, "tokenizer.json"), await hub.TokenizerAsync(decoder, ct), ct);
            }
            await MediaPromptChecks.ConditionalAsync([full, Local("stage-2-0"), "-", output, chunk, offers,
                "--rows", rows.ToString(), .. options], ct);
        }
        finally { temp.Delete(true); }
    }
}

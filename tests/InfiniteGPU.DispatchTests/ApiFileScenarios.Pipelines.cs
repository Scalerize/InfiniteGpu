using System.Text.Json;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        private static readonly byte[] Image = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        private static readonly byte[] Wave = Convert.FromBase64String(
            "UklGRiYAAABXQVZFZm10IBAAAAABAAEAgD4AAAB9AAACABAAZGF0YQIAAAAAAA==");

        private async Task<TemplateDefinition> InspectAsync(string architecture, string task)
        {
            string model = $"fixture/{architecture}", revision = new('a', 40);
            // Only metadata is stubbed. The public route resolves the same pinned revision throughout a run.
            var bundle = new PipelineBundle(model, revision, task, architecture, "mit",
                [new PipelineFile("model.safetensors", "model.safetensors", 1048576, null)])
            {
                Program = new(architecture, [task switch
                {
                    "text-to-speech" => "text-to-audio", "translation" => "text2text-generation",
                    "vqa" => "visual-question-answering", "audio-classification" => "zero-shot-audio-classification",
                    "image-to-text" => "image-text-to-text", "ner" => "token-classification",
                    "sentiment-analysis" => "text-classification", _ => task
                }])
            };
            app.Services.GetRequiredService<PipelineMetadataCache>().Remember(model, revision, bundle);
            var inspection = new { model, revision, source = "pipeline" };
            var signature = await PostAsync(_general, "/v1/models/inspect", 200, inspection);
            var browser = await PostAsync(_owner, "/api/models/inspect", 200, inspection);
            Require(JsonElement.DeepEquals(signature, browser));
            var dto = Present(signature.Deserialize<ModelSignature>(JsonSerializerOptions.Web));
            Require(dto.Revision == revision && dto.Model == model && dto.Runtime == PipelineBundle.Runtime);
            return new TemplateDefinition(dto.Source, model, dto.Inputs, dto.Outputs, revision, dto.Pipeline, MaxNewTokens: 8);
        }

        private async Task TranslationPricingAsync()
        {
            var definition = await InspectAsync("t5", "translation");
            Require(definition.Pipeline == "text2text-generation" && definition.Inputs.Single().Name == "text");
            var template = await PublishAsync("Translation", definition);
            const string text = "Translate to English: Où se trouve la gare la plus proche de votre hôtel ?";
            foreach (var direct in new[] { true, false })
            {
                var path = direct ? "/v1" : $"/v1/templates/{template}";
                var key = direct ? _general : _restricted;
                var run = new { inputs = new { text } };
                var quote = direct
                    ? await PostAsync(key, path + "/quotes", 200, new { definition, run })
                    : await PostAsync(key, path + "/quotes", 200, run);
                Require(quote.GetProperty("unit").GetString() == "token" &&
                    quote.GetProperty("units").GetInt32() == 64 + System.Text.Encoding.UTF8.GetByteCount(text) &&
                    quote.GetProperty("outputUnits").GetInt32() == definition.MaxNewTokens);
                var accepted = new { run.inputs, quoteId = quote.GetProperty("quoteId").GetString() };
                var result = direct
                    ? await PostAsync(key, path + "/runs", 202, new { definition, run = accepted })
                    : await PostAsync(key, path + "/runs", 202, accepted);
                var taskId = result.GetProperty("taskId").GetGuid();
                var work = await ReceiveAsync(taskId);
                const string translated = "Where is the station?";
                await CompleteAsync(work, new[] { new { tensorName = "text", payloadType = "Text", payload = translated } }, true);
                var items = await ResultsAsync(key, taskId, 1);
                Require(items[0].GetProperty("outputs").GetProperty("text").GetString() == translated);
            }
        }

        internal async Task StudioChatAsync()
        {
            var definition = await InspectAsync("gpt2", "text-generation");
            var studio = await PostAsync(_owner, "/api/studios", 200, new { name = "Chat", definition });
            var conversations = "/api/studios/" + studio.GetProperty("id").GetGuid() + "/conversations";
            var thread = await PostAsync(_owner, conversations, 200, new { title = "Memory" });
            var path = conversations + "/" + thread.GetProperty("id").GetGuid();
            for (var position = 0; position < 3; position++)
            {
                var request = new { requestId = Guid.NewGuid(), position, inputs = new { prompt = $"Question {position}" } };
                var quote = await PostAsync(_owner, path + "/quote", 200, request);
                var accepted = await PostAsync(_owner, path + "/turns", 200,
                    new { request.requestId, position, request.inputs, quoteId = quote.GetProperty("quoteId") });
                var taskId = accepted.GetProperty("taskId").GetGuid();
                var work = await ReceiveAsync(taskId);
                var input = Present(JsonSerializer.Deserialize<PipelineParameters>(work.Subtask.ParametersJson, JsonSerializerOptions.Web));
                var prompt = Present(input.Inputs["prompt"].GetString());
                for (int i = 0; i < position; i++)
                    Require(prompt.Contains($"Question {i}") && prompt.Contains($"Answer {i}"));
                Require(prompt.Contains(request.inputs.prompt));
                Require(quote.GetProperty("units").GetInt32() >= System.Text.Encoding.UTF8.GetByteCount(prompt));
                await CompleteAsync(work, new[] { new { tensorName = "text", payloadType = "Text", payload = $"Answer {position}" } }, true);
            }
            var history = await GetAsync(_owner, path);
            var turns = history.GetProperty("turns");
            Require(turns.GetArrayLength() == 3 && turns[2].GetProperty("inputs").GetProperty("prompt").GetString() == "Question 2");
            Console.WriteLine("PASS Studio three-turn context, quote and original inputs.");
        }

        internal async Task PipelinesAsync(string? flac)
        {
            HeaderChecks();
            await MultimodalFieldsAsync();
            await TranslationPricingAsync();
            await PartitionedSpeechAsync();
            foreach (var (architecture, pipeline, field, extension, bytes, expected) in new[]
            {
                ("idefics3", "image-to-text", "image", "png", Image, "one pixel"),
                ("whisper", "automatic-speech-recognition", "audio", "wav", Wave, "silence")
            })
            {
                var definition = await InspectAsync(architecture, pipeline);
                Require(definition.Inputs.First().Name == field && definition.Outputs.Single().Name == "text");
                var template = await PublishAsync(architecture, definition);
                if (field == "audio") await AudioUploadsAsync(template, flac);
                foreach (bool direct in new[] { true, false })
                {
                    var path = direct ? "/v1" : $"/v1/templates/{template}";
                    var key = direct ? _general : _restricted;
                    var slot = new { field, extension };
                    var issued = direct
                        ? await PostAsync(key, "/v1/uploads", 200, new { files = new[] { slot } })
                        : await PostAsync(key, path + "/inputs", 200, slot);
                    var uploadId = await PutAsync(direct ? issued.GetProperty("files")[0] : issued, bytes);
                    var inputs = new Dictionary<string, JsonElement> { [field] = JsonSerializer.SerializeToElement(new { uploadId }) };
                    if (field == "image") inputs.Add("prompt", JsonSerializer.SerializeToElement("Describe."));
                    var run = new ModelRun(inputs);
                    var uploadGroup = direct ? issued.GetProperty("uploadGroup").GetGuid() : (Guid?)null;
                    if (direct) await PostAsync(key, "/v1/quotes", 422, new { definition, run });
                    var quote = direct
                        ? await PostAsync(key, path + "/quotes", 200, new { definition, uploadGroup, run })
                        : await PostAsync(key, path + "/quotes", 200, run);
                    run = run with { QuoteId = quote.GetProperty("quoteId").GetString() };
                    var result = direct
                        ? await PostAsync(key, path + "/runs", 202, new { definition, uploadGroup, run })
                        : await PostAsync(key, path + "/runs", 202, run);
                    var taskId = result.GetProperty("taskId").GetGuid();
                    var work = await ReceiveAsync(taskId);
                    var parameters = Present(JsonSerializer.Deserialize<PipelineParameters>(
                        work.Subtask.ParametersJson, JsonSerializerOptions.Web));
                    Require(parameters.Pipeline.Limits?.InputPixels == (field == "image" ? 1 : 0));
                    var reference = Present(parameters.Inputs[field].GetString());
                    await ReadAsProviderAsync(reference, bytes);
                    await CompleteAsync(work, new[] { new { tensorName = "text", payloadType = "Text", payload = expected } }, field == "image");
                    await GetAsync(_provider, reference, 403);
                    var items = await ResultsAsync(key, taskId, 1);
                    Require(items[0].GetProperty("outputs").GetProperty("text").GetString() == expected);
                }
            }
            var audio = await InspectAsync("vits", "text-to-speech");
            Require(audio.Pipeline == "text-to-audio" && audio.Inputs.Single().MaxBytes == 3000);
            var limits = await GetAsync(_owner, "/api/task-limits");
            Require(limits.GetProperty("onnx").GetProperty("maxStages").GetInt32() == 129 &&
                limits.GetProperty("language").GetProperty("maxContext").GetInt32() == 16384);
            var tooLong = new { inputs = new { text = new string('é', 1500) + "!" } };
            await PostAsync(_general, "/v1/quotes", 422, new { definition = audio, run = tooLong });
            var speech = await PublishAsync("Speech", audio);
            foreach (bool direct in new[] { true, false })
            {
                var key = direct ? _general : _restricted;
                if (!direct) await PostAsync(key, $"/v1/templates/{speech}/quotes", 422, tooLong);
                var run = new { inputs = new { text = new string('é', 1500) } };
                var result = direct
                    ? await PostAsync(key, "/v1/runs", 202, new { definition = audio, run })
                    : await PostAsync(key, $"/v1/templates/{speech}/runs", 202, run);
                var taskId = result.GetProperty("taskId").GetGuid();
                var work = await ReceiveAsync(taskId);
                var job = Present(JsonSerializer.Deserialize<PipelineParameters>(
                    work.Subtask.ParametersJson, JsonSerializerOptions.Web));
                Require(job.Pipeline.Limits?.MaxAudioOutputSeconds == 240);
                await BinaryResultAsync(work, "audio", "wav", Wave);
                var outputs = await ResultsAsync(key, taskId, 1);
                await DownloadAsync(outputs[0].GetProperty("outputs").GetProperty("audio").GetProperty("url").GetString(), Wave);
            }
            Console.WriteLine("PASS Hugging Face direct and template image-to-text, audio-to-text and text-to-audio through real HTTP, SQL and Azurite.");
        }

        private async Task PartitionedSpeechAsync()
        {
            var definition = await InspectAsync("vits", "text-to-audio");
            var cache = app.Services.GetRequiredService<PipelineMetadataCache>();
            if (!cache.TryGet(definition.Model, definition.Revision, out var bundle)) throw new InvalidOperationException();
            var network = new PipelineNetwork(PipelineFamily.Vits, 2, 8, 24, 2, 1024, 1, 4, 16000);
            var layout = new PipelineLayout(network, Enumerable.Repeat(new BlockFootprint(4096, 2048), network.Blocks).ToArray(),
                default, 1024);
            cache.Remember(definition.Model, definition.Revision, bundle with { Network = network, Layout = layout });
            definition = definition with { WorkerCount = 2,
                Partitioning = new PartitioningOptionsDto { Enabled = true, RequestedStageCount = 2, MicroBatchCount = 2 } };
            var accepted = await PostAsync(_general, "/v1/runs", 202, new { definition, run = new
            {
                inputs = new { text = string.Join(" ", Enumerable.Repeat("Voice sample.", 60)) }
            } });
            var taskId = accepted.GetProperty("taskId").GetGuid();
            var roots = new HashSet<int>();
            var ends = new HashSet<int>();
            var files = new Dictionary<string, byte[]>();
            for (int step = 0; step < 5; step++)
            {
                var work = await ReceiveAsync(taskId);
                var parameters = Present(JsonSerializer.Deserialize<PipelineParameters>(work.Subtask.ParametersJson, JsonSerializerOptions.Web));
                if (parameters.Assembly is { } parts)
                {
                    Require(step == 4 && parts.Length == 2 && roots.SetEquals([0, 1]) && ends.SetEquals(roots));
                    foreach (var part in parts) await ReadAsProviderAsync(part.FileUrl, files[part.FileUrl]);
                    await BinaryResultAsync(work, "audio", "wav", Wave);
                    break;
                }
                var partition = Present(parameters.Partition);
                Require(partition.Stages.Length == 2 && partition.Stages.Sum(s => s.Count) == network.Blocks);
                var shard = partition.Input is { } incoming ? files[incoming.FileUrl][0] : roots.Count;
                if (partition.Index == 0) Require(roots.Add(shard) && partition.Input == null);
                else
                {
                    Require(roots.Contains(shard) && ends.Add(shard));
                    var previous = Present(partition.Input);
                    await ReadAsProviderAsync(previous.FileUrl, files[previous.FileUrl]);
                }
                string tensorName = partition.Index == 0 ? "activation" : "audio";
                string format = partition.Index == 0 ? "igpa" : "wav";
                byte[] data = partition.Index == 0 ? [(byte)shard, 7, 9] : Wave;
                var file = new ArtifactAddress(taskId, work.Subtask.Id, TaskUploadFileType.Output, tensorName, format);
                var fileUrl = await UploadAsync(_provider, file, data);
                files.Add(fileUrl, data);
                await CompleteAsync(work, new[] { new { tensorName, payloadType = "Binary", fileUrl, format,
                    sha256 = Digest(data), bytes = data.Length } });
            }
            var outputs = await ResultsAsync(_general, taskId, 1);
            await DownloadAsync(outputs[0].GetProperty("outputs").GetProperty("audio").GetProperty("url").GetString(), Wave);
            var receipt = await GetAsync(_general, $"/v1/runs/{taskId}/receipt");
            Require(receipt.GetProperty("lines").GetArrayLength() == 5 && receipt.GetProperty("unit").GetString() == "item");
            Console.WriteLine("PASS two passages, two layer ranges, one ordered join and a single result.");
        }

        private async Task MultimodalFieldsAsync()
        {
            var vqa = await InspectAsync("vilt", "vqa");
            Require(vqa.Pipeline == "visual-question-answering" &&
                vqa.Inputs is [{ Name: "image", Optional: false }, { Name: "question", Optional: false }]);
            var clap = await InspectAsync("clap", "audio-classification");
            Require(clap.Pipeline == "zero-shot-audio-classification" &&
                clap.Inputs is [{ Name: "audio", Format: "wav,flac" }, { Name: "labels", Kind: "json" }]);
            var labels = new { audio = new { uploadId = Guid.NewGuid() }, labels = new[] { "speech", "" } };
            await PostAsync(_general, "/v1/quotes", 422, new { definition = clap, run = new { inputs = labels } });
            Require((await InspectAsync("bert", "ner")).Pipeline == "token-classification");
            Require((await InspectAsync("distilbert", "sentiment-analysis")).Pipeline == "text-classification");

            var document = await InspectAsync("layoutlm", "document-question-answering");
            var withImage = await InspectAsync("layoutlmv3", "document-question-answering");
            Require(document.Inputs is [{ Name: "image", Optional: true }, { Name: "question", Optional: false },
                { Name: "word_boxes", Optional: false, Kind: "json", MaxBytes: 65536 }]);
            Require(!withImage.Inputs[0].Optional);
            const string question = "What is the total?";
            var valid = JsonSerializer.Deserialize<JsonElement>("""[["Total",[0,0,500,1000]],["12",[500,0,1000,1000]]]""");
            var run = new { inputs = new { question, word_boxes = valid } };
            await PostAsync(_general, "/v1/quotes", 422, new { definition = withImage, run });
            await PostAsync(_general, "/v1/quotes", 200, new { definition = document, run });
            var template = await PublishAsync("Document reader", document);
            string path = $"/v1/templates/{template}/quotes";
            await PostAsync(_restricted, path, 200, run);
            await PostAsync(_restricted, path, 422, new { inputs = new { question } });
            foreach (var json in new[]
            {
                "[]", "false", "[null]", """[["x"]]""", """[["x","0"]]""", """[[" ",[0,0,1,1]]]""",
                """[["x",[0,1,2]]]""", """[["x",[0,0,1,1001]]]""", """[["x",[1,0,0,1]]]""",
                """[["x",[0,1,0,0]]]""", """[["x",[0,-1,1,1]]]""", """[["x",[1.5,1,2,2]]]""",
                """[["x",[0,0,true,1]]]""", """[["x",[0,0,1,"1"]]]""",
                $"[[\"{new string('è', 65)}\",[0,0,1,1]]]",
                "[" + string.Join(",", Enumerable.Repeat("""["x",[0,0,1,1]]""", 513)) + "]"
            })
            {
                var invalid = JsonSerializer.Deserialize<JsonElement>(json);
                await PostAsync(_restricted, path, 422, new { inputs = new { question, word_boxes = invalid } });
            }
            Console.WriteLine("PASS direct and template document fields, normalized OCR coordinates, aliases and CLAP.");
        }

        internal async Task CooperativePaginationAsync()
        {
            const int count = 65;
            var texts = Enumerable.Range(0, count).Select(i => $"word-{i}").ToArray();
            var usage = new { promptTokens = count, generatedTokens = Enumerable.Repeat(1, count), finishReasons = Enumerable.Repeat("stop", count) };
            // A native language worker publishes all sequences on the leader. Seed a completed report
            // to verify its public cursor without downloading weights or launching a second compute host.
            var task = new Entity.Task
            {
                UserId = Requester, Type = TaskType.Inference, Status = TaskState.Completed, BillingKeyId = _generalId,
                Synthetic = true, CreatedAt = DateTime.UtcNow, Name = "Cooperative fixture"
            };
            var leader = new Subtask
            {
                TaskId = task.Id, Cooperative = true, ShardIndex = 0, ShardCount = 1, Status = SubtaskStatus.Completed,
                ResultsJson = JsonSerializer.Serialize(new
                {
                    outputs = new[]
                    {
                        new { tensorName = "stage", payloadType = "Json", payload = JsonSerializer.Serialize(new { usage }) },
                        new { tensorName = "texts", payloadType = "Json", payload = JsonSerializer.Serialize(texts) }
                    }
                })
            };
            task.Subtasks.Add(leader);
            task.Items = Enumerable.Range(0, count).Select(i => new Entity.TaskItem
            {
                TaskId = task.Id, Position = i, ResultSubtaskId = leader.Id
            }).ToList();
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Tasks.Add(task);
            await db.SaveChangesAsync(ct);
            for (int offset = 0; offset < count; offset += 32)
            {
                sql.Reset();
                var result = await GetAsync(_general, $"/v1/runs/{task.Id}?offset={offset}");
                CheckPageSql();
                Require(result.GetProperty("usage").GetProperty("promptTokens").GetInt32() == count);
                var rows = result.GetProperty("items");
                Require(rows.GetArrayLength() == Math.Min(32, count - offset));
                for (int i = 0; i < rows.GetArrayLength(); ++i)
                {
                    Require(rows[i].GetProperty("index").GetInt32() == offset + i);
                    Require(rows[i].GetProperty("outputs").GetProperty("text").GetString() == texts[offset + i]);
                }
                Require(offset + 32 < count ? result.GetProperty("next").GetInt32() == offset + 32 :
                    result.GetProperty("next").ValueKind == JsonValueKind.Null);
            }
            Console.WriteLine("PASS 65 native texts on a single leader, paginated 32/32/1 with token usage.");
        }
    }
}

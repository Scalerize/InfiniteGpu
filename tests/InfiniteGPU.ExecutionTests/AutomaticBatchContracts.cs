using System.Text.Json;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.ExecutionTests;

internal static class AutomaticBatchContracts
{
    internal static void Verify()
    {
        Guid job = Guid.NewGuid(), compiler = Guid.NewGuid();
        var fixedBatch = new OnnxCompilationDto(1024, 4);
        var grant = fixedBatch with { MaxAutoMicroBatches = 3, MaxStageRuns = 3 };
        var options = new PartitioningOptionsDto { Enabled = true };
        var inputs = new CreateTaskCommand.InferenceParameters
        {
            Bindings = [new("x", InferencePayloadType.Binary, null, "input")],
            Outputs = [new("y", InferencePayloadType.Binary, "npy")]
        };
        var text = inputs with { Outputs = [new("y", InferencePayloadType.Json, "json")] };
        var request = new CreateTaskCommand("owner", job, "inputs", "model", null, null, null, TaskType.Inference,
            false, compiler, inputs, null, null, null);
        if (!OnnxCompilerAdmission.CanChooseBatches(request) ||
            OnnxCompilerAdmission.CanChooseBatches(request with { FillBindingsViaApi = true }) ||
            OnnxCompilerAdmission.CanChooseBatches(request with { Inference = text }) ||
            OnnxCompilerAdmission.CanChooseBatches(request with { Partitioning = options }) ||
            OnnxCompilerAdmission.CanChooseBatches(request with { Type = TaskType.Train }))
            throw new InvalidOperationException("The automatic batching grant escaped its owner.");

        string old = JsonSerializer.Serialize(fixedBatch, PlanGraph.Json);
        if (old.Contains("maxStageRuns") || old.Contains("maxAutoMicroBatches") || old.Contains("canChooseBatches"))
            throw new InvalidOperationException("The fixedBatch compiler specification changed.");
        Check(1, fixedBatch);
        Check(1, null);
        Check(1, grant);
        foreach (var unsupported in new[] { 0, 3, 4, 5, HardwareCapabilitiesDto.ProfileProtocol + 1 })
        {
            Reject(() => Check(1, fixedBatch, protocol: unsupported));
            Reject(() => Check(1, null, protocol: unsupported));
            Reject(() => Check(1, grant, protocol: unsupported));
        }
        var profile = new KernelProfileDto(KernelProfileDto.Revision, KernelProfileDto.ControlFlow, 1 << 1);
        Check(1, fixedBatch, profile: profile);
        Reject(() => Check(1, fixedBatch, protocol: 4, profile: profile));
        Reject(() => Check(1, fixedBatch, profile: profile with { Operators = profile.Operators | 1 << 30 }));
        Reject(() => Check(1, fixedBatch, profile: profile with { Types = 1 << 8 }));
        Reject(() => Check(1, fixedBatch, profile: profile with { Version = 2 }));
        var cpu = new KernelProfileDto(KernelProfileDto.Revision, KernelProfileDto.SpecializedShapes, 1 << 7)
            { CpuOnly = true };
        Check(1, fixedBatch, observed: cpu);
        Check(1, fixedBatch, profile: cpu, observed: profile);
        Check(1, fixedBatch, profile: profile, observed: cpu);
        Check(1, fixedBatch, profile: profile, observed: profile, accelerated: true);
        Reject(() => Check(1, fixedBatch, observed: cpu, protocol: 4));
        Reject(() => Check(1, fixedBatch, observed: cpu with { Types = 1 << 8 }));
        Reject(() => Check(1, fixedBatch, observed: cpu with { Operators = KernelProfileDto.ControlFlow }));
        Reject(() => Check(1, fixedBatch, profile: cpu, observed: profile, accelerated: true));
        Reject(() => Check(1, fixedBatch, profile: profile, observed: cpu, accelerated: true));
        Reject(() => Check(1, fixedBatch, profile: profile, accelerated: true));
        var accelerator = new WorkerOffers.Offer(Guid.NewGuid(), "pc", false, 0m,
            8L << 30, 1000, 8L << 30, 0, null, null, null, null, true, false, "gpu", 0, null, 5);
        if (OnnxCompilerAdmission.Capacity(0, 0, false, false, accelerator, 0.8m, 800) == null ||
            OnnxCompilerAdmission.Capacity(0, 0, false, false, accelerator, 0.8m, 801) != null ||
            OnnxCompilerAdmission.Capacity(0, 0, false, false, accelerator with { Provider = "cpu" }, 0.8m, 1) != null ||
            OnnxCompilerAdmission.Capacity(0, 0, false, false, accelerator with { Gpu = false }, 0.8m, 1) != null)
            throw new InvalidOperationException("The compiler ignored a standalone video memory reservation.");
        Check(2, grant);
        Check(3, grant);
        Check(1, grant, stages: 3);
        Check(2, grant with { MaxStageRuns = 4 }, stages: 2);
        Check(2, null, choice: new PartitioningOptionsDto { Enabled = true, MicroBatchCount = 2 });
        Reject(() => Check(2, fixedBatch));
        Reject(() => Check(2, null));
        Reject(() => Check(2, grant, protocol: 4));
        Reject(() => Check(2, grant, examples: 2));
        Reject(() => Check(2, grant, inference: text));
        Reject(() => Check(2, grant, choice: new PartitioningOptionsDto { Enabled = true, RequestedStageCount = 1 }));
        Reject(() => Check(2, grant, choice: new PartitioningOptionsDto { Enabled = true, MicroBatchCount = 3 }));
        Reject(() => Check(2, grant, choice: new PartitioningOptionsDto { Enabled = true, WarmReplicaCount = 1 }));
        Reject(() => Check(4, grant));
        Reject(() => Check(3, grant with { MaxStageRuns = 2 }));
        Reject(() => Check(1, grant, stages: 4));
        Reject(() => Check(2, grant, stages: 2));
        Reject(() => Check(3, grant with { MaxStageRuns = null }));
        Reject(() => Check(3, grant with { MaxAutoMicroBatches = 2 }));
        Reject(() => Check(3, grant, current: new InferenceOptions { MaxStageRuns = 2 }));
        Reject(() => Check(3, grant, current: new InferenceOptions { MaxMicroBatches = 2 }));
        var package = new OnnxPackageDto("test/weights", new string('b', 40), "model.onnx", 64, null, 128);
        var pinned = fixedBatch with { Package = package, MaxTransferBytes = 1024 };
        Check(1, pinned);
        Reject(() => Check(1, pinned, protocol: 3));
        Check(1, pinned with { Package = package with { Captured = true } });
        Reject(() => Check(1, pinned with { Package = package with { Captured = true } }, protocol: 4));
        Check(2, pinned, choice: new PartitioningOptionsDto { Enabled = true, MicroBatchCount = 2 });
        Check(2, grant with { Package = package, MaxTransferBytes = 2048 });
        Reject(() => Check(2, grant with { Package = package, MaxTransferBytes = 2047 }));
        var shared = inputs with
        {
            Bindings = [.. inputs.Bindings, new("bias", InferencePayloadType.Binary, null, "weights"),
                new("scale", InferencePayloadType.Binary, null, "scalar")]
        };
        var exact = new PartitioningOptionsDto { Enabled = true, MicroBatchCount = 2 };
        Check(2, grant, inference: shared, slices: ["x"]);
        Check(2, fixedBatch, choice: exact, inference: shared, slices: ["x"]);
        Reject(() => Check(2, fixedBatch, choice: exact, inference: shared, protocol: 4, slices: ["x"]));
        Reject(() => Check(2, fixedBatch, choice: exact, inference: shared, examples: 2, slices: ["x"]));
        Reject(() => Check(2, grant, inference: shared, slices: ["x", "x"]));
        Reject(() => Check(2, grant, inference: shared, slices: ["X"]));
        Reject(() => Check(2, grant, inference: shared, slices: ["bias"]));
        Reject(() => Check(2, grant, inference: shared, slices: ["x", "bias", "scale"]));
        Reject(() => Check(2, grant, inference: shared, slices: []));
        Reject(() => Check(2, grant, slices: ["x"]));
        Reject(() => Check(1, grant, inference: shared, slices: ["x"]));
        var original = JsonSerializer.Serialize(new
        {
            compilation = grant with { Package = package }, runMode = "compile", partitioning = options, kernelProfile = profile
        }, PlanGraph.Json);
        var bound = PlanGraph.BindSlices(original, ["x"])!;
        var changed = PlanGraph.BindSlices(bound, ["other"])!;
        var widened = PlanGraph.BindSlices(bound, null, cpu)!;
        if (PlanGraph.Metadata(widened).KernelProfile != KernelProfileDto.Merge(profile, cpu) ||
            PlanGraph.Metadata(widened).SliceInputNames != null || PlanGraph.Metadata(widened).Package != package ||
            PlanGraph.BindSlices(widened, null, profile) != null ||
            !widened.StartsWith("{\"compilation\":{", StringComparison.Ordinal))
            throw new InvalidOperationException("The graph profile was narrowed during compiler reassignment.");
        if (PlanGraph.BindSlices(original, null) != null ||
            !bound.StartsWith("{\"compilation\":{", StringComparison.Ordinal) ||
            PlanGraph.Metadata(bound).Package != package ||
            PlanGraph.Metadata(bound).KernelProfile != profile || PlanGraph.Metadata(changed).KernelProfile != profile ||
            !PlanGraph.Metadata(bound).SliceInputNames!.SetEquals(["x"]) ||
            !PlanGraph.Metadata(changed).SliceInputNames!.SetEquals(["other"]) ||
            PlanGraph.BindSlices(changed, null) != original)
            throw new InvalidOperationException("The selected feeds escaped their compiler lease.");
        Console.WriteLine("PASS automatic batch contracts, v6, exact options, current and frozen limits, output format, repeated transfers.");
        Console.WriteLine("PASS shared inputs, explicit and automatic grants, selector validation and lease replacement.");
        Console.WriteLine("PASS CPU-only source proof, accelerator refusal, immutable profile across lease replacement.");

        void Check(int count, OnnxCompilationDto? limits, int protocol = HardwareCapabilitiesDto.ProfileProtocol,
            int examples = 1, PartitioningOptionsDto? choice = null,
            CreateTaskCommand.InferenceParameters? inference = null, InferenceOptions? current = null, int stages = 1,
            IReadOnlyList<string>? slices = null, KernelProfileDto? profile = null,
            KernelProfileDto? observed = null, bool accelerated = false)
        {
            var spec = new InferenceSpec("compile", "model", TaskType.Inference, choice ?? options)
                { Compilation = limits, KernelProfile = profile };
            var plan = new ExecutionPlanSubmissionDto
            {
                TaskId = job, CompilerSubtaskId = compiler, LeaseId = Guid.NewGuid(),
                SourceModelSha256 = new string('a', 64), MicroBatchCount = count, SliceInputNames = slices,
                SourceKernelProfile = observed,
                Stages = Enumerable.Range(0, stages).Select(index => new ExecutionStageSubmissionDto
                {
                    Index = index, TopologyLevel = index, IsTerminal = index == stages - 1,
                    InputNames = [index == 0 ? "x" : $"out-{index - 1}"],
                    OutputNames = [index == stages - 1 ? "y" : $"out-{index}"],
                    PredecessorIndices = index == 0 ? [] : [index - 1],
                    EstimatedPeakMemoryBytes = 4096, ModelSizeBytes = 1024, ModelSha256 = new string('d', 64),
                    ModelBlobUri = ArtifactReference.Create(job, compiler, TaskUploadFileType.PlanStage, $"stage-{index}", "onnx")
                }).ToArray()
            };
            ExecutionPlanValidator.Validate(plan, current);
            PlanGraph.ValidateContract(plan, JsonSerializer.Serialize(spec, PlanGraph.Json),
                JsonSerializer.Serialize(new { inference = inference ?? inputs }, PlanGraph.Json), protocol, examples, accelerated);
        }

        static void Reject(Action submit)
        {
            try { submit(); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException("An automatic plan exceeded its grant.");
        }
    }
}

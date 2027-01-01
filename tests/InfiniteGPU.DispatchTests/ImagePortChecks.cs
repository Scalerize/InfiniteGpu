using System.Text.Json;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;

namespace InfiniteGPU.DispatchTests;

internal static class ImagePortChecks
{
    // An in-memory metadata-only storage origin. No SQL, credentials, network or image codecs.
    private sealed class Storage : ITaskResourceEstimator, IModelUploads
    {
        internal int Bytes { get; set; }
        public Task<TaskResourceRequirementsDto> EstimateAsync(string owner, TaskType type,
            IEnumerable<string?> artifacts, TaskResourceRequirementsDto? requested, CancellationToken ct)
        {
            Require(owner == "owner" && type == TaskType.Inference && artifacts.Count() == 1);
            return Task.FromResult(requested ?? new());
        }

        public Task<InputMeasurement> MeasureAsync(ArtifactAddress address, string owner, int headerBytes,
            CancellationToken ct)
        {
            Require(owner == "owner" && headerBytes == 0 && address.InputName == "data");
            return Task.FromResult(new InputMeasurement(Bytes));
        }

        public Task<Source?> FindModelAsync(Guid key, Guid id, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<FileRow> FindFiles(Guid key, Guid source, int version, Guid[] ids, Guid? exchangeRoot) => throw new NotSupportedException();
        public Task<UploadTicket> StageAsync(string owner, Guid key, ArtifactAddress address, int version,
            CancellationToken ct) => throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    internal static async Task RunAsync()
    {
        var storage = new Storage { Bytes = 6 };
        var task = Guid.NewGuid();
        var context = new RunContext();
        var limits = Options.Create(new InferenceOptions { MaxBinaryFiles = 2, MaxBodyMiB = 1, MaxInputMiB = 1 });
        var bindings = new ModelInputs(null!, context, storage, limits, Options.Create(new PipelineLimits()));
        var manager = new ManageTemplates(null!, null!, bindings, storage, null!, limits, null!, null!);
        var field = new ModelField("data", "binary", DataType: "uint8", Shape: [6]) { EncodedImage = true };
        var model = ArtifactReference.Create(task, Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx");
        var profile = new KernelProfileDto(KernelProfileDto.Revision, KernelProfileDto.SpecializedShapes, 1 << 2)
            { CpuOnly = true };
        var form = new TemplateDefinition("onnx", model, [field], [new("result", "binary", "npy")],
            Resources: new TaskResourceRequirementsDto { KernelProfile = profile });
        Task<TemplateDefinition> Validate(TemplateDefinition d) => manager.ValidateAsync("owner", d, default);
        var accepted = await Validate(form);
        var json = JsonSerializer.Serialize(accepted, JsonSerializerOptions.Web);
        var replay = await Validate(Present(JsonSerializer.Deserialize<TemplateDefinition>(json, JsonSerializerOptions.Web)));
        Require(replay.Inputs.Single().EncodedImage && !replay.Outputs.Single().EncodedImage &&
            replay.Resources?.KernelProfile == profile && json.Split("\"encodedImage\":true").Length == 2);
        var old = await Validate(form with { Inputs = [field with { EncodedImage = false }], Resources = null });
        foreach (var type in new[] { "String", "complex128", "uint2", "int4", "float8e8m0", "Float8E4M3FN", "float4e2m1" })
        {
            var unsupported = new ModelField("tensor", "binary", DataType: type);
            await ThrowsAsync<AdmissionException>(() => Validate(old with { Inputs = [unsupported] }));
            await ThrowsAsync<AdmissionException>(() => Validate(old with { Outputs = [unsupported] }));
        }
        await Validate(old with { Outputs = [new("result", "binary", DataType: "bfloat16")] });
        Require(!JsonSerializer.Serialize(old, JsonSerializerOptions.Web).Contains("encodedImage", StringComparison.Ordinal));

        foreach (var invalid in new[]
        {
            form with { Source = "pipeline" }, form with { Resources = null },
            form with { Outputs = [field] }, form with { Inputs = [field with { Kind = "text" }] },
            form with { Inputs = [field with { Shape = [-1, 3] }] }, form with { Inputs = [field with { Shape = null }] },
            form with { Inputs = [field with { Format = "jpg,unknown" }] },
            form with { Inputs = [field with { DataType = "float32" }] },
            form with { Resources = new TaskResourceRequirementsDto { KernelProfile = profile with { Types = 2 } } },
        })
            await ThrowsAsync<AdmissionException>(() => Validate(invalid));

        Task<BoundInputs> Bind(TemplateDefinition definition, string extension, string name = "data")
        {
            string key = ArtifactReference.Create(task, Guid.NewGuid(), TaskUploadFileType.Input, name, extension);
            return bindings.BindAsync("owner", task, definition, new(new() { ["data"] = JsonSerializer.SerializeToElement(key) }), default);
        }
        foreach (var extension in new[] { "jp2", "ppm", "png", "jpg", "bmp", "webp", "tiff" })
            Require((await Bind(replay, extension)).MaxBinaryBytes == storage.Bytes);
        await ThrowsAsync<AdmissionException>(() => Bind(replay, "unknown"));
        await ThrowsAsync<AdmissionException>(() => Bind(replay, "jpg", "different"));
        storage.Bytes = 7;
        await ThrowsAsync<AdmissionException>(() => Bind(replay, "ppm"));
        Require((await Bind(replay, "npy")).MaxBinaryBytes == 7);
        storage.Bytes = (1 << 20) + 1;
        await ThrowsAsync<AdmissionException>(() => Bind(replay with { Inputs = [field with { Shape = [-1] }] }, "jpg"));

        Task<TemplateDefinition> Inline(object bytes) => Validate(form with
        {
            Inputs = [field with { Kind = "json", Fixed = JsonSerializer.SerializeToElement(bytes) }]
        });
        await Inline(new { dtype = "uint8", shape = new[] { 6 }, data = new[] { 0, 1, 2, 3, 4, 255 } });
        await ThrowsAsync<AdmissionException>(() => Inline(new[] { 0, 1, 2, 3, 4, 256 }));
        await ThrowsAsync<AdmissionException>(() => Inline(new[] { 1, 2, 3 }));
        Console.WriteLine("PASS compressed ONNX inputs, template replay, field ownership, CPU profile and limits.");
    }
}

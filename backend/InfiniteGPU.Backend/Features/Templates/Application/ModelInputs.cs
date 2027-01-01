using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Compute.Speech;
using Microsoft.Extensions.Options;
using InfiniteGPU.Backend.Features.Templates.Domain;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record InputSlot(string Field, string Extension, int? Version = null);
internal sealed record UploadSlot(string Field, string Extension, bool Model = false);
internal sealed record UploadRequest(UploadSlot[] Files);
internal sealed record BoundInputs(Dictionary<string, JsonElement>[] Items, long MaxBinaryBytes, int SourcePixels = 0)
{
    public SourceResolution[] Resolutions { get; init; } = [];
    public WaveHeader[] Waves { get; init; } = [];
    public int CompressedAudioFrames { get; init; }
}

internal readonly record struct InputMeasurement(long Bytes, SourceResolution Resolution = default, WaveHeader Wave = default,
    bool InvalidAudio = false)
{
    internal int Pixels => Resolution.Pixels;
}

internal sealed record Source(Guid Group, string Artifact);
internal sealed record FileRow(Guid Id, string Field, string Artifact);
internal sealed record UploadTicket(string Url, DateTimeOffset Expires);
internal sealed record UploadHeadersDto([property: System.Text.Json.Serialization.JsonPropertyName("x-ms-blob-type")] string BlobType);
internal sealed record FileUploadDto(string Field, bool Model, Guid UploadId, string UploadUrl, DateTimeOffset ExpiresUtc,
    long MaxBytes, string Method, UploadHeadersDto Headers);
internal sealed record GroupUploadDto(Guid UploadGroup, IReadOnlyList<FileUploadDto> Files);
internal sealed record InputUploadDto(Guid UploadId, string UploadUrl, DateTimeOffset ExpiresUtc,
    long MaxBytes, int Version, string Method, UploadHeadersDto Headers);

internal interface IModelUploads
{
    Task<Source?> FindModelAsync(Guid key, Guid id, CancellationToken ct);
    IAsyncEnumerable<FileRow> FindFiles(Guid key, Guid source, int version, Guid[] ids, Guid? exchangeRoot);
    Task<InputMeasurement> MeasureAsync(ArtifactAddress address, string owner, int headerBytes, CancellationToken ct);
    Task<UploadTicket> StageAsync(string owner, Guid key, ArtifactAddress address, int version, CancellationToken ct);
    Task SaveAsync(CancellationToken ct);
}

internal sealed class ModelInputs(ITemplateCatalog templates, RunContext scope, IModelUploads storage,
    IOptions<InferenceOptions> limits, IOptions<PipelineLimits> pipelines)
{
    private static readonly UploadHeadersDto Headers = new("BlockBlob");

    internal async Task<string> ResolveModelAsync(string model, CancellationToken ct)
    {
        if (scope.KeyId is not Guid key || scope.TemplatesOnly || !Guid.TryParse(model, out var id) ||
            await storage.FindModelAsync(key, id, ct) is not { } found ||
            scope.UploadGroup.HasValue && found.Group != scope.UploadGroup ||
            !ArtifactReference.IsFor(found.Artifact, found.Group, id, TaskUploadFileType.Model, "model", "onnx"))
            throw new AdmissionException(422, "Use an unconsumed ONNX model uploadId from this API key.");
        scope.UploadGroup = found.Group;
        scope.Uploads = [id];
        return found.Artifact;
    }

    internal async Task<GroupUploadDto> StageDirectAsync(string owner, UploadRequest request, CancellationToken ct)
    {
        if (scope.KeyId is not Guid key || scope.TemplatesOnly)
            throw new AdmissionException(403, "Use your template's input endpoint.");
        if (request.Files is not { Length: > 0 } slots || slots.Length > limits.Value.MaxBinaryFiles + 1 ||
            slots.Any(f => f == null || f.Field is not { Length: > 0 and <= 256 } || f.Field.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(f.Field) || f.Extension is not { Length: > 0 and <= 16 } ||
                !f.Extension.All(char.IsAsciiLetterOrDigit) ||
                f.Model && (f.Field != "model" || !f.Extension.Equals("onnx", StringComparison.OrdinalIgnoreCase))) ||
            slots.Count(f => f.Model) > 1 || slots.Count(f => !f.Model) > limits.Value.MaxBinaryFiles)
            throw new AdmissionException(422, "Provide one ONNX model at most and named file inputs.");
        var group = Guid.NewGuid();
        var files = new List<FileUploadDto>(slots.Length);
        foreach (var slot in slots)
        {
            var id = Guid.NewGuid();
            var address = new ArtifactAddress(group, id, slot.Model ? TaskUploadFileType.Model : TaskUploadFileType.Input,
                slot.Field, slot.Extension.ToLowerInvariant());
            if (!ArtifactReference.TryParse(address.ToString(), out _)) throw new AdmissionException(422, "Invalid file name.");
            var upload = await storage.StageAsync(owner, key, address, 0, ct);
            files.Add(new FileUploadDto(slot.Field, slot.Model, id, upload.Url, upload.Expires,
                slot.Model ? (long)limits.Value.MaxModelMiB << 20 : InputLimit(address.FileExtension), "PUT", Headers));
        }
        await storage.SaveAsync(ct);
        return new GroupUploadDto(group, files);
    }

    internal async Task<InputUploadDto> StageAsync(string owner, Guid template, InputSlot request, CancellationToken ct)
    {
        var active = await templates.ResolveAsync(owner, template, ct);
        if (request.Version.HasValue && request.Version != active.Version)
            throw new AdmissionException(409, "The published version changed.");
        var field = active.Definition.Inputs.SingleOrDefault(i => i.Name == request.Field && Binary(i))
            ?? throw new AdmissionException(422, "Unknown binary input.");
        if (active.Definition.Source == "pipeline") field = pipelines.Value.Apply(active.Definition.Pipeline, field);
        var extension = request.Extension?.ToLowerInvariant();
        if (extension is not { Length: > 0 and <= 16 } || !extension.All(char.IsAsciiLetterOrDigit) ||
            !Allowed(field, extension)) throw new AdmissionException(422, "Unsupported input file type.");
        var id = Guid.NewGuid();
        var address = new ArtifactAddress(template, id, TaskUploadFileType.Input, field.Name, extension);
        if (!ArtifactReference.TryParse(address.ToString(), out _)) throw new AdmissionException(422, "Invalid input name.");
        var upload = await storage.StageAsync(owner, scope.KeyId!.Value, address, active.Version, ct);
        await storage.SaveAsync(ct);
        return new InputUploadDto(id, upload.Url, upload.Expires, FileLimit(field, active.Definition.Source, extension), active.Version, "PUT", Headers);
    }

    private long InputLimit(string extension) => (long)(extension.ToLowerInvariant() is "txt" or "json"
        ? Math.Min(limits.Value.MaxInputMiB, limits.Value.MaxTensorTextMiB)
        : limits.Value.MaxInputMiB) << 20;

    private long FileLimit(ModelField field, string source, string extension)
    {
        long max = InputLimit(extension);
        return source == "onnx" ? Math.Min(field.MaxBytes ?? max, max) : field.MaxBytes ?? max;
    }

    private static bool Binary(ModelField field) => field.Kind is "binary" or "image" or "audio";
    private static bool Allowed(ModelField field, string extension) =>
        (!field.EncodedImage || OnnxImageInput.IsAccepted(extension.ToLowerInvariant())) &&
        (string.IsNullOrEmpty(field.Format) || field.Format.Split(',').Contains(extension, StringComparer.OrdinalIgnoreCase));

    internal TemplateDefinition ValidatePresets(TemplateDefinition definition)
    {
        foreach (var field in definition.Inputs)
        {
            if (field.Fixed is not JsonElement value) continue;
            if (Binary(field)) throw new AdmissionException(422, "Binary files must be uploaded for each run.");
            ValidateInline(field, value, definition.Source);
        }
        return definition;
    }

    private void ValidateInline(ModelField field, JsonElement value, string source)
    {
        bool pipeline = source == "pipeline";
        long max = field.MaxBytes ?? limits.Value.MaxBodyMiB * 1048576L;
        if (source == "onnx") max = Math.Min(max, (long)limits.Value.MaxTensorTextMiB << 20);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
            field.Kind == "text" && (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())) ||
            Encoding.UTF8.GetByteCount(field.Kind == "text" ? value.GetString()! : value.GetRawText()) > max)
            throw new AdmissionException(422, $"Invalid value or size for {field.Name}.");
        if (field is { EncodedImage: true, Shape: [var length] } && !ImageBytes(value, length))
            throw new AdmissionException(422, $"Provide a uint8 byte vector of the declared length for {field.Name}.");
        if (field.Name == "labels" && pipeline &&
            (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < 1 || value.GetArrayLength() > pipelines.Value.MaxLabels ||
             value.EnumerateArray().Any(label => label.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(label.GetString()) || label.GetString()?.Length > pipelines.Value.MaxLabelCharacters)))
            throw new AdmissionException(422, $"Use up to {pipelines.Value.MaxLabels} labels of {pipelines.Value.MaxLabelCharacters} characters each.");
        if (field.Name == "word_boxes" && pipeline &&
            (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < 1 || value.GetArrayLength() > pipelines.Value.MaxWordBoxes ||
             value.EnumerateArray().Any(item => !ValidWordBox(item))))
            throw new AdmissionException(422,
                $"Provide 1 to {pipelines.Value.MaxWordBoxes} [word, [left, top, right, bottom]] pairs with integer coordinates from 0 to 1000.");
    }

    private static bool ImageBytes(JsonElement value, long length)
    {
        int? declared = null;
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("dtype", out var type) && (type.ValueKind != JsonValueKind.String ||
                !string.Equals(type.GetString(), "uint8", StringComparison.OrdinalIgnoreCase))) return false;
            if (value.TryGetProperty("shape", out var shape))
            {
                if (shape.ValueKind != JsonValueKind.Array || shape.GetArrayLength() != 1 ||
                    shape[0].ValueKind != JsonValueKind.Number || !shape[0].TryGetInt32(out int size)) return false;
                declared = size;
            }
            if (!value.TryGetProperty("data", out value)) return false;
        }
        return value.ValueKind == JsonValueKind.Array && (declared == null || declared == value.GetArrayLength()) &&
            (length < 0 || length == value.GetArrayLength()) &&
            value.EnumerateArray().All(b => b.ValueKind == JsonValueKind.Number && b.TryGetByte(out _));
    }

    private bool ValidWordBox(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2 ||
            item[0].ValueKind != JsonValueKind.String || item[0].GetString() is not { } word ||
            string.IsNullOrWhiteSpace(word) || Encoding.UTF8.GetByteCount(word) > pipelines.Value.MaxWordBytes ||
            item[1].ValueKind != JsonValueKind.Array || item[1].GetArrayLength() != 4) return false;
        Span<int> bounds = stackalloc int[4];
        int i = 0;
        foreach (var coordinate in item[1].EnumerateArray())
        {
            if (coordinate.ValueKind != JsonValueKind.Number || !coordinate.TryGetInt32(out int n) ||
                n is < 0 or > 1000) return false;
            bounds[i++] = n;
        }
        return bounds[0] <= bounds[2] && bounds[1] <= bounds[3];
    }

    internal async Task<BoundInputs> BindAsync(string owner, Guid taskId, TemplateDefinition definition, ModelRun run,
        CancellationToken ct)
    {
        var items = run.Items ?? (run.Inputs != null ? [run.Inputs] : []);
        if (run.Items != null && run.Inputs != null || items.Length < 1 || items.Length > definition.MaxItems ||
            items.Any(x => x == null))
            throw new AdmissionException(422, "Provide one inputs object or a non-empty items array within the limit.");
        var fields = definition.Inputs.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var binaries = new List<(int Index, ModelField Field, Guid Id, string? Ref)>();
        for (int i = 0; i < items.Length; i++)
        {
            var values = items[i] = new(items[i], StringComparer.Ordinal);
            if (values.Keys.Any(k => !fields.TryGetValue(k, out var f) || f.Fixed != null))
                throw new AdmissionException(422, "Unknown or fixed input field.");
            foreach (var field in definition.Inputs)
            {
                if (field.Fixed is JsonElement preset) values[field.Name] = preset;
                if (!values.TryGetValue(field.Name, out var value))
                {
                    if (field.Optional) continue;
                    throw new AdmissionException(422, $"Missing input {field.Name}.");
                }
                if (Binary(field))
                {
                    if (scope.KeyId == null && value.ValueKind == JsonValueKind.String)
                        binaries.Add((i, field, Guid.Empty, value.GetString()));
                    else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("uploadId", out var slot) &&
                             slot.ValueKind == JsonValueKind.String && slot.TryGetGuid(out var id))
                        binaries.Add((i, field, id, null));
                    else throw new AdmissionException(422, $"Use an uploadId for {field.Name}.");
                }
                else ValidateInline(field, value, definition.Source);
            }
            if (values.Count == 0) throw new AdmissionException(422, "An input is required.");
        }
        if (binaries.Count == 0) return new BoundInputs(items, 0);
        var ids = binaries.Where(b => b.Id != Guid.Empty).Select(b => b.Id).Distinct().ToArray();
        if (ids.Length > limits.Value.MaxBinaryFiles) throw new AdmissionException(413, "Too many files.");
        var records = new Dictionary<Guid, FileRow>(ids.Length);
        if (scope.KeyId is Guid key)
        {
            if ((scope.TemplateId ?? scope.UploadGroup) is not Guid source)
                throw new AdmissionException(422, "Supply the uploadGroup from /v1/uploads.");
            // A continuation can reuse only the exact files consumed by the first
            // step. ToolConversation already checked key, version and input digest.
            var root = scope.PreviousToolTaskId.HasValue ? scope.ToolRootId : null;
            await foreach (var record in storage.FindFiles(key, source, scope.Version ?? 0, ids, root).WithCancellation(ct))
                records.Add(record.Id, record);
            if (root == null) scope.Uploads = scope.Uploads.Union(ids).ToArray();
        }
        // A batch may use the same image or audio file in many rows. Verify and measure each
        // physical object once, then account for it separately in every row that references it.
        var positions = new int[binaries.Count];
        var lookup = new Dictionary<string, int>(StringComparer.Ordinal);
        var files = new List<(ArtifactAddress Address, JsonElement Value, long Limit)>();
        for (int n = 0; n < binaries.Count; ++n)
        {
            var slot = binaries[n];
            var reference = slot.Ref;
            if (records.TryGetValue(slot.Id, out var record) && record.Field == slot.Field.Name)
                reference = record.Artifact;
            if (reference == null) throw new AdmissionException(422, "Upload missing, expired or assigned to another field.");
            if (!lookup.TryGetValue(reference, out var position))
            {
                if (!ArtifactReference.TryParse(reference, out var file) || file.TaskId != (scope.TemplateId ?? scope.UploadGroup ?? taskId) ||
                    file.FileType != TaskUploadFileType.Input || !Allowed(slot.Field, file.FileExtension))
                    throw new AdmissionException(422, "Upload missing, expired or assigned to another field.");
                if (files.Count >= limits.Value.MaxBinaryFiles) throw new AdmissionException(413, "Too many files.");
                position = files.Count;
                lookup.Add(reference, position);
                var maxBytes = FileLimit(slot.Field, definition.Source, file.FileExtension);
                if (scope.UploadGroup.HasValue) maxBytes = Math.Min(maxBytes, (long)limits.Value.MaxInputMiB << 20);
                files.Add((file, JsonSerializer.SerializeToElement(reference), maxBytes));
            }
            if (files[position].Address.InputName != slot.Field.Name)
                throw new AdmissionException(422, "Upload assigned to another field.");
            positions[n] = position;
        }
        if (scope.StudioTurn is { } turn) turn.Artifacts = lookup.Keys.ToList();
        var measurements = new InputMeasurement[files.Count];
        var headerBytes = definition.Source == "pipeline" ? pipelines.Value.MediaProbeKiB << 10 : 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 }, async (index, token) =>
            {
                var file = files[index];
                var info = await storage.MeasureAsync(file.Address, owner, headerBytes, token);
                if (info.Bytes > file.Limit) throw new AdmissionException(413, "File size exceeds the input limit.");
                if (info.InvalidAudio)
                    throw new AdmissionException(422, "Invalid audio file. Supply a complete WAV or FLAC recording matching the upload format.");
                if (info.Pixels > pipelines.Value.MaxImagePixels)
                    throw new AdmissionException(422, "The image or video frame exceeds the configured pixel limit.");
                measurements[index] = info;
            });
        int pixels = 0;
        var resolutions = new HashSet<SourceResolution>();
        // Preserve the input order, including repeated uploads, for per-item decoder windows.
        var waves = new List<WaveHeader>();
        int compressedFrames = 0;
        var totals = new long[items.Length];
        for (int n = 0; n < binaries.Count; ++n)
        {
            var slot = binaries[n];
            var info = measurements[positions[n]];
            if (slot.Field is { EncodedImage: true, Shape: [> 0 and var length] } &&
                OnnxImageInput.IsImageFile(files[positions[n]].Address.FileExtension.ToLowerInvariant()) && length != info.Bytes)
                throw new AdmissionException(422, "The image file length does not match the expected uint8 tensor.");
            totals[slot.Index] = checked(totals[slot.Index] + info.Bytes);
            if (slot.Field.Name == "audio")
            {
                waves.Add(info.Wave);
                if (files[positions[n]].Address.FileExtension.Equals("flac", StringComparison.OrdinalIgnoreCase))
                    compressedFrames = Math.Max(compressedFrames, info.Wave.Frames > 0 ? info.Wave.Frames : Array.MaxLength);
            }
            if (headerBytes > 0 && slot.Field.Name is "image" or "video")
            {
                pixels = Math.Max(pixels, info.Pixels == 0 ? pipelines.Value.MaxImagePixels : info.Pixels);
                resolutions.Add(info.Resolution);
            }
            items[slot.Index][slot.Field.Name] = files[positions[n]].Value;
        }
        return new BoundInputs(items, totals.Max(), pixels)
        {
            Resolutions = resolutions.Contains(default) ? [] : [.. resolutions],
            Waves = [.. waves], CompressedAudioFrames = compressedFrames
        };
    }
}

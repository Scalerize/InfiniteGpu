namespace InfiniteGPU.Contracts.Models;

public readonly record struct ArtifactAddress(
    Guid TaskId, Guid SubtaskId, TaskUploadFileType FileType, string InputName, string FileExtension)
{
    public override string ToString() => ArtifactReference.Create(TaskId, SubtaskId, FileType, InputName, FileExtension);
}

/// <summary>Stable task-scoped references. Storage credentials never belong in job metadata.</summary>
public static class ArtifactReference
{
    public const string Path = "/api/tasks/artifact";

    public static string Create(Guid taskId, Guid subtaskId, TaskUploadFileType fileType, string inputName, string fileExtension) =>
        $"{Path}?taskId={taskId:D}&subtaskId={subtaskId:D}&fileType={(int)fileType}&inputName={Uri.EscapeDataString(inputName)}&fileExtension={Uri.EscapeDataString(fileExtension)}";

    public static bool IsFor(string? uri, Guid taskId, Guid subtaskId, TaskUploadFileType fileType,
        string inputName, string fileExtension) =>
        string.Equals(uri, Create(taskId, subtaskId, fileType, inputName, fileExtension), StringComparison.Ordinal);

    public static bool TryParse(string? uri, out ArtifactAddress address)
    {
        address = default;
        if (uri is not { Length: > 0 and <= 2048 } || !uri.StartsWith(Path + "?", StringComparison.Ordinal))
            return false;
        var fields = uri[(Path.Length + 1)..].Split('&', 6);
        if (fields.Length != 5 || !Guid.TryParseExact(Value(fields[0]), "D", out var taskId) || taskId == Guid.Empty ||
            !Guid.TryParseExact(Value(fields[1]), "D", out var subtaskId) || subtaskId == Guid.Empty ||
            !int.TryParse(Value(fields[2]), out var type) || !Enum.IsDefined((TaskUploadFileType)type)) return false;
        string name = Uri.UnescapeDataString(Value(fields[3]));
        string extension = Value(fields[4]);
        if (name.Length > 512 || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            extension.Length is < 1 or > 16 || !extension.All(char.IsAsciiLetterOrDigit)) return false;
        var parsed = new ArtifactAddress(taskId, subtaskId, (TaskUploadFileType)type, name, extension);
        if (!string.Equals(uri, parsed.ToString(), StringComparison.Ordinal)) return false;
        address = parsed;
        return true;
    }

    private static string Value(string pair) => pair[(pair.IndexOf('=') + 1)..];
}

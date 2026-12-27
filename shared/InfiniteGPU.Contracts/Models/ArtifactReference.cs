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
    public const int MaximumLength = 2048;
    public const int MaximumNameLength = 512;

    public static bool ValidName(string? name)
    {
        if (name is not { Length: > 0 and <= MaximumNameLength } || string.IsNullOrWhiteSpace(name)) return false;
        foreach (char c in name)
            if (char.IsControl(c)) return false;
        return true;
    }

    // Keep data formats open-ended. A model must not turn a download into a runnable file.
    public static string DownloadExtension(string extension)
    {
        if (extension.Length is < 1 or > 16 || !extension.All(char.IsAsciiLetterOrDigit)) return "bin";
        return extension.ToLowerInvariant() switch
        {
            "ade" or "adp" or "apk" or "app" or "application" or "appx" or "appxbundle" or "asp" or "aspx" or
            "bas" or "bat" or "chm" or "cmd" or "com" or "cpl" or "crt" or "diagcab" or "dll" or
            "drv" or "exe" or "gadget" or "hlp" or "hta" or "htm" or "html" or "inf" or "ins" or
            "isp" or "jar" or "jnlp" or "js" or "jse" or "lnk" or "mad" or "maf" or "mag" or
            "mam" or "maq" or "mar" or "mas" or "mau" or "mav" or "maw" or "mda" or "mdb" or
            "mde" or "mdt" or "mdw" or "mdz" or "mht" or "mhtml" or "mjs" or "msc" or "msh" or
            "msh1" or "msh1xml" or "msh2" or "msh2xml" or "mshxml" or "msi" or "msix" or "msixbundle" or "msp" or
            "mst" or "ocx" or "ops" or "pcd" or "pif" or "pl" or "prf" or "prg" or "ps1" or
            "ps1xml" or "ps2" or "ps2xml" or "psc1" or "psc2" or "psd1" or "psm1" or "py" or "pyw" or
            "reg" or "rdp" or "scf" or "scr" or "sct" or "sh" or "shb" or "shs" or "sys" or
            "url" or "vb" or "vbe" or "vbs" or "vhd" or "vhdx" or "vsmacros" or "vsw" or "webpnp" or
            "website" or "ws" or "wsc" or "wsf" or "wsh" or "xaml" or "xbap" or "xhtml" or "xla" or
            "xlam" or "xll" => "bin",
            var value => value
        };
    }

    public static string Create(Guid taskId, Guid subtaskId, TaskUploadFileType fileType, string inputName, string fileExtension) =>
        $"{Path}?taskId={taskId:D}&subtaskId={subtaskId:D}&fileType={(int)fileType}&inputName={Uri.EscapeDataString(inputName)}&fileExtension={Uri.EscapeDataString(fileExtension)}";

    public static bool IsFor(string? uri, Guid taskId, Guid subtaskId, TaskUploadFileType fileType,
        string inputName, string fileExtension) =>
        string.Equals(uri, Create(taskId, subtaskId, fileType, inputName, fileExtension), StringComparison.Ordinal);

    public static bool TryParse(string? uri, out ArtifactAddress address)
    {
        address = default;
        if (uri is not { Length: > 0 and <= MaximumLength } || !uri.StartsWith(Path + "?", StringComparison.Ordinal))
            return false;
        var fields = uri[(Path.Length + 1)..].Split('&', 6);
        if (fields.Length != 5 || !Guid.TryParseExact(Value(fields[0]), "D", out var taskId) || taskId == Guid.Empty ||
            !Guid.TryParseExact(Value(fields[1]), "D", out var subtaskId) || subtaskId == Guid.Empty ||
            !int.TryParse(Value(fields[2]), out var type) || !Enum.IsDefined((TaskUploadFileType)type)) return false;
        string name = Uri.UnescapeDataString(Value(fields[3]));
        string extension = Value(fields[4]);
        if (!ValidName(name) ||
            extension.Length is < 1 or > 16 || !extension.All(char.IsAsciiLetterOrDigit)) return false;
        var parsed = new ArtifactAddress(taskId, subtaskId, (TaskUploadFileType)type, name, extension);
        if (!string.Equals(uri, parsed.ToString(), StringComparison.Ordinal)) return false;
        address = parsed;
        return true;
    }

    private static string Value(string pair) => pair[(pair.IndexOf('=') + 1)..];
}

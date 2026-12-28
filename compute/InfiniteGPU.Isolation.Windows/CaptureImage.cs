using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Only the converter packaged with this desktop can supply an executable.</summary>
internal static partial class CaptureImage
{
    internal static string Package(string installation)
    {
        string index = Path.Combine(installation, "Capture", "runtime.index");
        return File.Exists(index) ? index : Path.ChangeExtension(index, ".zip");
    }

    internal static bool IsLayout(string path) => Path.GetFileName(path) == "runtime.index";

    internal static string Digest(string path)
    {
        if (Path.GetFileName(path) != "runtime.zip" && !IsLayout(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("Invalid capture runtime location.");
        var proof = new FileInfo(Path.ChangeExtension(path, ".sha256"));
        if (!proof.Exists || proof.Length != 64 || (proof.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Missing capture runtime digest.");
        var digest = File.ReadAllText(proof.FullName);
        if (digest.Length != 64 || Array.Exists(digest.ToCharArray(), c => !char.IsAsciiHexDigit(c)))
            throw new InvalidDataException("Invalid capture runtime digest.");
        return digest;
    }

    private static FileStream OpenVerified(string path, long limit, CancellationToken ct)
    {
        string digest = Digest(path);
        ct.ThrowIfCancellationRequested();
        var stream = File.OpenRead(path);
        try
        {
            if (stream.Length < 1 || stream.Length > limit || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                !string.Equals(digest, Convert.ToHexString(SHA256.HashData(stream)), StringComparison.OrdinalIgnoreCase))
                throw Damaged();
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static InvalidDataException Damaged() =>
        new("The capture runtime is damaged. Reinstall the desktop app.");

    internal static string Extract(string path, string target, CancellationToken ct)
    {
        using var stream = OpenVerified(path, 1024L * 1024 * 1024, ct);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count is < 4 or > 80_000)
            throw new InvalidDataException("Unexpected capture runtime file count.");
        long remaining = 2L << 30;
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string name = item.FullName;
            if (name.Length is < 1 or > 1024 || name.Contains('\\') || name.Contains(':') ||
                name.StartsWith('/') || item.Length > remaining || Array.Exists(name.Split('/'),
                    part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')))
                throw new InvalidDataException("Unexpected capture runtime entry.");
            remaining -= item.Length;
            string file = Path.Combine(target, name);
            string directory = Path.GetDirectoryName(file)!;
            if (directories.Add(directory)) Directory.CreateDirectory(directory);
            item.ExtractToFile(file, overwrite: false);
        }
        return Interpreter(target);
    }

    private static string Interpreter(string target)
    {
        foreach (string file in new[] { "desktop.py", "python.exe", "python312.dll", "python312._pth" })
            if (!File.Exists(Path.Combine(target, file))) throw new InvalidDataException("Incomplete capture runtime.");
        return Path.Combine(target, "python.exe");
    }
}

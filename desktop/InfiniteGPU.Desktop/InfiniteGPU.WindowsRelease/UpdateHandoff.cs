using System;
using System.IO;

namespace InfiniteGPU.Desktop.Services.Updates;

/// <summary>Length-bounded messages on the private pipes inherited by the relauncher.
/// No URLs, executable paths, MSI properties or command-line arguments come from the page.</summary>
internal sealed record UpdateHandoff(int ParentId, long StartedUtc, Guid Slot, byte[] Metadata, byte[] Signature)
{
    internal const string Helper = "InfiniteGPU.Updater.exe";
    internal const string FailedArgument = "--update-failed";
    internal const string InstallGate = @"Local\InfiniteGPU.Desktop.Install.x64";
    internal const byte Ready = 1;
    internal const byte Commit = 2;

    internal static string DesktopPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "Scalerize", "InfiniteGpu", "InfiniteGPU.Desktop.exe");
    internal static string Cache => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InfiniteGPU", "Updates", "stable");

    internal string PackagePath(string cache, ReleaseManifest release)
    {
        var folder = Slot == Guid.Empty ? cache : Path.Combine(cache, Slot.ToString("N"));
        if ((File.GetAttributes(cache) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid update folder.");
        return Path.Combine(folder, release.FileName);
    }

    internal void Write(Stream stream)
    {
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(ParentId);
        writer.Write(StartedUtc);
        writer.Write(Slot.ToByteArray());
        writer.Write(Metadata.Length);
        writer.Write(Metadata);
        writer.Write(Signature);
    }

    internal static UpdateHandoff Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        var parent = reader.ReadInt32();
        long started = reader.ReadInt64();
        var slot = new Guid(ReadBytes(16));
        int size = reader.ReadInt32();
        if (parent <= 0 || started <= 0 || size is < 1 or > ReleaseManifest.MaxManifestBytes)
            throw new InvalidDataException("Invalid update request.");
        return new(parent, started, slot, ReadBytes(size), ReadBytes(ReleaseManifest.SignatureBytes));

        byte[] ReadBytes(int count)
        {
            var bytes = reader.ReadBytes(count);
            return bytes.Length == count ? bytes : throw new EndOfStreamException();
        }
    }
}

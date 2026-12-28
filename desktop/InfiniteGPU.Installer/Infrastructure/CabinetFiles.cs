using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.Installer.Infrastructure;

internal sealed class Workspace : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("InfiniteGPU-MSI-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
    }
}

internal static class CabinetFiles
{
    public static string Pack(Cabinet cabinet, string root)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, $"pack-{cabinet.Number}")).FullName;
        string output = Path.Combine(work, cabinet.Name);
        var directives = new StringBuilder()
            .AppendLine(".OPTION EXPLICIT")
            .AppendLine(".Set Cabinet=on")
            .AppendLine(".Set Compress=on")
            .AppendLine(".Set CompressionType=MSZIP")
            .AppendLine(".Set DiskDirectoryTemplate=.")
            .AppendLine(".Set MaxDiskSize=0")
            .AppendLine(".Set MaxCabinetSize=0")
            .AppendLine(".Set CabinetNameTemplate=" + cabinet.Name);

        // Only opaque ASCII IDs enter MakeCab's directive file. Source paths and actual names
        // are never parsed by a command shell or the legacy ANSI directive parser.
        foreach (var file in cabinet.Files)
        {
            using var input = File.OpenRead(file.Source);
            using var copy = new FileStream(Path.Combine(work, file.Id), FileMode.CreateNew, FileAccess.Write);
            input.CopyTo(copy);
            directives.AppendLine(file.Id);
        }
        File.WriteAllText(Path.Combine(work, "files.ddf"), directives.ToString(), Encoding.ASCII);
        var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe"))
        {
            ArgumentList = { "/V0", "/F", "files.ddf" },
            WorkingDirectory = work,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(command) ?? throw new IOException("Unable to start Windows MakeCab.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(15)))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new TimeoutException("Windows MakeCab did not finish in time.");
        }
        if (process.ExitCode != 0 || !File.Exists(output) || Directory.EnumerateFiles(work, "*.cab").Count() != 1)
            throw new IOException($"Windows MakeCab failed. {stderr.GetAwaiter().GetResult()} {stdout.GetAwaiter().GetResult()}");
        foreach (var file in cabinet.Files) File.Delete(Path.Combine(work, file.Id));
        return output;
    }

    /// <summary>Extract only the expected opaque IDs, in order, and compare every uncompressed byte by SHA-256.</summary>
    internal static void Verify(string cabinetFile, Cabinet expected, string work,
        Action<Payload, Stream>? onVerifiedFile = null)
    {
        int index = 0;
        Exception? error = null;
        bool success = SetupIterateCabinet(cabinetFile, 0, Inspect, 0);
        if (error is not null) throw new InvalidDataException($"Invalid contents of {expected.Name}.", error);
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to extract {expected.Name}.");
        if (index != expected.Files.Count) throw new InvalidDataException("A cabinet is missing files.");
        foreach (var payload in expected.Files)
        {
            var path = Path.Combine(work, payload.Id);
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length != payload.Size || Convert.ToHexString(SHA256.HashData(stream)) != payload.Sha256)
                    throw new InvalidDataException($"Extracted content differs for {payload.Path}.");
                if (onVerifiedFile != null)
                {
                    stream.Position = 0;
                    onVerifiedFile(payload, stream);
                }
            }
            File.Delete(path);
        }
        return;

        uint Inspect(nint context, uint notification, nint first, nint second)
        {
            try
            {
                if (notification == CabinetInfo) return 0;
                if (notification == FileExtracted)
                {
                    uint code = (uint)Marshal.ReadInt32(first, 2 * IntPtr.Size);
                    if (code != 0) throw new Win32Exception((int)code);
                    return 0;
                }
                if (notification != FileInCabinet || index >= expected.Files.Count)
                    throw new InvalidDataException("Unexpected file or continuation cabinet.");
                var data = Marshal.PtrToStructure<FileInfoHeader>(first);
                var payload = expected.Files[index++];
                if (Marshal.PtrToStringUni(data.Name) != payload.Id || data.Size != payload.Size)
                    throw new InvalidDataException($"Unexpected ID, order or size for {payload.Path}.");
                string destination = Path.Combine(work, payload.Id);
                if (destination.Length >= 260 || File.Exists(destination))
                    throw new IOException("Invalid temporary extraction location.");
                char[] target = (destination + '\0').ToCharArray();
                Marshal.Copy(target, 0, first + TargetOffset, target.Length);
                return 1; // FILEOP_DOIT
            }
            catch (Exception exception)
            {
                error ??= exception;
                return notification == FileInCabinet ? 0u : 13u; // FILEOP_ABORT or ERROR_INVALID_DATA
            }
        }
    }

    private const uint CabinetInfo = 0x10, FileInCabinet = 0x11, FileExtracted = 0x13;
    private static readonly int TargetOffset = (int)Marshal.OffsetOf<FileInfoHeader>(nameof(FileInfoHeader.Target));

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoHeader
    {
        public nint Name;
        public uint Size, Error;
        public ushort Date, Time, Attributes, Target;
    }

    private delegate uint Notification(nint context, uint notification, nint first, nint second);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupIterateCabinet(string file, uint reserved, Notification callback, nint context);
}

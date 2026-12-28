using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Validate and read a single-link file from the same local file handle.</summary>
[SupportedOSPlatform("windows")]
internal static class CaptureFiles
{
    // Windows device aliases remain reserved when an extension is present.
    private static readonly Regex Device = new(
        @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³]) *(?:\.|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static void RequireLocalPath(string path)
    {
        if (path.Length is < 4 or > 2048 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(3).IndexOfAny(':', '/') >= 0 ||
            !string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new InvalidDataException("A local file is required.");
        foreach (var segment in path[3..].Split('\\'))
        {
            if (segment.Length is 0 or > 255 || segment[^1] is ' ' or '.' || Device.IsMatch(segment))
                throw Invalid();
            foreach (char c in segment)
                if (char.IsControl(c) || c is '\u061c' or '\u200e' or '\u200f' or
                    >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')
                    throw Invalid();
        }
        for (var folder = Directory.GetParent(path); folder != null; folder = folder.Parent)
            if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked folders are not supported.");
    }

    internal static async Task<byte[]> ReadAsync(string path, long maximum, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireLocalPath(path);
        const FileAttributes forbidden = FileAttributes.ReparsePoint | FileAttributes.Directory |
                                         FileAttributes.Offline | FileAttributes.Device;
        if ((File.GetAttributes(path) & forbidden) != 0) throw Invalid();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (!GetFileInformationByHandle(file.SafeFileHandle, out var info) ||
            (info.Attributes & forbidden) != 0 || info.NumberOfLinks != 1)
            throw Invalid();
        var resolved = new StringBuilder(path.Length + 16);
        uint count = GetFinalPathNameByHandleW(file.SafeFileHandle, resolved, (uint)resolved.Capacity, 0);
        if (count == 0 || count >= resolved.Capacity ||
            !string.Equals(resolved.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase))
            throw Invalid();
        long length = file.Length;
        if (length <= 0 || length > maximum || length > Array.MaxLength)
            throw new InvalidDataException("Missing or oversized local file.");
        byte[] bytes = GC.AllocateUninitializedArray<byte>((int)length);
        await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (file.Length != length) throw Invalid();
        return bytes;
    }

    private static InvalidDataException Invalid() => new("Unexpected capture file or link.");

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal FileAttributes Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, LastAccess, LastWrite;
        internal uint Volume, SizeHigh, SizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);
}

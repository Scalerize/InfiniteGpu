using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services.Updates;

/// <summary>Stage only the relauncher outside the installation. Windows Installer owns every live file.</summary>
internal static class UpdateLauncher
{
    private const string Prefix = "restart-";
    private static string Source => Path.Combine(AppContext.BaseDirectory, UpdateHandoff.Helper);

    internal static bool Available
    {
        get
        {
            if (!Environment.Is64BitProcess || !File.Exists(Source) ||
                !string.Equals(Environment.ProcessPath, UpdateHandoff.DesktopPath, StringComparison.OrdinalIgnoreCase))
                return false;
            using var user = WindowsIdentity.GetCurrent();
            // The updater must not run a user-writable executable from an elevated process.
            return !new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    internal static async Task<bool> StartAsync(ValidatedPackage package, Func<Task<bool>> pause, CancellationToken ct)
    {
        if (!Available) throw new InvalidOperationException("The update helper is unavailable.");
        using var parent = Process.GetCurrentProcess();
        var folder = Path.GetDirectoryName(package.File.Path)!;
        Guid slot = Guid.Empty;
        if (!string.Equals(folder, UpdateHandoff.Cache, StringComparison.OrdinalIgnoreCase) &&
            !Guid.TryParseExact(Path.GetFileName(folder), "N", out slot))
            throw new InvalidDataException("Invalid package folder.");
        var request = new UpdateHandoff(parent.Id, parent.StartTime.ToUniversalTime().Ticks, slot,
            package.Metadata, package.Signature);
        if (!string.Equals(request.PackagePath(UpdateHandoff.Cache, package.Manifest), package.File.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected package location.");

        string work = Path.Combine(UpdateHandoff.Cache, Prefix + Guid.NewGuid().ToString("N"));
        if ((Directory.CreateDirectory(work).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid staging folder.");
        string copy = Path.Combine(work, UpdateHandoff.Helper);
        bool committed = false;
        try
        {
            await using var held = await StageAsync(Source, copy, ct).ConfigureAwait(false);
            using var child = Process.Start(new ProcessStartInfo(copy)
            {
                UseShellExecute = false, WorkingDirectory = work, RedirectStandardInput = true,
                RedirectStandardOutput = true, CreateNoWindow = true
            }) ?? throw new IOException("Unable to start the update helper.");
            await using var channel = child.StandardInput.BaseStream;
            request.Write(channel);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            byte[] answer = new byte[1];
            await child.StandardOutput.BaseStream.ReadExactlyAsync(answer, deadline.Token).ConfigureAwait(false);
            if (answer[0] != UpdateHandoff.Ready)
                throw new InvalidDataException("The package was rejected.");
            ct.ThrowIfCancellationRequested();
            // Closing the pipe before Commit aborts the handoff, even if the desktop later exits.
            if (!await pause().ConfigureAwait(false)) return false;
            ct.ThrowIfCancellationRequested();
            channel.WriteByte(UpdateHandoff.Commit);
            channel.Flush();
            committed = true;
            return true;
        }
        finally
        {
            if (!committed) Remove(work);
        }
    }

    internal static async Task<FileStream> StageAsync(string source, string copy, CancellationToken ct)
    {
        await using var original = File.OpenRead(source);
        await using (var destination = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await original.CopyToAsync(destination, ct).ConfigureAwait(false);
        original.Position = 0;
        var info = new SavedDownload(copy, ReleaseManifest.Feed, original.Length,
            await SHA256.HashDataAsync(original, ct).ConfigureAwait(false));
        return await info.LockVerifiedAsync(ct).ConfigureAwait(false);
    }

    internal static void Clean(string cache)
    {
        try
        {
            if (!Directory.Exists(cache) || File.GetAttributes(cache).HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var path in Directory.EnumerateDirectories(cache, Prefix + "*", SearchOption.TopDirectoryOnly))
                if (Guid.TryParseExact(Path.GetFileName(path).AsSpan(Prefix.Length), "N", out _)) Remove(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Remove(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
            File.Delete(Path.Combine(path, UpdateHandoff.Helper));
            Directory.Delete(path, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

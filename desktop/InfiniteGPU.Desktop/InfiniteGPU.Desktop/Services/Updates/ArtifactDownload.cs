using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services.Updates;

/// <summary>The native save dialog accepts only relative API references. The authenticated API resolves storage.</summary>
internal sealed record ArtifactDownload(ArtifactAddress Reference, string SuggestedName, string Extension)
{
    internal static ArtifactDownload? Parse(string? address)
    {
        if (!ArtifactReference.TryParse(address, out var item)) return null;
        string extension = item.FileExtension.ToLowerInvariant() switch
        {
            "onnx" or "npy" or "npz" or "json" or "jsonl" or "txt" or "csv" or "safetensors" or
            "bin" or "ckpt" or "igt" or "png" or "jpg" or "jpeg" or "webp" or "mp4" or "wav" => "." + item.FileExtension.ToLowerInvariant(),
            _ => ".bin"
        };
        string name = new(item.InputName.Take(72).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        return new(item, "tensor-" + name + extension, extension);
    }

    internal bool Accepts(string path)
    {
        // The only path accepted here is a drive-qualified file from the Windows save dialog.
        // Reject normalization, alternate streams, UNC, device aliases and bidi overrides.
        if (path is not { Length: >= 5 and <= 1024 } || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' ||
            !string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase) ||
            !path[3..].Split('\\').All(SafeName)) return false;
        string name = Path.GetFileNameWithoutExtension(path);
        return SafeName(name);
    }

    private static bool SafeName(string name)
    {
        if (name.Length is 0 or > 255 || name != name.Trim() || name.EndsWith('.') ||
            name.AsSpan().IndexOfAny("<>:\"/|?*") >= 0 ||
            name.Any(c => char.IsControl(c) || c is '\u061c' or '\u200e' or '\u200f' or
                >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')) return false;
        string prefix = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return prefix is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(prefix.Length == 4 && prefix[..3] is "COM" or "LPT" && (char.IsDigit(prefix[3]) || "¹²³".Contains(prefix[3])));
    }

    internal bool IsLocal(string path)
    {
        if (!Accepts(path) || new DriveInfo(path[..3]).DriveType is not
            (DriveType.Fixed or DriveType.Removable or DriveType.Ram)) return false;
        for (var folder = Directory.GetParent(path); folder != null; folder = folder.Parent)
            if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        return true;
    }

    internal async Task SaveAsync(HttpClient client, IAttachmentPolicy policy, Uri source, string destination,
        Action<long, long?> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsLocal(destination) || File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("Choose a new local file.");

        // Windows Attachment Manager may prompt, quarantine or modify a file. Scan a new
        // file with the same name on the same volume. Neither failure cleanup nor a canceled
        // scan may touch a different file which appeared at the user's chosen destination.
        string folder = Path.Combine(Path.GetDirectoryName(destination)!, $".InfiniteGPU-{Guid.NewGuid():N}");
        string candidate = Path.Combine(folder, Path.GetFileName(destination));
        if (Directory.Exists(folder)) throw new IOException("The temporary folder is in use.");
        Directory.CreateDirectory(folder);
        bool scanned = false;
        try
        {
            await VerifiedDownload.SaveAsync(client, policy, source, candidate, int.MaxValue, null, null,
                (received, total) =>
                {
                    if (received == 0) throw new InvalidDataException("This task file is empty.");
                    progress(received, total);
                }, ct).ConfigureAwait(false);
            scanned = true;
            if (!IsLocal(destination)) throw new IOException("The selected directory changed.");
            ct.ThrowIfCancellationRequested();
            File.Move(candidate, destination, overwrite: false);
            scanned = false;
        }
        finally
        {
            try
            {
                if (scanned) File.Delete(candidate);
                Directory.Delete(folder, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal async Task<Uri> ResolveAsync(HttpClient api, string token, string storageHost, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Any(c => c <= ' ' || c >= 127) ||
            api.BaseAddress is not { IsAbsoluteUri: true } host || host.UserInfo.Length != 0 ||
            !(host.Scheme == Uri.UriSchemeHttps && host.IsDefaultPort || host.Scheme == Uri.UriSchemeHttp && host.IsLoopback))
            throw new UnauthorizedAccessException("Sign in to save task files.");

        var endpoint = new Uri(host, Reference.ToString());
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect) ||
            response.RequestMessage?.RequestUri != endpoint || response.Headers.Location is not { IsAbsoluteUri: true } target ||
            !MatchesReference(target, storageHost))
            throw new InvalidDataException("This is not a task file location.");
        return target;
    }

    // Mirror TaskArtifactStorage.Resolve. Only the authenticated API knows the owner and
    // producing lease. Check their shape and bind everything else to the requested artifact.
    private bool MatchesReference(Uri uri, string storageHost)
    {
        if (uri.OriginalString.Length > 8192 || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || !uri.IsWellFormedOriginalString() ||
            !string.Equals(uri.IdnHost, storageHost, StringComparison.OrdinalIgnoreCase) ||
            !uri.OriginalString.StartsWith($"https://{storageHost}{uri.AbsolutePath}?", StringComparison.OrdinalIgnoreCase) ||
            !ReadOnlyBlob(uri.Query)) return false;

        string[] fields = uri.AbsolutePath.Split('/');
        if (fields.Length != 9 || fields[1].Length is < 3 or > 63 ||
            !fields[1].All(c => char.IsAsciiLetterOrDigit(c) || c == '-') || fields[2] != "v2" ||
            !IsDigest(fields[3]) || fields[4] != Reference.TaskId.ToString("N") ||
            fields[5] != Reference.SubtaskId.ToString("N") ||
            fields[7] != ((int)Reference.FileType).ToString(System.Globalization.CultureInfo.InvariantCulture)) return false;
        bool source = Reference.FileType is TaskUploadFileType.Model or TaskUploadFileType.Input;
        if (source ? fields[6] != "source" : !IsDigest(fields[6])) return false;
        string name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Reference.InputName)));
        return fields[8] == $"{name}.{Reference.FileExtension}";

        static bool IsDigest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
    }

    private static bool ReadOnlyBlob(string query)
    {
        if (query.Length < 2) return false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in query[1..].Split('&'))
        {
            int equals = field.IndexOf('=');
            if (equals <= 0 || equals == field.Length - 1) return false;
            string key = field[..equals];
            if (!key.All(char.IsAsciiLetterLower) || !keys.Add(key) ||
                key == "sp" && field != "sp=r" || key == "spr" && field != "spr=https" ||
                key == "sr" && field != "sr=b") return false;
        }
        return keys.Contains("sig") && keys.Contains("sp") && keys.Contains("spr") && keys.Contains("sr");
    }
}

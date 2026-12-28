using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Desktop.Services.Updates;
using InfiniteGPU.Installer.Domain;
using InfiniteGPU.Installer.Infrastructure;

namespace InfiniteGPU.RollbackCheck;

internal sealed record ImageProof(string Version, string MsiSha256, long MsiBytes,
    int Files, long PayloadBytes, string TreeSha256);

internal sealed class ReleaseImage : IDisposable
{
    private readonly FileStream _file;
    private readonly ReleaseManifest _manifest;
    internal Version Version { get; }
    internal string PathOnGuest => _file.Name;
    internal string ProductCode => Product.StableCode("Product", Version.ToString(3));

    internal ReleaseImage(string folder, Version previous)
    {
        folder = DisposableGuest.DirectoryOnGuest(folder);
        var metadata = DisposableGuest.ReadSmall(Path.Combine(folder, Product.Manifest), ReleaseManifest.MaxManifestBytes);
        var signature = DisposableGuest.ReadSmall(Path.Combine(folder, Product.Manifest + ".sig"), ReleaseManifest.SignatureBytes);
        _manifest = ReleaseManifest.Verify(metadata, signature, ReleaseManifest.EmbeddedKey(), previous);
        Version = Version.Parse(_manifest.Version);
        Product.ValidateVersion(Version, previous);

        // Hold both locked MSI files until after the final verification. Never
        // accept a file name, property string or action from the command line.
        _file = DisposableGuest.OpenLocal(Path.Combine(folder, _manifest.FileName));
        try
        {
            if (_file.Length != _manifest.Size ||
                Convert.ToHexStringLower(SHA256.HashData(_file)) != _manifest.Sha256)
                throw new InvalidDataException("Package differs from signed release.");
            using var database = new MsiDatabase(PathOnGuest);
            var properties = database.Rows("Property", "Property", "Value").ToDictionary(r => r[0], r => r[1]);
            if (database.Summary(7) != "x64;1033" || properties["ALLUSERS"] != "1" ||
                properties["ProductName"] != Product.Name || properties["Manufacturer"] != Product.Manufacturer ||
                properties["UpgradeCode"] != Product.UpgradeCode || properties["ProductCode"] != ProductCode ||
                properties["ProductVersion"] != _manifest.Version || properties["REBOOT"] != "ReallySuppress")
                throw new InvalidDataException("Unexpected product or installation mode.");
            var sequence = database.Rows("InstallExecuteSequence", "Action", "Sequence")
                .ToDictionary(r => r[0], r => int.Parse(r[1], System.Globalization.CultureInfo.InvariantCulture));
            if (!(sequence["InstallInitialize"] < sequence["RemoveExistingProducts"] &&
                sequence["RemoveExistingProducts"] < sequence["InstallFiles"] &&
                sequence["InstallFiles"] < sequence["InstallFinalize"]) ||
                sequence.ContainsKey("DisableRollback") || sequence.ContainsKey("ForceReboot") ||
                sequence.ContainsKey("ScheduleReboot") || database.Rows("_Tables", "Name").Any(r => r[0] == "CustomAction"))
                throw new InvalidDataException("Unexpected upgrade sequence.");
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    internal ImageProof VerifyInstalled(string? previous = null)
    {
        var image = new PackageSource().Read(DisposableGuest.InstalledRoot);
        if (image.Version != Version || image.ProductCode != ProductCode ||
            !image.Files.Any(f => f.Path == UpdateHandoff.Helper) ||
            !image.Files.Any(f => f.Path == @"Capture\runtime.index"))
            throw new InvalidDataException("Unexpected installed release or missing capture image.");
        // This checks the production tables, the installed capture index and
        // the size and SHA-256 of every file against the embedded cabinets.
        new WindowsPackage().Verify(image, PathOnGuest, previous);

        using var tree = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        foreach (var item in image.Files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            total = checked(total + item.Size);
            tree.AppendData(Encoding.UTF8.GetBytes(item.Path));
            tree.AppendData([0]);
            tree.AppendData(Convert.FromHexString(item.Sha256));
        }
        return new(_manifest.Version, _manifest.Sha256, _manifest.Size, image.Files.Count, total,
            Convert.ToHexStringLower(tree.GetHashAndReset()));
    }

    public void Dispose() => _file.Dispose();
}

internal sealed class PreferenceSnapshot
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    internal int Count => _files.Count;

    internal PreferenceSnapshot() : this(ReadLocal()) { }

    private static IEnumerable<KeyValuePair<string, byte[]>> ReadLocal()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var folder = DisposableGuest.DirectoryOnGuest(Path.Combine(local, "InfiniteGPU", "Sharing"));
        foreach (string path in Directory.EnumerateFileSystemEntries(folder))
            yield return new(Path.GetFileName(path), DisposableGuest.ReadSmall(path, 4095));
    }

    internal PreferenceSnapshot(IEnumerable<KeyValuePair<string, byte[]>> profiles)
    {
        foreach (var (name, data) in profiles)
        {
            string key = Path.GetFileNameWithoutExtension(name);
            if (name != key + ".json" || key.Length != 64 || data.Length is 0 or > 4095 ||
                key.AsSpan().ContainsAnyExcept("0123456789ABCDEF") || Count >= 128)
                throw new InvalidDataException("Unexpected preference entry.");
            using var document = JsonDocument.Parse(data, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false, MaxDepth = 4
            });
            var profile = document.RootElement;
            if (profile.GetProperty("ConsentVersion").GetInt32() != 2 ||
                profile.GetProperty("Enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                profile.GetProperty("Direct").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("A saved sharing decision is required.");
            _files.Add(key, data);
        }
        if (Count == 0) throw new InvalidDataException("Missing sharing preferences.");
    }

    internal void VerifyUnchanged() => VerifyUnchanged(new PreferenceSnapshot());

    internal void VerifyUnchanged(PreferenceSnapshot current)
    {
        if (Count != current.Count || _files.Any(pair => !current._files.TryGetValue(pair.Key, out var saved) ||
            !pair.Value.AsSpan().SequenceEqual(saved)))
            throw new InvalidDataException("The saved preferences changed.");
    }
}

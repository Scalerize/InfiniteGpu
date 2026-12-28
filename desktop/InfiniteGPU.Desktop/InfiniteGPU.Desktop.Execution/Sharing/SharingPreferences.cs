using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InfiniteGPU.Desktop.Services;

internal sealed record SharingPreferences(int RamGiB = 4, int CacheGiB = 32, int Threads = 2,
    bool Accelerators = true, bool Direct = false, decimal MinimumGrossHourly = 0,
    bool Enabled = false, [property: System.Text.Json.Serialization.JsonRequired] int ConsentVersion = 2)
{
    // Only the dialog uses this hint. A personal worker has no direct
    // connection permission until the user actually saves that preference.
    internal bool FirstSetup { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool IsValid => ConsentVersion == 2 && RamGiB is >= 1 and <= 1024 &&
        CacheGiB is >= 1 and <= 4096 && Threads is >= 1 and <= 1024 && MinimumGrossHourly is >= 0 and <= 1000;

    internal SharingPreferences Fit(SharingCapacity maximum) => this with
    {
        RamGiB = Math.Clamp(RamGiB, 1, Math.Max(1, maximum.RamGiB)),
        CacheGiB = Math.Clamp(CacheGiB, 1, Math.Max(1, maximum.CacheGiB)),
        Threads = Math.Clamp(Threads, 1, maximum.Threads)
    };

    // Fit clamps editable controls to one GiB even when the machine cannot share it yet.
    internal SharingPreferences? AvailableLimits(SharingCapacity maximum) =>
        maximum.Ready ? Fit(maximum) : null;

    // Split the single cache allowance. Temporary pipeline files disappear with the job's profile.
    internal int OnnxMiB(int limitMiB) => Math.Min(limitMiB, CacheGiB * 256);
    internal LanguageBudget Language(int onnxLimitMiB) =>
        new(RamGiB * 1024, CacheGiB * 1024 - OnnxMiB(onnxLimitMiB), Threads);
}

internal sealed record SharingCapacity(int RamGiB, int CacheGiB, int Threads)
{
    internal bool Ready => RamGiB >= 1 && CacheGiB >= 1;
    internal static SharingCapacity Calculate(double? total, double? free, double? disk, int cores, LanguageNodeSettings cap)
    {
        static double Positive(double? value) => value is > 0 && double.IsFinite(value.Value) ? value.Value : 0;
        var memory = Math.Min(Positive(total) * .5, Positive(free) * .75);
        return new((int)Math.Min(Math.Floor(memory), Math.Max(cap.MemoryMiB, cap.ExpandedMemoryMiB) / 1024),
            (int)Math.Min(Math.Floor(Positive(disk) * .6), Math.Max(cap.CacheMiB, cap.ExpandedCacheMiB) / 1024),
            Math.Max(1, Math.Min(Math.Max(cap.Threads, cap.ExpandedThreads), cores - 1)));
    }
}

/// <summary>Local to the Windows profile, authenticated account, installation and API environment. Contains no token.</summary>
internal sealed class SharingPreferencesFile
{
    private readonly string _path;

    internal SharingPreferencesFile(string root, string server, string account, string device)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(device);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{server}\n{account}\n{device}")));
        _path = Path.Combine(root, "Sharing", key + ".json");
    }

    internal SharingPreferences Read()
    {
        try
        {
            var file = new FileInfo(_path);
            if (file.Exists && file.Length is > 0 and < 4096 && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                JsonSerializer.Deserialize<SharingPreferences>(File.ReadAllBytes(_path)) is { IsValid: true } value)
                return value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new() { FirstSetup = true };
    }

    internal void Write(SharingPreferences preferences)
    {
        if (!preferences.IsValid) throw new ArgumentOutOfRangeException(nameof(preferences));
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected preference directory.");
        string staging = Path.Combine(folder.FullName, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, preferences);
                stream.Flush(true);
            }
            File.Move(staging, _path, true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}

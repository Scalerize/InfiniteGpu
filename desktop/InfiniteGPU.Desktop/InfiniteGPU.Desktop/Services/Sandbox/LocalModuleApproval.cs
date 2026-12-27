using System;
using System.Security.Cryptography;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Only fixed mode tokens and a digest can cross the process command line.</summary>
internal sealed class LocalModuleApproval
{
    internal string SourceSha256 { get; }
    internal bool Dynamic { get; }

    internal LocalModuleApproval(ReadOnlySpan<byte> sha256, bool dynamicRun)
    {
        if (sha256.Length != SHA256.HashSizeInBytes) throw new ArgumentException("Expected a complete source hash.");
        SourceSha256 = Convert.ToHexStringLower(sha256);
        Dynamic = dynamicRun;
    }

    internal string Arguments => Dynamic
        ? $" run --trust-code-sha256 {SourceSha256} --allow-dynamic --capture-segments"
        : $" export --trust-code-sha256 {SourceSha256}";
}

using System;
using System.Security.Cryptography;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Only fixed mode tokens and a digest can cross the process command line.</summary>
internal sealed class LocalModuleApproval
{
    internal string SourceSha256 { get; }

    internal LocalModuleApproval(ReadOnlySpan<byte> sha256)
    {
        if (sha256.Length != SHA256.HashSizeInBytes) throw new ArgumentException("Expected a complete source hash.");
        SourceSha256 = Convert.ToHexStringLower(sha256);
    }

    internal string Arguments => $" export --trust-code-sha256 {SourceSha256}";
}

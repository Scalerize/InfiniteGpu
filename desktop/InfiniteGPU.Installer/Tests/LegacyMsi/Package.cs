using System;
using System.Collections.Generic;

namespace InfiniteGPU.Installer.Domain;

internal sealed record Payload(string Source, string Path, string Name, string Id, string Component,
    string ComponentCode, string Directory, int Size, int Sequence, string Sha256, string? Version,
    string? Language, int[]? Hash);

internal sealed record PackageFolder(string Id, string Parent, string Name);
internal sealed record Cabinet(int Number, IReadOnlyList<Payload> Files)
{
    public string Name => $"payload{Number:D4}.cab";
}

internal sealed record Package(Version Version, IReadOnlyList<PackageFolder> Folders,
    IReadOnlyList<Payload> Files, IReadOnlyList<Cabinet> Cabinets, Payload Icon)
{
    public string FileName => $"InfiniteGPU.Desktop-{Version.ToString(4)}-x64.msi";
    public string ProductCode => Product.StableCode("Product", Version.ToString(3));
}

internal sealed record Release(string Version, string FileName, long Size, string Sha256);

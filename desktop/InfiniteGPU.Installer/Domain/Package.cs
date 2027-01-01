namespace InfiniteGPU.Installer.Domain;

internal static class Product
{
    internal const string Executable = "InfiniteGPU.Desktop.exe";
    internal const string Icon = @"Assets\logo-blue.ico";
}

internal sealed record Payload(string Source, string Path, int Size, string Sha256);
internal sealed record Package(IReadOnlyList<Payload> Files);

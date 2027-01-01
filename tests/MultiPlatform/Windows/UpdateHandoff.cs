namespace InfiniteGPU.Desktop.Services.Updates;

internal static class UpdateHandoff
{
    internal const string Helper = "InfiniteGPU.Updater.exe";
    internal const string InstallGate = @"Local\InfiniteGPU.Desktop.Install.x64";
    internal static string DesktopPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "Scalerize", "InfiniteGpu", "InfiniteGPU.Desktop.exe");
}

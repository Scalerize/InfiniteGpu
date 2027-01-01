using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Tools;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class WindowsJavaScript : IJavaScriptSandbox
{
    private const string Executable = "InfiniteGPU.JavaScript.Worker.exe";
    private static string Package => File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll"))
        ? Path.Combine(AppContext.BaseDirectory, Executable) : Path.Combine(AppContext.BaseDirectory, "JavaScript", Executable);
    internal Action<long>? ReportPeakCommit { get; init; }
    public bool Available => OperatingSystem.IsWindows() && File.Exists(Package);

    public Task<string> EvaluateAsync(string script, CancellationToken ct) => Task.Run(() =>
    {
        if (!Available) throw new ToolException("The isolated JavaScript runtime is unavailable.");
        var start = new ProcessStartInfo(Package)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--pipe" }
        };
        using var worker = AppContainerWorker.Start(start, 192L * 1024 * 1024);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var stop = timeout.Token.Register(worker.Stop);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(script);
            using (var send = new BinaryWriter(worker.Input, Encoding.UTF8, leaveOpen: true))
            {
                send.Write(bytes.Length);
                send.Write(bytes);
            }
            using var receive = new BinaryReader(worker.Output, Encoding.UTF8, leaveOpen: true);
            int size = receive.ReadInt32();
            if (size is < 1 or > 16384) throw new InvalidDataException();
            var data = new byte[size];
            receive.BaseStream.ReadExactly(data);
            if (!worker.Process.WaitForExit(1000) || worker.Process.ExitCode != 0) throw new InvalidDataException();
            timeout.Token.ThrowIfCancellationRequested();
            ReportPeakCommit?.Invoke(worker.PeakBytes);
            return new UTF8Encoding(false, true).GetString(data);
        }
        catch (IOException)
        {
            timeout.Token.ThrowIfCancellationRequested();
            throw new ToolException("Check the code and result size, then try again.");
        }
    }, ct);
}

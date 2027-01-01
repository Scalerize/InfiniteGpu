using InfiniteGPU.Desktop.Services;
using Jint;
using System.Text;

// A disposable, non-interactive process. No CLR interop, module loader, debugging,
// host callback or inherited service credentials. The parent owns the kill-on-close Job.
if (!OperatingSystem.IsWindows() || args is not ["--pipe"]) return 1;
try
{
    AppContainerToken.RequireCurrent();
    if (WindowsWorkerJob.ReadCurrentLimit() > 192L * 1024 * 1024) return 2;
    using var input = new BinaryReader(Console.OpenStandardInput());
    int bytes = input.ReadInt32();
    if (bytes is < 1 or > 96 * 1024) return 3;
    var buffer = new byte[bytes];
    input.BaseStream.ReadExactly(buffer);
    var script = new UTF8Encoding(false, true).GetString(buffer);
    using var engine = new Engine(options => options
        .Strict()
        .LimitRecursion(64)
        .LimitMemory(16 * 1024 * 1024)
        .MaxStatements(2_000_000)
        .TimeoutInterval(TimeSpan.FromSeconds(2)));
    string result = engine.Evaluate(script).AsString();
    var encoded = Encoding.UTF8.GetBytes(result);
    if (encoded.Length is 0 or > 16384) return 4;
    using var output = new BinaryWriter(Console.OpenStandardOutput());
    output.Write(encoded.Length);
    output.Write(encoded);
    return 0;
}
catch (Exception) { return 5; }

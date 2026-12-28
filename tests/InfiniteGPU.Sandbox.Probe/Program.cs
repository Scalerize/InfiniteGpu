using System.Net;
using System.Net.Sockets;
using InfiniteGPU.Desktop.Services;

const long budget = 384L << 20;
if (args is ["--pipe"])
{
    try
    {
        AppContainerToken.RequireCurrent();
        Ensure(WindowsWorkerJob.ReadCurrentLimit() == budget, "memory ceiling");
        Ensure(Environment.GetEnvironmentVariable("INFINITEGPU_PRIVATE_MARKER") == null, "inherited credentials");
        Console.WriteLine("ready");
        string directory = Console.ReadLine() ?? throw new Exception("No test workspace");
        if (directory == "hold") { await Task.Delay(TimeSpan.FromMinutes(1)); return; }
        int port = int.Parse(Console.ReadLine()!);
        MustDeny(() => File.ReadAllText(Path.Combine(directory, "sentinel.txt")), "private read");
        MustDeny(() => File.WriteAllText(Path.Combine(directory, "unauthorized.txt"), ""), "private write");
        MustDeny(() => File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "unauthorized.txt"), ""), "runtime write");
        string path = Path.Combine(Path.GetTempPath(), "marker.txt");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            stream.Write("sandbox"u8);
        Ensure(File.ReadAllText(path) == "sandbox", "writable scratch file");
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = new CancellationTokenSource(3000);
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            throw new InvalidOperationException("The private loopback endpoint was reachable.");
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AccessDenied or SocketError.NetworkUnreachable)
        {
            Console.WriteLine($"blocked:{e.ErrorCode}");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !tcp.Connected)
        {
            // WFP can silently discard the SYN. The parent verifies the listener independently
            // and checks that no socket was accepted either during or after the attempt.
            Console.WriteLine("blocked:no-connection-within-3s");
        }
        Console.WriteLine(Path.GetTempPath());
        Console.WriteLine("done");
    }
    catch (Exception e)
    {
        Console.Error.WriteLine(e);
        Environment.ExitCode = 1;
    }
    return;
}
throw new ArgumentException("Only a local pipe test is supported.");

static void MustDeny(Action test, string operation)
{
    try { test(); }
    catch (UnauthorizedAccessException) { return; }
    throw new InvalidOperationException("AppContainer allowed " + operation);
}

static void Ensure(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("Failed: " + description);
}

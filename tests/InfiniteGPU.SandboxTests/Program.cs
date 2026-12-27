using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using InfiniteGPU.Desktop.Services;

if (args is ["--verify-layout", var packageFolder])
{
    CaptureLayoutCheck.Run(Path.GetFullPath(packageFolder));
    return;
}

if (args is ["--local-module", var moduleFolder, var approvedDigest, var operation])
{
    await LocalModuleCheck.RunAsync(moduleFolder, approvedDigest, operation);
    return;
}

if (args is ["--capture", var captureFixture])
{
    await CaptureCheck.RunAsync(captureFixture);
    return;
}

if (args is ["--pipeline-replay", var exportFolder, .. var replayOptions])
{
    await PipelineReplay.RunAsync(exportFolder, replayOptions);
    return;
}

if (args is ["--pipeline-stage", var stageFolder, var activationFolder, var limitMiB])
{
    await PipelineStageCheck.RunAsync(stageFolder, activationFolder, long.Parse(limitMiB));
    return;
}

if (args is ["--pipeline", var checkpointFolder, var taskName, .. var extra])
{
    if (extra.Length > 0 && (extra.Length != 1 || taskName != "text-to-audio" ||
        !string.Equals(Path.GetExtension(extra[0]), ".wav", StringComparison.OrdinalIgnoreCase)))
        throw new ArgumentException("Only a new WAV path is allowed for the speech fixture.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
    using var worker = AppContainerWorker.StartPipeline(4L << 30);
    var ct = timeout.Token;
    var errors = new StreamReader(worker.Error).ReadToEndAsync(ct);
    var model = Directory.CreateDirectory(Path.Combine(worker.TempDirectory, "model"));
    foreach (var file in new DirectoryInfo(checkpointFolder).EnumerateFiles())
    {
        if (file.Extension is not (".safetensors" or ".json" or ".txt" or ".jinja" or ".model"))
            throw new InvalidDataException("Unexpected file in test bundle");
        file.CopyTo(Path.Combine(model.FullName, file.Name));
    }
    var payload = System.Text.Json.JsonSerializer.Serialize(new
    {
        threads = 2,
        parameters = new
        {
            pipeline = new { model = "test/model", revision = new string('a', 40), pipeline = taskName,
                modelBytes = model.GetFiles().Sum(f => f.Length), inputs = Array.Empty<string>(), outputs = Array.Empty<string>(),
                maxNewTokens = 16, runtime = "dotnet-pipelines-v1" },
            inputs = new { text = "Hello, welcome to the test.", other = "Hello, welcome to the test." }
        }
    });
    try
    {
        await worker.Input.WriteAsync(Encoding.UTF8.GetBytes(payload + "\n"), ct);
        await worker.Input.FlushAsync(ct);
        var result = await new StreamReader(worker.Output).ReadLineAsync(ct);
        await worker.Process.WaitForExitAsync(ct);
        if (result == null || !result.StartsWith('{') || result.Contains("\"ok\": false") || worker.Process.ExitCode != 0)
            throw new Exception($"Worker returned {worker.Process.ExitCode:X8} {result?[..Math.Min(200, result.Length)]} {await errors}");
        using var entry = System.Text.Json.JsonDocument.Parse(result);
        Ensure(entry.RootElement.GetProperty("ok").GetBoolean(), "pipeline");
        if (taskName == "sentence-similarity") Ensure(entry.RootElement.GetProperty("json").GetProperty("score").GetDouble() > .99, "model");
        if (taskName == "text-to-audio")
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(worker.TempDirectory, "result.bin"), ct);
            Ensure(entry.RootElement.GetProperty("format").GetString() == "wav" && bytes.Length > 4096 &&
                bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8), "WAV");
            if (extra is [var path])
            {
                await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                await target.WriteAsync(bytes, ct);
                Console.WriteLine($"{bytes.Length} bytes {Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))}");
            }
        }
        Console.WriteLine($"PASS offline {taskName} in AppContainer. {result.Length} response bytes.");
    }
    catch (IOException)
    {
        await worker.Process.WaitForExitAsync(ct);
        Console.WriteLine($"Worker exit {worker.Process.ExitCode:X8} {await errors}");
        throw;
    }
    return;
}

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

if (args is not ["--temporary-profiles"])
    throw new ArgumentException("Opt in to the disposable Windows AppContainer test with --temporary-profiles.");
bool hostRejected = false;
try { AppContainerToken.RequireCurrent(); }
catch (InvalidOperationException) { hostRejected = true; }
Ensure(hostRejected, "ordinary process must fail closed");
var scratch = Directory.CreateTempSubdirectory("InfiniteGPU-Probe-");
string marker = Path.Combine(scratch.FullName, "sentinel.txt");
using var listener = new TcpListener(IPAddress.Loopback, 0);
try
{
    File.WriteAllText(marker, "private");
    listener.Start();
    async Task PositiveControl()
    {
        using var limit = new CancellationTokenSource(3000);
        using var outside = new TcpClient(AddressFamily.InterNetwork);
        await outside.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, limit.Token);
        using var accepted = await listener.AcceptTcpClientAsync(limit.Token);
        Ensure(accepted.Connected && !listener.Pending(), "positive loopback control");
    }
    await PositiveControl();
    var profiles = new HashSet<string>();
    for (int attempt = 0; attempt < 2; attempt++)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        info.ArgumentList.Add("--pipe");
        info.Environment["INFINITEGPU_PRIVATE_MARKER"] = "mock";
        var timer = Stopwatch.StartNew();
        var child = AppContainerWorker.Start(info, budget);
        string folder = child.ProfileDirectory, image = child.ImageDirectory;
        string profile = child.ProfileName;
        try
        {
            Ensure(profiles.Add(profile), "unique identity");
            Console.WriteLine($"Created temporary test profile {profile}.");
            using var input = new StreamWriter(child.Input, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var output = new StreamReader(child.Output, Encoding.UTF8, leaveOpen: true);
            using var error = new StreamReader(child.Error, Encoding.UTF8, leaveOpen: true);
            Task<string> errors = error.ReadToEndAsync();
            async Task<string> Read()
            {
                string? line = await output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                if (line != null) return line;
                child.Process.WaitForExit(5000);
                throw new Exception($"Worker exited 0x{child.Process.ExitCode:X8}: " +
                    (await errors.WaitAsync(TimeSpan.FromSeconds(5))).Trim());
            }
            Ensure(await Read() == "ready", "handshake");
            if (attempt == 0)
            {
                await input.WriteLineAsync(scratch.FullName);
                await input.WriteLineAsync(((IPEndPoint)listener.LocalEndpoint).Port.ToString());
                var status = await Read();
                Ensure(status.StartsWith("blocked:") && !listener.Pending(), "loopback isolation");
                string tempDirectory = Path.TrimEndingDirectorySeparator(await Read());
                Ensure(await Read() == "done", "completion");
                if (!tempDirectory.Equals(child.TempDirectory, StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"Temp changed to {Path.GetRelativePath(folder, tempDirectory)}.");
                Ensure(File.ReadAllText(Path.Combine(child.TempDirectory, "marker.txt")) == "sandbox", "own temp directory");
                Ensure(child.Process.WaitForExit(5000) && child.Process.ExitCode == 0, "graceful exit");
                Ensure(!listener.Pending(), "no late sandbox connection");
                await PositiveControl();
                Console.WriteLine($"PASS token, zero capabilities, bounded job, private read/write and runtime write denied, loopback {status}.");
            }
            else
            {
                await input.WriteLineAsync("hold");
                child.Stop();
                Ensure(child.Process.WaitForExit(5000), "worker stopped");
                Console.WriteLine("PASS cancellation forcibly ends the isolated worker.");
            }
        }
        finally
        {
            child.Dispose();
            child.Dispose();
            Ensure(!Directory.Exists(folder) && !Directory.Exists(image), "profile and image removal");
            Console.WriteLine($"PASS removed temporary profile {profile} and private test copy in {timer.ElapsedMilliseconds} ms.");
        }
    }
}
finally
{
    listener.Stop();
    File.Delete(marker);
    File.Delete(Path.Combine(scratch.FullName, "unauthorized.txt"));
    scratch.Delete(false);
}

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

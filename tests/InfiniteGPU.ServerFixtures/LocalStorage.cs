using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Azure.Storage;
using Azure.Storage.Blobs;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Ephemeral in-memory Azurite. No default account key, persistent volume or telemetry.</summary>
internal sealed class LocalStorage : IAsyncDisposable
{
    private const string Account = "devstoreaccount1";
    private readonly Process _process;
    private readonly DirectoryInfo _scratch;
    private readonly string _key;
    public int Port { get; }
    public long WorkingSet { get { _process.Refresh(); return _process.WorkingSet64; } }

    private LocalStorage(string script)
    {
        if (!File.Exists(script)) throw new FileNotFoundException("Provide the installed Azurite blob main.js.");
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            Port = ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        _key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        _scratch = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"blob-{Guid.NewGuid():N}"));
        var info = new ProcessStartInfo("node")
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = _scratch.FullName,
            ArgumentList = { Path.GetFullPath(script), "--inMemoryPersistence", "--disableTelemetry", "--silent",
                "--skipApiVersionCheck", "--blobHost", "127.0.0.1", "--blobPort", Port.ToString() }
        };
        info.Environment["AZURITE_ACCOUNTS"] = $"{Account}:{_key}";
        _process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start Azurite.");
    }

    internal static async Task<LocalStorage> StartAsync(string script, CancellationToken ct)
    {
        var storage = new LocalStorage(script);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // On a cold Windows checkout, the Node module loader can take over a minute.
            // This only bounds the emulator startup. The overall scenario deadline still applies.
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            while (!storage._process.HasExited)
            {
                using var client = new TcpClient();
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, storage.Port, timeout.Token);
                    return storage;
                }
                catch (SocketException) { await Task.Delay(100, timeout.Token); }
            }
            throw new InvalidOperationException("Azurite exited during startup.");
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            await storage.DisposeAsync();
            throw new TimeoutException("Azurite did not open its loopback endpoint within two minutes.", ex);
        }
        catch { await storage.DisposeAsync(); throw; }
    }

    internal BlobServiceClient CreateClient() => CreateClient(new BlobClientOptions());

    internal BlobServiceClient CreateClient(BlobClientOptions options)
    {
        options.Retry.MaxRetries = 0;
        return new(new Uri($"http://127.0.0.1:{Port}/{Account}"),
            new StorageSharedKeyCredential(Account, _key), options);
    }

    public async ValueTask DisposeAsync()
    {
        using (_process)
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
        if (_scratch.EnumerateFileSystemInfos().Any()) return;
        // Windows may briefly hold the working directory after the emulator exits.
        const int sharingViolation = unchecked((int)0x80070020);
        for (var attempt = 0; ; attempt++)
        {
            try { _scratch.Delete(); return; }
            catch (IOException ex) when (ex.HResult == sharingViolation && attempt < 5)
            {
                await Task.Delay(100 << attempt);
            }
        }
    }
}

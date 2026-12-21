using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;

namespace InfiniteGPU.PartitionTests;

/// <summary>
/// A fresh process per stage. This exercises the real session cache and binary wire
/// format without a network listener, production credentials or a paid service.
/// </summary>
internal sealed class StageProcess : IDisposable
{
    private const int Limit = 64 << 20;
    private readonly Process _worker;
    private readonly BinaryReader _reader;
    private readonly BinaryWriter _writer;
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(90));
    private readonly CancellationTokenRegistration _timeout;
    private readonly Task<string> _errors;
    internal int Pid => _worker.Id;

    internal StageProcess(byte[] model)
    {
        var info = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList = { typeof(StageProcess).Assembly.Location, "--partition-test-worker" }
        };
        _worker = Process.Start(info) ?? throw new InvalidOperationException("Failed to start ONNX worker.");
        _timeout = _deadline.Token.Register(Stop);
        _errors = _worker.StandardError.ReadToEndAsync();
        _reader = new BinaryReader(_worker.StandardOutput.BaseStream, Encoding.UTF8);
        _writer = new BinaryWriter(_worker.StandardInput.BaseStream, Encoding.UTF8);
        try
        {
            WritePacket(_writer, model);
            _writer.Flush();
            Assert.Equal(Pid, _reader.ReadInt32());
        }
        catch
        {
            Stop();
            Dispose();
            throw;
        }
    }

    private void Stop()
    {
        if (!_worker.HasExited) _worker.Kill(entireProcessTree: true);
    }

    internal Dictionary<string, NamedOnnxValue> Run(NamedOnnxValue[] inputs)
    {
        _writer.Write(inputs.Length);
        foreach (var item in inputs) WriteTensor(_writer, InferenceTensors.Copy(item, Limit));
        _writer.Flush();
        int count = _reader.ReadInt32();
        Assert.InRange(count, 1, 1024);
        var results = new Dictionary<string, NamedOnnxValue>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            var output = ReadTensor(_reader);
            results.Add(output.Name, output);
        }
        return results;
    }

    public void Dispose()
    {
        try
        {
            _writer.Dispose(); // EOF triggers worker shutdown.
            if (!_worker.WaitForExit(5000))
            {
                Stop();
                _worker.WaitForExit();
            }
            if (_worker.ExitCode != 0)
                throw new InvalidOperationException($"Worker exit {_worker.ExitCode}. {_errors.GetAwaiter().GetResult()}");
        }
        finally
        {
            _timeout.Dispose();
            _deadline.Dispose();
            _reader.Dispose();
            _worker.Dispose();
        }
    }

    private static void WritePacket(BinaryWriter writer, byte[] payload)
    {
        writer.Write(payload.Length);
        writer.Write(SHA256.HashData(payload));
        writer.Write(payload);
    }

    private static byte[] ReadPacket(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        if (count is <= 0 or > Limit) throw new InvalidDataException("Invalid worker packet length.");
        var digest = reader.ReadBytes(32);
        var data = reader.ReadBytes(count);
        if (data.Length != count || !SHA256.HashData(data).AsSpan().SequenceEqual(digest))
            throw new InvalidDataException("Incomplete worker packet.");
        return data;
    }

    private static void WriteTensor(BinaryWriter writer, OnnxInferenceOutput value)
    {
        writer.Write(value.Name);
        WritePacket(writer, TensorCodec.Encode(value.Data!, value.Dimensions!, Limit));
    }

    private static NamedOnnxValue ReadTensor(BinaryReader reader) =>
        TensorCodec.Decode(reader.ReadString(), ReadPacket(reader));

    public static async Task<int> Main(string[] args)
    {
        if (args is not ["--partition-test-worker"] || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        using var reader = new BinaryReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var writer = new BinaryWriter(Console.OpenStandardOutput(), Encoding.UTF8);
        var model = ReadPacket(reader);
        var task = Guid.NewGuid();
        var settings = new ExecutionSettings
        {
            MaxInputMiB = 64, MaxArtifactMiB = 64, MaxSessionModelMiB = 64, SessionIdleSeconds = 45
        };
        using var sessions = new InferenceSessionCache(settings, bytes =>
        {
            using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
            return new InferenceSession(bytes, options);
        });
        writer.Write(Environment.ProcessId);
        writer.Flush();
        while (true)
        {
            int count;
            try { count = reader.ReadInt32(); }
            catch (EndOfStreamException) { return 0; }
            if (count is < 0 or > 1024) return 3;
            var inputs = new NamedOnnxValue[count];
            for (int i = 0; i < count; i++) inputs[i] = ReadTensor(reader);
            var results = await sessions.ExecuteAsync(model, inputs, CancellationToken.None, task);
            writer.Write(results.Outputs.Count);
            foreach (var output in results.Outputs) WriteTensor(writer, output);
            writer.Flush();
        }
    }
}

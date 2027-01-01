using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InfiniteGPU.Client;

/// <summary>Encrypted local recovery data. Use a private local directory and a random 32-byte
/// key held by the account's device vault. One writer per exchange across processes.</summary>
public sealed class ExchangeJournal : IDisposable
{
    private readonly string _directory;
    private readonly byte[] _master;
    private readonly Guid _device;
    private readonly Lock _gate = new();
    private bool _disposed;

    public ExchangeJournal(string directory, Guid deviceId, ReadOnlySpan<byte> key)
    {
        if (deviceId == Guid.Empty || key.Length != 32 || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Supply an absolute private path, device identifier and 32-byte vault key.");
        _directory = Path.GetFullPath(directory);
        _master = key.ToArray();
        _device = deviceId;
    }

    private byte[] Binding(Uri api, string credential)
    {
        var input = Encoding.UTF8.GetBytes($"InfiniteGPU/client-journal/v1\n{_device:N}\n{api.AbsoluteUri}\n{credential}");
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return HMACSHA256.HashData(_master, input);
            }
        }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    internal Lease Open(Uri api, string credential, Guid exchange)
    {
        if (exchange == Guid.Empty) throw new ArgumentException("Use a nonempty exchange identifier.");
        var binding = Binding(api, credential);
        try
        {
            var directory = Path.Combine(_directory, Convert.ToHexString(SHA256.HashData(binding)));
            Directory.CreateDirectory(directory);
            return new Lease(Path.Combine(directory, exchange.ToString("N")), exchange, binding);
        }
        finally { CryptographicOperations.ZeroMemory(binding); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            CryptographicOperations.ZeroMemory(_master);
            _disposed = true;
        }
    }

    internal sealed class Lease : IDisposable
    {
        private const int Nonce = 12, Tag = 16, Header = Nonce + Tag, Limit = 8 * 1024 * 1024;
        private readonly FileStream _exclusive;
        private readonly AesGcm _cipher;
        private readonly string _file;
        private readonly Guid _exchange;
        private readonly byte[] _id;

        internal Lease(string path, Guid exchange, byte[] key)
        {
            _file = path + ".sealed";
            _exchange = exchange;
            _id = exchange.ToByteArray();
            _exclusive = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            _cipher = new AesGcm(key, Tag);
        }

        internal bool Exists => File.Exists(_file);

        internal async Task<Checkpoint> ReadAsync(CancellationToken ct)
        {
            await using var file = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
            if (file.Length is <= Header or > Limit + Header) throw new InvalidDataException("Invalid checkpoint size.");
            var envelope = new byte[(int)file.Length];
            await file.ReadExactlyAsync(envelope, ct);
            var plain = new byte[envelope.Length - Header];
            try
            {
                _cipher.Decrypt(envelope.AsSpan(0, Nonce), envelope.AsSpan(Header), envelope.AsSpan(Nonce, Tag), plain, _id);
                var state = JsonSerializer.Deserialize<Checkpoint>(plain, InferenceClient.Wire);
                if (state?.Id != _exchange || state.Format != 1) throw new InvalidDataException("Unsupported journal format.");
                return state;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }

        internal async Task SaveAsync(Checkpoint state)
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(state, InferenceClient.Wire);
            byte[] envelope;
            try
            {
                if (plain.Length > Limit || state.Id != _exchange) throw new InvalidDataException("Checkpoint exceeded limits.");
                envelope = new byte[plain.Length + Header];
                RandomNumberGenerator.Fill(envelope.AsSpan(0, Nonce));
                _cipher.Encrypt(envelope.AsSpan(0, Nonce), plain, envelope.AsSpan(Header), envelope.AsSpan(Nonce, Tag), _id);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }

            // An action can finish after cancellation. Publish its result before observing cancellation.
            string temporary = _file + ".next";
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                    1, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await stream.WriteAsync(envelope);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, _file, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }

        internal void Forget()
        {
            File.Delete(_file);
            File.Delete(_file + ".next");
        }

        public void Dispose()
        {
            _cipher.Dispose();
            _exclusive.Dispose();
        }
    }
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace InfiniteGPU.ClientBridge;

public enum BridgeError { Origin, InvalidMessage, Unsupported, Replay, Disconnected, Timeout, Busy, Failed }

public sealed class BridgeException(BridgeError reason) : Exception(reason.ToString())
{
    public BridgeError Reason { get; } = reason;
}

public sealed class BridgeCall
{
    private readonly JsonElement _payload;
    internal BridgeCall(BridgeEnvelope message, BridgeDirection direction)
    {
        Direction = direction;
        Name = message.Name;
        RequestId = message.RequestId;
        _payload = message.Payload;
    }

    public BridgeDirection Direction { get; }
    public string Name { get; }
    public string RequestId { get; }

    public void RequireEmpty()
    {
        if (_payload.ValueKind != JsonValueKind.Null) throw new BridgeException(BridgeError.InvalidMessage);
    }

    internal void ValidatePayload()
    {
        switch (Name)
        {
            case "auth:getSession": case "app:getVersion": case "device:getIdentifier":
            case "provider:getSharing": case "runtime:getState": case "hardware:getMetrics":
            case "frontend:ready": case "frontend:requestRuntimeState": case "error:retry": case "error:close":
                RequireEmpty();
                break;
            case "auth:setToken":
                _ = Read(BridgeJson.Default.SessionUpdate).Validate();
                break;
            case "provider:setSharing":
                _ = Read(BridgeJson.Default.ShareRequest);
                break;
            case "runtime:decodeText":
                Read(BridgeJson.Default.DecodeTextRequest).Validate();
                break;
            case "OpenStripeConnect":
                _ = Read(BridgeJson.Default.StripeRequest).Destination();
                break;
            case "app:changeTheme":
                _ = Read(BridgeJson.Default.ThemeRequest);
                break;
            case "runtime:cancelImport":
                if (Read(BridgeJson.Default.CancelImportRequest).TaskId == Guid.Empty)
                    throw new BridgeException(BridgeError.InvalidMessage);
                break;
            case "files:cancel":
                if (Read(BridgeJson.Default.CancelFileRequest).Id == Guid.Empty)
                    throw new BridgeException(BridgeError.InvalidMessage);
                break;
            case "files:save":
                _ = Read(BridgeJson.Default.FileRequest).Address();
                break;
            default:
                // The operation handler decodes its typed payload, including any
                // account, resource and native file-handle checks it requires.
                if (_payload.ValueKind != JsonValueKind.Object)
                    throw new BridgeException(BridgeError.InvalidMessage);
                break;
        }
    }

    public T Read<T>(JsonTypeInfo<T> type)
    {
        if (_payload.ValueKind != JsonValueKind.Object || _payload.Deserialize(type) is not { } value)
            throw new BridgeException(BridgeError.InvalidMessage);
        return value;
    }
}

internal sealed record BridgeEnvelope(int Version, Guid DocumentId, string RequestId, string Type, string Name,
    JsonElement Payload)
{
    public override string ToString() => nameof(BridgeEnvelope);
}

/// <summary>One instance per top-level mobile document. Dispose before attaching its successor.
/// The native adapter injects DocumentId and sends strictly increasing decimal request IDs,
/// including for one-way events. Windows' existing message format is unchanged.</summary>
public sealed class BridgeDocument : IDisposable
{
    private readonly BridgeOrigin _origin;
    private readonly BridgeContract _contract;
    private readonly TimeSpan _timeout;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private long _lastId;
    private int _pending;
    private bool _disposed;

    public Guid DocumentId { get; } = Guid.NewGuid();
    public CancellationToken Lifetime { get; }

    public BridgeDocument(BridgeOrigin origin, BridgeContract contract, TimeSpan? timeout = null)
    {
        if (!contract.IsMobile) throw new ArgumentException("Expected a mobile contract.", nameof(contract));
        _origin = origin;
        _contract = contract;
        _timeout = timeout ?? TimeSpan.FromMinutes(2);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        Lifetime = _stop.Token;
    }

    public async Task<T> DispatchAsync<T>(BridgeFrame frame, ReadOnlyMemory<byte> utf8,
        Func<BridgeCall, CancellationToken, Task<T>> handler, CancellationToken cancellation = default)
    {
        if (!_origin.Accepts(frame)) throw new BridgeException(BridgeError.Origin);
        if (utf8.Length is 0 or > BridgeContract.MaxMessageBytes) throw new BridgeException(BridgeError.InvalidMessage);
        var call = Admit(utf8.Span);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Lifetime, cancellation);
            timeout.CancelAfter(_timeout);
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                call.ValidatePayload();
                var result = await handler(call, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (BridgeException) { throw; }
            catch (JsonException) { throw new BridgeException(BridgeError.InvalidMessage); }
            catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
            {
                throw new BridgeException(BridgeError.Disconnected);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { throw new BridgeException(BridgeError.Timeout); }
            catch (Exception) { throw new BridgeException(BridgeError.Failed); }
        }
        finally { lock (_gate) _pending--; }
    }

    private BridgeCall Admit(ReadOnlySpan<byte> utf8)
    {
        BridgeEnvelope? message;
        try { message = JsonSerializer.Deserialize(utf8, BridgeWireJson.Default.BridgeEnvelope); }
        catch (JsonException) { throw new BridgeException(BridgeError.InvalidMessage); }

        if (message is not { Version: BridgeContract.Revision, Name.Length: > 0 and <= 128,
                RequestId.Length: > 0 and <= 16 } || message.RequestId[0] == '0' ||
            !long.TryParse(message.RequestId, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ||
            id is < 1 or > 9_007_199_254_740_991 || !message.RequestId.All(char.IsAsciiDigit))
            throw new BridgeException(BridgeError.InvalidMessage);
        if (message.DocumentId != DocumentId) throw new BridgeException(BridgeError.Replay);

        var direction = message.Type switch
        {
            "method" => BridgeDirection.Method,
            "event" => BridgeDirection.WebEvent,
            _ => throw new BridgeException(BridgeError.InvalidMessage)
        };
        if (!_contract.Allows(message.Name, direction)) throw new BridgeException(BridgeError.Unsupported);
        lock (_gate)
        {
            if (_disposed) throw new BridgeException(BridgeError.Disconnected);
            if (id <= _lastId) throw new BridgeException(BridgeError.Replay);
            _lastId = id;
            if (_pending >= 32) throw new BridgeException(BridgeError.Busy);
            _pending++;
        }
        return new(message, direction);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stop.Cancel();
        _stop.Dispose();
    }
}

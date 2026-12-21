using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services.Updates;

internal sealed record UpdateState(long Sequence, string Phase, long Received = 0, long Total = 0,
    string? Version = null, string? Error = null);

/// <summary>One download per window. Events carry a revision so a delayed status reply cannot undo progress.</summary>
internal sealed class UpdateSession(UpdateClient client, Action<UpdateState> publish, bool previousFailure = false) : IAsyncDisposable
{
    private readonly object _gate = new();
    private UpdateState _state = new(0, "idle");
    private CancellationTokenSource? _active;
    private ValidatedPackage? _ready;
    private Task? _transfer;
    private bool _disposed;
    private bool _opening;
    private bool _deferred;
    private bool _previousFailure = previousFailure;

    internal UpdateState State { get { lock (_gate) return _state; } }

    internal UpdateState Start(bool automatic = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active != null || _opening || _ready != null || (automatic && _deferred)) return _state;
            _deferred = false;
            var timeout = new CancellationTokenSource(TimeSpan.FromHours(2));
            _active = timeout;
            _state = new(_state.Sequence + 1, "checking");
            _transfer = Task.Run(() => DownloadAsync(timeout));
            return _state;
        }
    }

    private async Task DownloadAsync(CancellationTokenSource timeout)
    {
        ValidatedPackage? downloaded = null;
        string? error = null;
        try
        {
            downloaded = await client.FetchAsync((bytes, size, version) =>
            {
                UpdateState change;
                lock (_gate)
                {
                    if (timeout.IsCancellationRequested || _disposed || _state.Phase == "canceling") return;
                    change = _state = new(_state.Sequence + 1, bytes == size ? "verifying" : "downloading", bytes, size, version);
                }
                publish(change);
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { error = Classify(ex); }

        UpdateState result;
        lock (_gate)
        {
            _active = null;
            timeout.Dispose();
            if (_disposed) return;
            if (_state.Phase == "canceling" || (downloaded == null && error == null))
                result = _state = new(_state.Sequence + 1, "idle");
            else if (downloaded is null)
                result = _state = new(_state.Sequence + 1, "error", Version: _state.Version, Error: error);
            else
            {
                _ready = downloaded;
                result = _state = Ready(downloaded, _previousFailure ? "install" : null);
                _previousFailure = false;
            }
        }
        publish(result);
    }

    internal UpdateState Cancel()
    {
        lock (_gate)
        {
            if (_active == null || _state.Phase == "canceling") return _state;
            _deferred = true;
            _state = _state with { Phase = "canceling", Sequence = _state.Sequence + 1 };
            _active.Cancel();
            return _state;
        }
    }

    private UpdateState Ready(ValidatedPackage ready, string? error = null) =>
        new(_state.Sequence + 1, "ready", ready.File.Size, ready.File.Size, ready.Manifest.Version, error);

    internal async Task<UpdateState> OpenAsync(nint owner, Func<string, Task<bool>> confirm, Func<Task<bool>> pause,
        CancellationToken ct)
    {
        ValidatedPackage package;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_ready == null || _opening || _state.Phase == "opened") return _state;
            package = _ready;
            _opening = true;
        }

        string? error = null;
        bool opened = false;
        try
        {
            if (await confirm(package.Manifest.Version))
            {
                ct.ThrowIfCancellationRequested();
                opened = await client.OpenAsync(package, owner, pause, ct);
                if (!opened) error = "busy";
            }
        }
        catch (Exception ex) { error = Classify(ex); }

        lock (_gate)
        {
            _opening = false;
            if (opened) return _state = new(_state.Sequence + 1, "opened", Version: package.Manifest.Version);
            if (error is "invalid" or "storage")
            {
                _ready = null;
                return _state = new(_state.Sequence + 1, "error", Version: package.Manifest.Version, Error: error);
            }
            return _state = Ready(package, error);
        }
    }

    private static string Classify(Exception ex) => ex switch
    {
        CryptographicException or JsonException or InvalidDataException or EndOfStreamException => "invalid",
        OperationCanceledException or HttpRequestException => "network",
        UnauthorizedAccessException or System.Runtime.InteropServices.COMException => "windows",
        IOException => "storage",
        _ => "unavailable"
    };

    public async ValueTask DisposeAsync()
    {
        Task? pending;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _active?.Cancel();
            pending = _transfer;
        }
        if (pending != null) await pending.ConfigureAwait(false);
    }
}

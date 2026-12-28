#if MOBILE_ONLINE
using Android.Content;
using Android.OS;
using System.Runtime.InteropServices;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using Process = Android.OS.Process;
using AndroidApplication = Android.App.Application;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Private explicit binding to one process. A dead worker invalidates the entire registration.</summary>
internal sealed class KernelConnection : Java.Lang.Object, IServiceConnection, IKernelChannel
{
    private readonly TaskCompletionSource<IBinder> _connected =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lost = new();
    private readonly KernelBinding? _binding;
    private (int Pid, int Uid)? _worker;
    private int _bound, _busy;

    public CancellationToken Disconnected => _lost.Token;
    public KernelQualification? Qualification { get; }

    private KernelConnection()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(37)) return;
        _binding = new(Process.MyUid(), Process.MyPid(), Guid.NewGuid());
        Qualification = new(() => AndroidMetrics.VerifiedRenderer, MeasureAsync);
    }

    internal static async Task<IKernelChannel> BindAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var app = AndroidApplication.Context;
        if (AndroidApplication.ProcessName != app.PackageName) throw new InvalidOperationException();
        var channel = new KernelConnection();
        try
        {
            using var intent = new Intent();
            if (channel._binding is { } isolated)
            {
                intent.SetClassName(app, KernelBinding.Component);
                intent.SetAction(isolated.Action);
            }
            else
            {
                intent.SetClassName(app, KernelService.Component);
                intent.PutExtra(KernelService.Owner, Process.MyPid());
            }
            if (!app.BindService(intent, channel, Bind.AutoCreate)) throw new IOException();
            Volatile.Write(ref channel._bound, 1);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, channel.Disconnected);
            try
            {
                await channel._connected.Task.WaitAsync(KernelReadiness.BindingTimeout, wait.Token).ConfigureAwait(false);
            }
            catch (TimeoutException) when (!wait.IsCancellationRequested)
            {
                throw new KernelBindingTimeoutException();
            }
            wait.Token.ThrowIfCancellationRequested();
            return channel;
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    public void OnServiceConnected(ComponentName? name, IBinder? binder)
    {
        string expected = _binding.HasValue ? KernelBinding.Component : KernelService.Component;
        if (name == null || name.PackageName != AndroidApplication.Context.PackageName || name.ClassName != expected ||
            binder?.IsBinderAlive != true || !_connected.TrySetResult(binder)) Disconnect();
    }

    public void OnServiceDisconnected(ComponentName? name) => Disconnect();
    public void OnBindingDied(ComponentName? name) => Disconnect();
    public void OnNullBinding(ComponentName? name) => Disconnect();

    public Task<RegionResult> ExecuteAsync(KernelCall call, PhoneAcceleration? acceleration, CancellationToken ct)
    {
        var evidence = KernelEvidence.For(call.Limits, acceleration, AndroidMetrics.VerifiedRenderer);
        return ExchangeAsync(KernelBinding.Execute,
            (stream, id, token) => KernelWire.Send(stream, id, call, evidence, token),
            (stream, id, token) => KernelWire.ReadResult(stream, id, call, evidence, token), ct);
    }

    private Task<double[]> MeasureAsync(KernelEvidence evidence, CancellationToken ct) =>
        ExchangeAsync(KernelBinding.Qualify,
            (stream, id, _) => KernelWire.SendQualification(stream, id, evidence),
            (stream, id, _) => KernelWire.ReceiveMeasurements(stream, id, evidence.Targets.Length), ct);

    private async Task<T> ExchangeAsync<T>(int code, Action<Stream, Guid, CancellationToken> write,
        Func<Stream, Guid, CancellationToken, T> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _busy, 1) != 0) throw new InvalidOperationException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Disconnected, ct);
        var budget = code == KernelBinding.Qualify ? KernelBinding.CalibrationTimeout : PhoneKernel.Deadline;
        timeout.CancelAfter(budget + TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var work = Task.Run(() => Exchange(_connected.Task.Result, code, write, read, token), token);
        try { return await work.WaitAsync(token).ConfigureAwait(false); }
        catch
        {
            // Unbinding stops the worker and closes its pipe ends, including on an unresponsive native call.
            Disconnect();
            _ = work.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private T Exchange<T>(IBinder binder, int code, Action<Stream, Guid, CancellationToken> write,
        Func<Stream, Guid, CancellationToken, T> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        using var request = new KernelPipe();
        using var response = new KernelPipe();
        using var data = Parcel.Obtain();
        using var reply = Parcel.Obtain();
        try
        {
            if (_binding is { } isolated)
            {
                data.WriteInterfaceToken(KernelBinding.Component);
                WriteGuid(data, isolated.Nonce);
                WriteGuid(data, id);
            }
            else
            {
                if (code != KernelService.Execute) throw new InvalidOperationException();
                data.WriteInterfaceToken(KernelService.Component);
                data.WriteString(id.ToString("N"));
            }
            request.SendReader(data, _binding.HasValue);
            response.SendWriter(data, _binding.HasValue);
            if (data.DataSize() > KernelBinding.MaxParcelBytes || !binder.Transact(code, data, reply, TransactionFlags.None))
                throw new IOException("The private engine declined the request.");
            if (reply.DataSize() != (_binding.HasValue ? KernelBinding.ReplyBytes : 4))
                throw new IOException("Unexpected private engine response.");
            int process = reply.ReadInt();
            if (process <= 0 || process == Process.MyPid()) throw new IOException("Invalid engine process.");
            if (_binding is { } bound)
            {
                int uid = reply.ReadInt();
                if (!OperatingSystem.IsAndroidVersionAtLeast(37) || !Process.IsIsolatedUid(uid) ||
                    (_worker.HasValue && _worker.Value != (process, uid))) throw new InvalidDataException();
                bound.CheckWorker(uid, process, ReadGuid(reply));
                _worker = (process, uid);
            }
        }
        finally
        {
            data.Recycle();
            reply.Recycle();
        }
        ct.ThrowIfCancellationRequested();
        using (var send = request.OpenWrite()) write(send, id, ct);
        using var receive = response.OpenRead();
        return read(receive, id, ct);
    }

    private static void WriteGuid(Parcel parcel, Guid id)
    {
        var words = MemoryMarshal.Cast<byte, long>(id.ToByteArray());
        parcel.WriteLong(words[0]);
        parcel.WriteLong(words[1]);
    }

    private static Guid ReadGuid(Parcel parcel)
    {
        Span<long> words = stackalloc long[] { parcel.ReadLong(), parcel.ReadLong() };
        return new Guid(MemoryMarshal.AsBytes(words));
    }

    private void Disconnect()
    {
        _ = _lost.CancelAsync();
        if (Interlocked.Exchange(ref _bound, 0) == 1)
        {
            try { AndroidApplication.Context.UnbindService(this); }
            catch (Java.Lang.IllegalArgumentException) { /* Already detached by Android. */ }
        }
    }

    public ValueTask DisposeAsync()
    {
        Disconnect();
        return ValueTask.CompletedTask;
    }
}
#endif

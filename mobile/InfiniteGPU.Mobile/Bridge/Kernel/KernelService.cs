#if MOBILE_ONLINE
using Android.App;
using Android.Content;
using Android.OS;
using InfiniteGPU.MobileProvider;
using System.Net.Sockets;
using Process = Android.OS.Process;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>
/// Private crash boundary for one phone kernel. Android removes INTERNET from :kernel, but the
/// package UID is shared. Only fresh pipes can be passed in and no account services run here.
/// </summary>
[Service(Name = Component, Process = ProcessSuffix, Exported = false)]
public sealed class KernelService : Service
{
    internal const string Component = "com.scalerize.infinitegpu.KernelService";
    internal const string ProcessSuffix = ":kernel";
    internal const string Owner = "owner";
    internal const int Execute = 1;
    private KernelBinder? _worker;

    public override IBinder? OnBind(Intent? intent)
    {
        int owner = intent?.GetIntExtra(Owner, 0) ?? 0;
        if (owner <= 0 || owner == Process.MyPid() || !OperatingSystem.IsAndroidVersionAtLeast(30) ||
            OperatingSystem.IsAndroidVersionAtLeast(37) ||
            Android.App.Application.ProcessName != PackageName + ProcessSuffix ||
            !Denied(AddressFamily.InterNetwork) || !Denied(AddressFamily.InterNetworkV6)) return null;
        return _worker = new KernelBinder(owner);
    }

    // Fail closed on missing manifest enforcement. No connect, bind, DNS or packet transmission.
    private static bool Denied(AddressFamily family) =>
        Denied(family, SocketType.Stream, ProtocolType.Tcp) && Denied(family, SocketType.Dgram, ProtocolType.Udp);

    private static bool Denied(AddressFamily family, SocketType type, ProtocolType protocol)
    {
        try
        {
            using var descriptor = new Socket(family, type, protocol);
            return false;
        }
        catch (SocketException e)
        {
            return e.SocketErrorCode == SocketError.AccessDenied ||
                family == AddressFamily.InterNetworkV6 && e.SocketErrorCode == SocketError.AddressFamilyNotSupported;
        }
        catch (Exception) { return false; }
    }

    public override bool OnUnbind(Intent? intent)
    {
        _worker?.Stop();
        _worker = null;
        return false;
    }

    public override void OnDestroy()
    {
        _worker?.Stop();
        _worker = null;
        base.OnDestroy();
    }

    private sealed class KernelBinder(int owner) : Binder
    {
        private readonly Lock _gate = new();
        private bool _busy, _closed;

        protected override bool OnTransact(int code, Parcel data, Parcel? reply, int flags)
        {
            // Binder can add transport flags (including TF_ACCEPT_FDS) to a synchronous call.
            if (code != Execute || (flags & (int)TransactionFlags.Oneway) != 0 || reply == null || CallingUid != Process.MyUid() ||
                CallingPid != owner || data.DataSize() is <= 0 or > 512) return false;
            FileStream? input = null, output = null;
            try
            {
                data.EnforceInterface(Component);
                if (!Guid.TryParseExact(data.ReadString(), "N", out var id) || id == Guid.Empty) return false;
                input = KernelPipe.Receive(data, FileAccess.Read, out long readerId);
                output = KernelPipe.Receive(data, FileAccess.Write, out long writerId);
                if (readerId == writerId || data.DataAvail() != 0) return false;
                lock (_gate)
                {
                    if (_busy || _closed) return false;
                    _busy = true;
                }
                var reader = input;
                var writer = output;
                _ = Task.Run(() => ServeAsync(id, reader, writer));
                input = output = null;
                reply.WriteInt(Process.MyPid());
                return true;
            }
            catch (Exception) { return false; }
            finally
            {
                input?.Dispose();
                output?.Dispose();
            }
        }

        internal void Stop()
        {
            lock (_gate)
            {
                _closed = true;
                if (_busy) ExitWorker();
            }
        }

        private async Task ServeAsync(Guid id, FileStream input, FileStream output)
        {
            // A native driver can ignore cancellation. Terminate this process, never an externally supplied PID.
            using var deadline = new CancellationTokenSource(PhoneKernel.Deadline + TimeSpan.FromSeconds(4));
            using var abort = deadline.Token.Register(ExitWorker);
            try
            {
                var ct = deadline.Token;
                var (call, evidence) = KernelWire.Receive(input, id, ct);
                var acceleration = AndroidMetrics.Provider(evidence, () => !ct.IsCancellationRequested);
                var result = await PhoneKernel.ExecuteAsync(call.Region, call.Inputs, call.Limits, acceleration, ct)
                    .ConfigureAwait(false);
                KernelWire.Respond(output, id, call, evidence, result, ct);
            }
            catch (Exception)
            {
                // A missing or truncated reply rejects the entire lease. No exception details cross the boundary.
                if (PhoneKernel.Draining) ExitWorker();
            }
            finally
            {
                input.Dispose();
                lock (_gate) _busy = false;
                output.Dispose();
            }
        }

        private static void ExitWorker()
        {
            if (Android.App.Application.ProcessName == Android.App.Application.Context.PackageName + ProcessSuffix)
                Process.KillProcess(Process.MyPid());
        }
    }
}
#endif

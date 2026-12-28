using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InfiniteGPU.MobileProvider;
using static InfiniteGPU.MobileKernel.Native;

namespace InfiniteGPU.MobileKernel;

/// <summary>One Android-isolated UID per binding. There is no Java application or MAUI bootstrap here.</summary>
internal static class KernelService
{
    private const int Declined = -1;
    private static readonly Lock Gate = new();
    private static nint _class, _binder;
    private static ulong _token;
    private static KernelBinding _owner;
    private static bool _busy, _closed;
    private static readonly KernelDevices Devices = new();

    [UnmanagedCallersOnly(EntryPoint = "ANativeService_onCreate", CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe void Create(nint service)
    {
        if (service == 0) return;
        try
        {
            // The native service has its own process. It never runs the .NET Android bootstrap.
            if (SetEnvironment("ORT_DISABLE_TELEMETRY", "1", 1) != 0) return;
            _class = AIBinder_Class_define(KernelBinding.Component, &New, &Destroyed, &Transaction);
            if (_class == 0) return;
            ANativeService_setOnUnbindCallback(service, &Unbind);
            ANativeService_setOnDestroyCallback(service, &Destroy);
            ANativeService_setOnBindCallback(service, &Bind);
        }
        catch (Exception) { /* No Binder will be published if setup failed. */ }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint New(nint _) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Destroyed(nint _) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe nint Bind(nint service, ulong token, byte* action, byte* data)
    {
        try
        {
            if (service == 0 || action == null || data != null) return 0;
            int length = 0;
            while (length <= KernelBinding.MaxActionBytes && action[length] != 0) length++;
            if (length > KernelBinding.MaxActionBytes) return 0;
            var owner = KernelBinding.Parse(Marshal.PtrToStringUTF8((nint)action, length), getuid(), getpid());
            if (!Isolation.NetworkDenied()) return 0;
            lock (Gate)
            {
                if (_closed || _binder != 0) return 0;
                _owner = owner;
                _token = token;
                return _binder = AIBinder_new(_class, 0);
            }
        }
        catch (Exception) { return 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Unbind(nint service, ulong token)
    {
        if (token == _token) Stop();
        return 0; // A closed channel must never be rebound.
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Destroy(nint service) => Stop();

    private static void Stop()
    {
        lock (Gate)
        {
            _closed = true;
            if (_busy) _exit(1); // Only this isolated process, never an externally supplied process ID.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Transaction(nint binder, uint code, nint input, nint output)
    {
        FileStream? reader = null, writer = null;
        try
        {
            if (binder == 0 || code is not (KernelBinding.Execute or KernelBinding.Qualify) ||
                input == 0 || output == 0 || AParcel_getDataSize(input) is <= 0 or > KernelBinding.MaxParcelBytes)
                return Declined;
            // The NDK verifies the interface token. A one-way call has no reliable caller PID and is rejected.
            lock (Gate)
            {
                if (_closed || _busy || _binder != binder) return Declined;
                _owner.CheckCaller(AIBinder_getCallingUid(), AIBinder_getCallingPid(), ReadGuid(input));
                var id = ReadGuid(input);
                if (id == Guid.Empty) return Declined;
                reader = Isolation.Receive(input, FileAccess.Read, out ulong source);
                writer = Isolation.Receive(input, FileAccess.Write, out ulong destination);
                if (source == destination || AParcel_getDataPosition(input) != AParcel_getDataSize(input) ||
                    AParcel_writeInt32(output, getpid()) != 0 || AParcel_writeInt32(output, getuid()) != 0 ||
                    !WriteGuid(output, _owner.Nonce)) return Declined;
                var request = reader;
                var response = writer;
                _busy = true;
                try { _ = Task.Run(() => ServeAsync(code, id, request, response)); }
                catch { _busy = false; throw; }
                reader = writer = null;
                return 0;
            }
        }
        catch (Exception) { return Declined; }
        finally
        {
            reader?.Dispose();
            writer?.Dispose();
        }
    }

    private static Guid ReadGuid(nint parcel)
    {
        Span<long> words = stackalloc long[2];
        if (AParcel_readInt64(parcel, out words[0]) != 0 || AParcel_readInt64(parcel, out words[1]) != 0)
            throw new InvalidDataException();
        return new Guid(MemoryMarshal.AsBytes(words));
    }

    private static bool WriteGuid(nint parcel, Guid value)
    {
        var words = MemoryMarshal.Cast<byte, long>(value.ToByteArray());
        return AParcel_writeInt64(parcel, words[0]) == 0 && AParcel_writeInt64(parcel, words[1]) == 0;
    }

    private static async Task ServeAsync(uint code, Guid id, FileStream input, FileStream output)
    {
        var budget = code == KernelBinding.Qualify ? KernelBinding.CalibrationTimeout : PhoneKernel.Deadline;
        // A blocked pipe or vendor call may ignore cancellation or occupy the only pool thread.
        // Keep a separate watchdog for this process and wait for its exit before accepting more work.
        using var finished = new ManualResetEventSlim();
        var watchdog = new Thread(() =>
        {
            if (!finished.Wait(budget + TimeSpan.FromSeconds(4))) _exit(1);
        }) { IsBackground = true };
        try
        {
            watchdog.Start();
            using var timeout = new CancellationTokenSource(budget);
            var ct = timeout.Token;
            if (code == KernelBinding.Qualify)
            {
                var request = KernelWire.ReceiveQualification(input, id);
                var measured = await Devices.MeasureAsync(request, ct).ConfigureAwait(false);
                KernelWire.SendMeasurements(output, id, measured);
            }
            else
            {
                var (call, evidence) = KernelWire.Receive(input, id, ct);
                var accelerator = Devices.Resolve(evidence, ct);
                var result = await PhoneKernel.ExecuteAsync(call.Region, call.Inputs, call.Limits, accelerator, ct)
                    .ConfigureAwait(false);
                KernelWire.Respond(output, id, call, evidence, result, ct);
            }
        }
        catch (Exception)
        {
            // A missing reply rejects the call. Never disclose error, file, driver or model details.
            if (PhoneKernel.Draining) _exit(1);
        }
        finally
        {
            try
            {
                input.Dispose();
                output.Flush();
            }
            catch (Exception) { _exit(1); }
            finished.Set();
            if (watchdog.IsAlive) watchdog.Join();
            lock (Gate) _busy = false;
            output.Dispose(); // EOF completes the reply only once another call is safe.
        }
    }
}

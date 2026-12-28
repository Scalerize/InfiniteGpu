using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class DeviceResourceOracle
{
    // Reject invalid requests on the host. This is not a GPU execution result.
    internal static void Compare(nint torch, nint aten, List<string> failures)
    {
        using var lifetime = new Frame();
        var devices = new SessionDevices(lifetime, torch, aten, lifetime.Import("builtins"));
        foreach (var (name, overload) in AtenOperations.ResourceSignatures)
        {
            using var f = new Frame();
            var schema = AtenOperations.Resolve(name, overload)!;
            var command = AtenOperations.ResourceCommand(schema);
            nint input = f.Invoke(torch, "zeros", f.Integer(8));
            nint kwargs = f.Own(Api.PyDict_New());
            nint args = command switch
            {
                AcceleratorResource.CudaTransfer => f.Tuple([input, input]),
                AcceleratorResource.PinIfNeeded or AcceleratorResource.PinCopy or AcceleratorResource.PinInto =>
                    f.Tuple([input, f.String("invalid-device")]),
                AcceleratorResource.RecordStream or AcceleratorResource.PropagateXla => f.Tuple([input, input]),
                AcceleratorResource.ChangePlanCapacity => f.Tuple([f.Integer(-1), f.Integer(32)]),
                _ => f.Tuple([f.Integer(-1)])
            };
            try
            {
                _ = devices.Execute(f, schema, args, kwargs, default);
                failures.Add($"{name}.{overload} invalid resource was accepted");
            }
            catch (NotSupportedException) { }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{name}.{overload} device guard ({error.GetType().Name})");
            }
        }
    }
}

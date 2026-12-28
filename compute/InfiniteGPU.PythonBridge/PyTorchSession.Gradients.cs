using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

public sealed unsafe partial class PyTorchSession
{
    private enum GradientPhase { None, Forward, Backward }
    private Method* _forwardMethod;
    private Method* _backwardMethod;
    private bool _differentiating;
    private bool _backwardCompleted;

    private nint ApplyGradientFunction(Frame frame, FxPlan plan, nint args)
    {
        if (_forwardMethod == null) _forwardMethod = Define("forward", &Forward);
        if (_backwardMethod == null) _backwardMethod = Define("backward", &Backward);
        nint builtins = frame.Import("builtins");
        nint attributes = frame.Own(PyDict_New());
        var self = frame.Integer(plan.Region.Id);
        Register("forward", _forwardMethod);
        Register("backward", _backwardMethod);
        var basis = frame.Attr(frame.Attr(_torch, "autograd"), "Function");
        var function = frame.Invoke(builtins, "type", frame.String("InfiniteGPURegion"), frame.Tuple([basis]), attributes);
        var parameters = Array.ConvertAll(plan.TensorArguments, i => frame.Item(args, i));
        _ = FxGradients.FrozenTargets(plan.Region,
            i => PyObject_IsTrue(frame.Attr(parameters[i], "requires_grad")) != 0);
        var value = frame.Invoke(function, "apply", parameters);
        if (plan.OutputNames is { } names)
        {
            value = plan.TupleResult
                ? frame.Tuple([.. names.Select((axes, i) => FxDimensions.Restore(frame, frame.Item(value, i), axes))])
                : FxDimensions.Restore(frame, value, names[0]);
        }
        return Frame.Retain(value);

        void Register(string name, Method* method)
        {
            var callback = frame.Own(PyCFunction_NewEx((nint)method, self, 0));
            if (PyDict_SetItemString(attributes, name, frame.Invoke(builtins, "staticmethod", callback)) != 0)
                throw Frame.Failed();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Forward(nint self, nint args) => Dispatch(args, self, phase: GradientPhase.Forward);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Backward(nint self, nint args) => Dispatch(args, self, phase: GradientPhase.Backward);

    private nint Differentiate(Frame frame, nint args, FxPlan plan, GradientPhase phase)
    {
        if (!_differentiating || PyObject_IsTrue(frame.Invoke(_torch, "is_grad_enabled")) != 0)
            throw new NotSupportedException("Only first-order gradients are supported.");
        var codec = new Tensors(frame, _torch);
        nint context = frame.Item(args, 0);
        var region = plan.Region;
        int remaining = FxTensor.MaximumBytes;
        if (phase == GradientPhase.Forward)
        {
            var forward = FxGradients.Forward(region);
            if (Frame.Count(args) != region.InputCount + 1) throw new InvalidDataException("Invalid forward ports.");
            var slots = new nint[region.InputCount + region.Steps.Count];
            var inputs = new FxTensor[region.InputCount];
            for (int i = 0; i < inputs.Length; ++i)
            {
                slots[i] = frame.Item(args, 1 + i);
                inputs[i] = codec.Read(slots[i], ref remaining);
            }
            var values = DelegateRegion(forward, inputs, region);
            for (int i = 0; i < values.Count; ++i) slots[inputs.Length + i] = codec.Write(values[i]);
            frame.Invoke(context, "save_for_backward", slots);
            var results = region.Outputs.Select(i => slots[i]).ToArray();
            return Frame.Retain(plan.TupleResult ? frame.Tuple(results) : results[0]);
        }
        if (Frame.Count(args) != region.Outputs.Count + 1) throw new InvalidDataException("Invalid backward ports.");
        var saved = new FxTensor[region.InputCount + region.Steps.Count];
        var stored = frame.Attr(context, "saved_tensors");
        if (Frame.Count(stored) != saved.Length) throw new InvalidDataException("Invalid saved FX values.");
        for (int i = 0; i < saved.Length; ++i) saved[i] = codec.Read(frame.Item(stored, i), ref remaining);
        var seeds = new FxTensor[region.Outputs.Count];
        for (int i = 0; i < seeds.Length; ++i)
            seeds[i] = codec.Read(frame.Item(args, 1 + i), ref remaining);
        var backward = FxGradients.Backward(region, saved, seeds);
        var gradients = DelegateRegion(backward.Region, backward.Inputs);
        var result = codec.Gradients(saved.AsSpan(0, region.InputCount), gradients, FxGradients.FrozenTargets(region));
        _backwardCompleted = true;
        return Frame.Retain(result);
    }
}

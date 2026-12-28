using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int CtcCalls = 12, CtcWrites = 4;
    internal static bool IsCtc(LibrarySchema schema) =>
        schema.Name is "ctc_loss" or "_ctc_loss" or "_ctc_loss_backward" or "_cudnn_ctc_loss";

    // cuDNN is not the reference device here. Its normalization mode is
    // reproduced by log_softmax, plus native CPU CTC and its explicit adjoint.
    private static nint PackedAlignmentReference(Frame f, nint torch, nint[] args, nint[] buffers)
    {
        var aten = f.Attr(f.Attr(torch,"ops"), "aten");
        var scores = f.Invoke(torch,"log_softmax",args[0],f.Integer(2));
        var labels = f.Invoke(args[1],"reshape",f.Tuple([f.Integer(1),f.Integer(1)]));
        var blank = f.Integer(0);
        var length = f.Tuple([f.Integer(1)]);
        var cost = f.Invoke(aten,"_ctc_loss",scores,labels,length,length,blank,f.Boolean(false));
        var loss = f.Item(cost,0);
        var gradient = f.Invoke(aten,"_ctc_loss_backward",f.Invoke(torch,"ones_like",loss),
            scores,labels,length,length,loss,f.Item(cost,1),blank,f.Boolean(false));
        Console.Error.WriteLine("Packed CTC via CPU PyTorch composition (log_softmax, _ctc_loss, _ctc_loss_backward).");
        return buffers.Length == 0 ? f.Tuple([loss,gradient]) :
            f.Tuple([f.Invoke(buffers[0],"copy_",loss),f.Invoke(buffers[1],"copy_",gradient)]);
    }

    private static Sample AlignmentSample(LibrarySchema schema)
    {
        if (schema.Name == "_cudnn_ctc_loss")
        {
            var one = new FxTensor(FxElementType.Int32,[1],BitConverter.GetBytes(1));
            var operands = new List<FxTensor> {F([1,1,2],0,0),one};
            var options = new List<AtenArgument> { new AtenInteger("blank",0),
                new AtenFlag("deterministic",true),new AtenFlag("zero_infinity",false) };
            if (schema.Overload == "Tensor") operands.AddRange([one,one]);
            else
            {
                options.Add(new AtenIntegers("input_lengths",[1]));
                options.Add(new AtenIntegers("target_lengths",[1]));
            }
            return new([.. operands],new([.. options]),[F([1],MathF.Log(2)),F([1,1,2],.5f,-.5f)]);
        }
        bool backward = schema.Name == "_ctc_loss_backward";
        const float never = float.NegativeInfinity;
        var loss = F([1], 0);
        var alpha = F([1,2,5], 0,0,never,never,never, 0,MathF.Log(2),0,0,never);
        var tensors = new List<FxTensor>();
        if (backward) tensors.Add(F([1], .5f));
        tensors.Add(F([2,1,3], 0,0,0, 0,0,0));
        tensors.Add(I([1,2], 1,2));
        var settings = new List<AtenArgument> { new AtenInteger("blank", 0), new AtenFlag("zero_infinity", true) };
        if (schema.Overload is "Tensor" or "Tensor_out")
        {
            tensors.Add(I([1], 2));
            tensors.Add(I([1], 2));
        }
        else
        {
            settings.Add(new AtenIntegers("input_lengths", [2]));
            settings.Add(new AtenIntegers("target_lengths", [2]));
        }
        if (backward)
        {
            tensors.Add(loss);
            tensors.Add(alpha);
        }
        if (schema.Name == "ctc_loss") settings.Add(new AtenInteger("reduction", 1));
        FxTensor[] outputs = schema.Name switch
        {
            "ctc_loss" => [F([], 0)],
            "_ctc_loss" => [loss, alpha],
            _ => [F([2,1,3], .5f,0,.5f, .5f,.5f,0)]
        };
        return new([.. tensors], new([.. settings]), outputs);
    }
}

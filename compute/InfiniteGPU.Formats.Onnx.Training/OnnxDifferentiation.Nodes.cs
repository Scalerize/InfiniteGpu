using InfiniteGPU.Compute.Operators;
using global::Onnx;
using Dimension = global::Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Formats.Onnx.Training;

internal sealed partial class OnnxDifferentiation
{
    private static CapturePort Describe(ValueInfoProto value, string role)
    {
        if (value.Type?.TensorType is not { Shape: { } shape } tensor || shape.Dim.Count > 64 ||
            !Enum.IsDefined((ScalarType)tensor.ElemType)) throw Unsupported();
        Axis[] dims = shape.Dim.Select(d => d.ValueCase switch
        {
            Dimension.ValueOneofCase.DimParam => new Axis(d.DimParam),
            Dimension.ValueOneofCase.DimValue when d.DimValue >= 0 => new Axis(d.DimValue),
            _ => throw Unsupported()
        }).ToArray();
        return new(value.Name, role, ((ScalarType)tensor.ElemType).ToString().ToLowerInvariant(), dims);
    }

    private static ValueInfoProto Port(string name, ScalarType type, IEnumerable<Axis> axes)
    {
        var shape = new TensorShapeProto();
        foreach (var axis in axes)
            shape.Dim.Add(axis.Size is { } size ? new Dimension { DimValue = size } :
                new Dimension { DimParam = axis.Symbol ?? throw Invalid() });
        return new ValueInfoProto
        {
            Name = name,
            Type = new TypeProto { TensorType = new TypeProto.Types.Tensor { ElemType = (int)type, Shape = shape } }
        };
    }

    private string AddObjective(List<ValueInfoProto> data, LossObjective objective)
    {
        var prediction = _graph.Output.SingleOrDefault(p => p.Name == objective.Output) ?? throw Invalid();
        var output = Describe(prediction, "output");
        if (output.Dtype != "float32") throw Unsupported();
        if (objective is { Kind: "loss", Target: null })
        {
            if (output.Shape.Length != 0) throw Invalid();
            return output.Name;
        }
        if (string.IsNullOrWhiteSpace(objective.Target) || !_names.TryReserve(objective.Target)) throw Invalid();
        string loss = _names.TryReserve("loss") ? "loss" : _names.Fresh("loss");
        if (objective.Kind == "mse")
        {
            data.Add(Port(objective.Target, ScalarType.Float32, output.Shape));
            string difference = Emit("Sub", output.Name, objective.Target);
            string squares = Emit("Mul", difference, difference);
            Append(new NodeProto
            {
                OpType = "ReduceMean", Input = { squares }, Output = { loss }, Attribute = { Int("keepdims", 0) }
            });
        }
        else if (objective.Kind == "crossEntropy" && output.Shape.Length == 2)
        {
            data.Add(Port(objective.Target, ScalarType.Int64, output.Shape[..1]));
            Append(new NodeProto
            {
                OpType = "SoftmaxCrossEntropyLoss", Input = { output.Name, objective.Target }, Output = { loss }
            });
        }
        else throw Invalid();
        _graph.Output.Add(Port(loss, ScalarType.Float32, []));
        return loss;
    }
}

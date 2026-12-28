using InfiniteGPU.Compute.Operators;
using Onnx;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static int LowerSelection(GraphProto graph, NodeProto node, Region region, int step, DataSelection selection)
    {
        if (selection.View is SelectionView.CoordinateColumn or SelectionView.Consecutive)
            return LowerOrderedSelection(graph, node, region, step, selection);
        if (selection.Axis is int axis) node.Attribute.Add(Integer("axis", axis));
        string? reshape = null;
        if (selection.View == SelectionView.MaskGrid)
        {
            string mask = node.Name + "_mask";
            string vector = mask + "_shape";
            graph.Initializer.Add(new TensorProto { Name = vector, DataType = 7, Dims = {1}, Int64Data = {-1} });
            graph.Node.Add(new NodeProto
            {
                OpType = "Reshape", Name = mask, Input = { node.Input[1], vector }, Output = { mask }
            });
            node.Input[1] = mask;
        }
        if (selection.Kind == OperationKind.Unique)
        {
            node.Attribute.Add(Integer("sorted", selection.Sorted ? 1 : 0));
            node.Output.Clear();
            if (selection.Projection != 0) node.Output.Add(node.Name + "_values");
            while (true)
            {
                var current = (DataSelection)region.Steps[step].Operation;
                while (node.Output.Count < current.Projection) node.Output.Add("");
                string destination = Name(region.InputCount + step);
                if (current.View == SelectionView.InverseGrid)
                {
                    reshape = destination;
                    destination = node.Name + "_inverse";
                }
                node.Output.Add(destination);
                if (!region.SharesSelection(step + 1)) break;
                ++step;
            }
        }
        else if (selection.Kind == OperationKind.NonMaxSuppression)
        {
            node.Attribute.Add(Integer("center_point_box", selection.CenterBoxes ? 1 : 0));
            for (int i = 0; i < 3 && i + 2 < node.Input.Count; ++i)
                if (((int)selection.Parameters & (1 << i)) == 0) node.Input.Insert(i + 2, "");
        }
        graph.Node.Add(node);
        if (selection.View == SelectionView.CoordinateRows)
        {
            string destination = node.Output[0];
            node.Output[0] = node.Name + "_columns";
            graph.Node.Add(new NodeProto
            {
                OpType = "Transpose", Name = node.Name + "_rows", Input = { node.Output[0] }, Output = { destination }
            });
        }
        if (reshape != null)
        {
            string shape = node.Name + "_input_shape";
            graph.Node.Add(new NodeProto { OpType = "Shape", Name = shape, Input = { node.Input[0] }, Output = { shape } });
            graph.Node.Add(new NodeProto
            {
                OpType = "Reshape", Name = node.Name + "_restore", Input = { node.Name + "_inverse", shape },
                Output = { reshape }
            });
        }
        return step;
    }

    private static int LowerOrderedSelection(GraphProto graph, NodeProto node, Region region, int step, DataSelection selection)
    {
        string source = node.Input[0];
        var nodes = new List<NodeProto>();
        var e = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        if (selection.View == SelectionView.CoordinateColumn)
        {
            string matrix = e.Call("NonZero", [source]);
            while (true)
            {
                var part = (DataSelection)region.Steps[step].Operation;
                e.Assign(Name(region.InputCount + step), "Gather", [matrix, e.Long(part.Projection)], Integer("axis", 0));
                if (!region.SharesSelection(step + 1)) break;
                ++step;
            }
            graph.Node.AddRange(nodes);
            return step;
        }

        var input = region.Values[region.Steps[step].Inputs[0]];
        long[] shape = [.. input.Dimensions];
        int axis = selection.Axis is int dim ? dim < 0 ? dim + shape.Length : dim : -1;
        long width = axis < 0 ? shape.Aggregate(1L,(size,value) => size * value) : shape[axis];
        string axisZero = e.Vector(0);
        string axisOne = e.Vector(1);
        string mask = e.Constant(new TensorProto { DataType = (int)ScalarType.Bool, Dims = {1}, Int32Data = {1} });
        if (width > 1)
        {
            // Compare whole adjacent slices. Unlike Unique, two identical
            // slices separated by a different slice start two distinct runs.
            string front = axis < 1 ? source : e.Call("Transpose", [source],
                Vector("perm", [axis, .. Enumerable.Range(0,shape.Length).Where(i => i != axis).Select(i => (long)i)]));
            string rows = e.Call("Reshape", [front,e.Vector(width,-1)]);
            string previous = e.Call("Slice", [rows,axisZero,e.Vector(width-1)]);
            string current = e.Call("Slice", [rows,axisOne,e.Vector(width)]);
            string equal = e.Cast(e.Call("Equal", [previous,current]), (int)ScalarType.Int32);
            string same = e.Call("ReduceMin", [equal,axisOne], Integer("keepdims",0));
            string changed = e.Call("Equal", [same,e.Cast(e.Long(0), (int)ScalarType.Int32)]);
            mask = e.Call("Concat", [mask,changed], Integer("axis",0));
        }
        while (true)
        {
            var part = (DataSelection)region.Steps[step].Operation;
            string target = Name(region.InputCount + step);
            switch (part.Projection)
            {
                case 0:
                    if (axis < 0) e.Assign(target, "Compress", [source,mask]);
                    else e.Assign(target, "Compress", [source,mask], Integer("axis",axis));
                    break;
                case 2:
                    string ordinals = e.Call("CumSum", [e.Cast(mask, (int)ScalarType.Int64),e.Long(0)]);
                    if (axis >= 0) e.Assign(target,"Sub",[ordinals,e.Long(1)]);
                    else e.Assign(target, "Reshape", [e.Call("Sub",[ordinals,e.Long(1)]),e.Vector(shape)]);
                    break;
                case 3:
                    string starts = e.Call("Squeeze", [e.Call("NonZero", [mask]), axisZero]);
                    string next = e.Call("Slice", [starts,axisOne,e.Vector(width)]);
                    string ends = e.Call("Concat", [next,e.Vector(width)], Integer("axis",0));
                    e.Assign(target,"Sub",[ends,starts]);
                    break;
                default: throw new InvalidDataException("Invalid consecutive projection.");
            }
            if (!region.SharesSelection(step + 1)) break;
            ++step;
        }
        graph.Node.AddRange(nodes);
        return step;
    }
}

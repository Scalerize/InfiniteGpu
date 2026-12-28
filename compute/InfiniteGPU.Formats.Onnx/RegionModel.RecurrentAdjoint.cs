using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    /// <summary>A bounded, dense adjoint. Recompute the exact IFCO state from
    /// the named forward inputs. No field depends on an opaque vendor reserve.</summary>
    private static void LowerRecurrentAdjoint(GraphProto graph,NodeProto node, RecurrentGeometry geometry,
        string?[] destinations)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain,new RegionNames(node.Name),nodes);
        var x = node.Input;
        int n = (int)geometry.Frames;
        long width = geometry.Hidden;
        string zero = expr.Vector(0);
        string[] index = [.. Enumerable.Range(0,n).Select(t => expr.Long(t))];
        string At(string source,int t) => expr.Call("Gather",[source,index[t]]);
        string Add(string a,string b) => expr.Call("Add",[a,b]);
        string Product(string a,string b) => expr.Call("MatMul",[a,b]);
        string Transpose(string matrix) => expr.Call("Transpose",[matrix]);
        string Stack(string[] values) => values.Length == 1 ? values[0] : expr.Concat(values);

        // Project all time steps at once. The only serial products are the
        // recurrent transitions and the reverse accumulation into dH.
        var xi = Product(x[0],Transpose(x[3]));
        var rh = Transpose(x[4]);
        var h = new string[n+1];
        var c = new string[n+1];
        var saved = new string[n];
        var gates = new string[n];
        h[0] = At(x[1],0);
        c[0] = At(x[2],0);
        var forward = new RecurrentCellStep(CellVariant.Lstm,0);
        var backward = new RecurrentCellStep(CellVariant.LstmGradientImpl,0);
        var constants = CellConstants.Create(expr,width,false);
        for (int t = 0; t < n; ++t)
        {
            string[] results = EmitCell(expr,[At(xi,t),Product(h[t],rh),c[t],x[5],x[6]],forward,constants);
            h[t+1] = results[0];
            c[t+1] = results[1];
            saved[t] = results[2];
        }
        string dh = At(x[8],0), dc = At(x[9],0);
        for (int t = n-1; t >= 0; --t)
        {
            string[] results = EmitCell(expr,[Add(At(x[7],t),dh),dc,c[t],c[t+1],saved[t]],
                backward,constants,reduceBias:false);
            gates[t] = results[0];
            dh = Product(results[0],x[4]);
            dc = results[1];
        }

        // Concatenation here folds time into the batch axis. Use one matrix
        // product per requested weight gradient, and one shared bias reduction.
        string? gateRows = null, transposed = null;
        string Rows() => gateRows ??= Stack(gates);
        string Columns() => transposed ??= Transpose(Rows());
        void Project(int p,string source) => expr.Assign(destinations[p]!,"Identity",[source]);
        if (destinations[0] != null)
            Project(0,expr.Call("Reshape",[Product(Rows(),x[3]),expr.Call("Shape",[x[0]])]));
        if (destinations[1] != null) Project(1,expr.Call("Unsqueeze",[dh,zero]));
        if (destinations[2] != null) Project(2,expr.Call("Unsqueeze",[dc,zero]));
        if (destinations[3] != null)
            Project(3,Product(Columns(),expr.Call("Reshape",[x[0],expr.Vector(-1,geometry.Features)])));
        if (destinations[4] != null) Project(4,Product(Columns(),Stack(h[..n])));
        if (destinations[5] != null || destinations[6] != null)
        {
            string bias = expr.Call("ReduceSum",[Rows(),zero],Integer("keepdims",0));
            if (destinations[5] != null) Project(5,bias);
            if (destinations[6] != null) Project(6,bias);
        }
        graph.Node.AddRange(nodes);
    }
}

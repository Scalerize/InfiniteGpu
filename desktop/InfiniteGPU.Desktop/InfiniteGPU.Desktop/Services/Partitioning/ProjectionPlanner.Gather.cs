using System.Buffers.Binary;
using System.Linq;
using Google.Protobuf;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    private string LookupRows(NodeProto gather, int first, int count, int rows, int resultType, GraphProto target)
    {
        string indices = gather.Input[1];
        long opset = graph.Model.OpsetImport.First(x => x.Domain == gather.Domain).Version;
        int type = graph[indices].Layout.ElementType;
        string zero = Number(type, 0), size = Number(type, rows), start = Number(type, first);
        string positive = Op("Where", Op("Less", indices, zero), Op("Add", indices, size), indices);
        string valid = Op("And", AtLeast(zero), Op("Less", positive, size));
        string inside = Op("And", AtLeast(start), Op("Less", positive, Number(type, first + count)));
        var local = Op("Where", inside, Op("Sub", positive, start), zero);
        // Preserve the original out-of-bounds error by passing an invalid local
        // index whenever an index is outside [-rows, rows).
        gather.Input[1] = Op("Where", valid, local, Number(type, count));
        target.Node.Add(gather);
        string mask;
        if (opset >= 13) mask = Op("Unsqueeze", inside, Number(7, -1, vector: true));
        else
        {
            mask = Op("Unsqueeze", inside);
            target.Node[^1].Attribute.Add(new AttributeProto
            {
                Name = "axes", Type = AttributeProto.Types.AttributeType.Ints,
                Ints = { graph[indices].Layout.Dimensions.Length }
            });
        }
        return Op("Where", mask, gather.Output[0], Number(resultType, 0));

        string AtLeast(string bound) => opset >= 12 ? Op("GreaterOrEqual", positive, bound) :
            Op("Not", Op("Less", positive, bound));

        string Op(string kind, params string[] operands)
        {
            string value = Next();
            target.Node.Add(new NodeProto { Domain = gather.Domain, OpType = kind, Input = { operands }, Output = { value } });
            return value;
        }

        string Number(int elementType, int value, bool vector = false)
        {
            var bytes = new byte[TensorLayout.Bytes(elementType, 1)];
            if (elementType == 6) BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            if (elementType == 7) BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            var scalar = new TensorProto
            {
                Name = Next(), DataType = elementType, RawData = UnsafeByteOperations.UnsafeWrap(bytes)
            };
            if (vector) scalar.Dims.Add(1);
            target.Initializer.Add(scalar);
            return scalar.Name;
        }
    }
}

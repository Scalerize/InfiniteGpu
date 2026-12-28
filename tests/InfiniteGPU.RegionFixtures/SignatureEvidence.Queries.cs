using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.TestHost;

public sealed partial class SignatureEvidence
{
    public void Query(LibrarySchema schema, QueryValue[] inputs, QueryValue output)
    {
        if (_ids.Count == 0) return;
        var operation = AtenOperations.QueryKindOf(schema) ?? throw new InvalidDataException();
        Managed(schema, "ManagedQuery", operation.ToString(), string.Join(" ", inputs.Select(value => value.Kind)),
            output.Kind.ToString(), writer =>
            {
                foreach (var value in inputs.Append(output))
                {
                    writer.Write((int)value.Kind);
                    switch (value.Kind)
                    {
                        case QueryKind.Scalar:
                            writer.Write((int)value.Scalar.Type);
                            if (value.Scalar.Type == ScalarType.Int64) writer.Write(value.Scalar.Integer);
                            else
                            {
                                writer.Write(value.Scalar.Number.Real);
                                writer.Write(value.Scalar.Number.Imaginary);
                            }
                            break;
                        case QueryKind.Text: writer.Write(value.Text!); break;
                        case QueryKind.Device: writer.Write(value.Device.ToString()); break;
                        case QueryKind.Integers:
                            writer.Write(value.Integers.Length);
                            foreach (long item in value.Integers) writer.Write(item);
                            break;
                        case QueryKind.DataType or QueryKind.Tensor:
                            writer.Write((int)value.Operand.Type);
                            writer.Write((int)value.Operand.Source);
                            if (value.Layout != null)
                            {
                                writer.Write(value.Layout.Strides.Length);
                                foreach (long item in value.Layout.Specification.Dimensions) writer.Write(item);
                                foreach (long item in value.Layout.Strides) writer.Write(item);
                                writer.Write(value.Layout.Status?.RequiresGradient ?? false);
                            }
                            break;
                    }
                }
            });
    }
}

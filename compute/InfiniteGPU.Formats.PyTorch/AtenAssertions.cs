using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static void ValidateTensors(LibrarySchema schema, AtenArguments args, TensorMetadata[] tensors,
        ReadOnlyMemory<byte>[] data, CancellationToken token)
    {
        if (PropertyKind(schema) is not { } guard || !TensorAssertions.Handles(guard) ||
            tensors.Length != schema.Inputs.Length || data.Length != schema.Inputs.Count(
                p => TensorAssertions.NeedsData(guard, p.Name))) throw Unsupported();
        args.Validate(schema);
        token.ThrowIfCancellationRequested();
        if (TensorAssertions.ReturnsDependency(guard)) TensorAssertions.CheckDependency(tensors[^1]);
        switch (guard)
        {
            case TensorProperty.AssertAsync:
            case TensorProperty.AssertWithDependency:
                ScalarGuard.Assert(tensors[0].Read(TensorProperty.AsBoolean).Scalar.Boolean);
                return;
            case TensorProperty.AssertMetadata:
                TensorAssertions.CheckMetadata(tensors[0], (args.Get("size") as AtenIntegers)?.Values,
                    (args.Get("stride") as AtenIntegers)?.Values, (args.Get("dtype") as AtenType)?.Value);
                return;
            case TensorProperty.AssertScalarWithDependency:
                if (args.Get("self") is not AtenFlag condition) throw Unsupported();
                ScalarGuard.Assert(condition.Value);
                return;
            case TensorProperty.RangeWithDependency:
            case TensorProperty.SizeWithDependency:
                if (args.Get("size") is not AtenInteger size) throw Unsupported();
                ScalarGuard.Range(size.Value, (args.Get("min") as AtenInteger)?.Value,
                    (args.Get("max") as AtenInteger)?.Value, guard == TensorProperty.SizeWithDependency);
                return;
        }
        if (guard == TensorProperty.CheckLinearStatus)
        {
            if (args.Get("api_name") is not AtenText { Value: "linalg.inv" or "linalg.solve" or "linalg.cholesky" })
                throw Unsupported();
            TensorAssertions.CheckInfo(tensors, data, args.Flag("is_matrix"), token);
            return;
        }

        static int Dimension(long value) => value is >= 1 and <= int.MaxValue ? (int)value : throw Unsupported();
        if (guard == TensorProperty.CheckCompressedIndices)
        {
            int major = Dimension(args.Integer("cdim")), minor = Dimension(args.Integer("dim"));
            bool rows = args.Flag("is_crow");
            TensorAssertions.CheckSparse(tensors, data, rows ? SparseStorage.Csr : SparseStorage.Csc,
                rows ? major : minor, rows ? minor : major, false, Dimension(args.Integer("nnz")), token);
            return;
        }
        var storage = guard switch
        {
            TensorProperty.CheckCoordinates => SparseStorage.Coo,
            TensorProperty.CheckRows => SparseStorage.Csr,
            TensorProperty.CheckColumns => SparseStorage.Csc,
            TensorProperty.CheckBlockRows => SparseStorage.Bsr,
            TensorProperty.CheckBlockColumns => SparseStorage.Bsc,
            TensorProperty.CheckCompressedMatrix when MatrixStorage(args) is { } compressed &&
                compressed != SparseStorage.Coo => compressed,
            _ => throw Unsupported()
        };
        if (args.Axes("size") is not [var m, var n]) throw Unsupported();
        TensorAssertions.CheckSparse(tensors, data, storage, Dimension(m), Dimension(n),
            args.Flag("is_coalesced"), null, token);
    }
}

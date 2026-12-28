using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class FxCompiler
{
    // PyTorch creates uninitialized row pointers, indices and values. Every
    // use must be a property read. There is intentionally no tensor slot.
    private TensorMetadata CompressedAllocation(Frame f, nint node, nint args, nint keywords, long remaining)
    {
        if (Count(args) != 5 || Count(keywords) != 2 || PyDict_GetItemString(keywords, "dtype") != _compressedType)
            throw Unsupported();
        nint layout = PyDict_GetItemString(keywords, "layout");
        var storage = layout == _csr ? SparseStorage.Csr : layout == _csc ? SparseStorage.Csc :
            layout == _bsr ? SparseStorage.Bsr : layout == _bsc ? SparseStorage.Bsc : throw Unsupported();
        nint index = f.Item(args, 4);
        var type = index == _index32 ? ScalarType.Int32 : index == _index64 ? ScalarType.Int64 : throw Unsupported();

        long Number(nint value) => f.Type(value) == _integer ? Int64(value) : throw Unsupported();
        long[] Integers(nint item)
        {
            nint kind = f.Type(item);
            if (kind != _list && kind != _tuple && kind != _immutableList || Count(item) > 2) throw Unsupported();
            return [.. f.Items(item, 2).Select(Number)];
        }

        nint users = f.Attr(node, "users");
        if (Count(users) is < 1 or > 32) throw Unsupported();
        foreach (nint user in f.Items(users, 32))
        {
            nint operands = f.Attr(user, "args");
            if (Count(operands) < 1 || f.Item(operands, 0) != node) throw Unsupported();
            var access = Properties.Identify(f, Name(f.Attr(user, "op")), f.Attr(user, "target"), operands,
                f.Attr(user, "kwargs"));
            if (access == null || AtenOperations.PropertyKind(access) is not { } property ||
                !TensorMetadata.ReadsAllocationMetadata(property)) throw Unsupported();
        }
        return TensorMetadata.PrivateCompressed(storage, Integers(f.Item(args, 2)), Number(f.Item(args, 0)),
            Number(f.Item(args, 1)), Integers(f.Item(args, 3)), type, remaining);
    }
}


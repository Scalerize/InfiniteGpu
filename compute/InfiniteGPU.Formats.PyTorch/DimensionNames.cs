using System.Collections.Immutable;

namespace InfiniteGPU.Formats.PyTorch;

/// <summary>Names are sender-side metadata. Regions contain only checked numeric axes and extents.</summary>
public sealed class DimensionNames
{
    public const int MaximumRank = 8;
    public ImmutableArray<string?> Labels { get; }
    public ImmutableArray<long> Shape { get; }
    public int Rank => Labels.Length;
    public bool Named => Labels.Any(name => name != null);

    public DimensionNames(ReadOnlySpan<string?> names, ReadOnlySpan<long> shape = default)
    {
        if (names.Length > MaximumRank || !shape.IsEmpty && names.Length != shape.Length)
            throw Invalid();
        for (int i = 0; i < names.Length; ++i)
        {
            if (!shape.IsEmpty && shape[i] is < 1 or > int.MaxValue) throw Invalid();
            if (names[i] is not { } name) continue;
            if (!Valid(name) || names[..i].Contains(name)) throw Invalid();
        }
        Labels = [.. names];
        Shape = [.. shape];
    }

    private static bool Valid(string name)
    {
        if (name.Length is 0 or > 128 || char.IsAsciiDigit(name[0])) return false;
        foreach (char c in name)
            if (c != '_' && !char.IsAsciiLetterOrDigit(c)) return false;
        return true;
    }

    public int Index(string? name)
    {
        int position = name == null ? -1 : Labels.IndexOf(name);
        return position >= 0 ? position : throw Invalid();
    }

    internal int Index(long axis)
    {
        if (axis < -Rank || axis >= Rank) throw Invalid();
        return checked((int)(axis < 0 ? Rank + axis : axis));
    }

    internal long[] Resolve(ReadOnlySpan<string?> names)
    {
        if (names.Length is 0 || names.Length > Rank) throw Invalid();
        long[] result = new long[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            int axis = Index(names[i]);
            if (result.AsSpan(0, i).Contains((long)axis)) throw Invalid();
            result[i] = axis;
        }
        return result;
    }

    public DimensionNames Rename(ReadOnlySpan<string?> labels, bool refine)
    {
        if (labels.Length != Rank) throw Invalid();
        if (refine)
            for (int i = 0; i < Rank; ++i)
                if (Labels[i] != null && Labels[i] != labels[i]) throw Invalid();
        return new(labels, Shape.AsSpan());
    }

    public DimensionNames Unify(DimensionNames other, bool broadcast)
    {
        if (!broadcast && other.Rank != Rank) throw Invalid();
        var result = new string?[Math.Max(Rank, other.Rank)];
        for (int i = 1; i <= result.Length; ++i)
        {
            string? a = i <= Rank ? Labels[^i] : null;
            string? b = i <= other.Rank ? other.Labels[^i] : null;
            if (a != null && b != null && a != b) throw Invalid();
            result[^i] = a ?? b;
        }
        return new(result);
    }

    internal DimensionNames Remove(ReadOnlySpan<long> axes, bool keep)
    {
        string?[] labels = new string?[keep ? Rank : Rank - axes.Length];
        long[] shape = Shape.IsEmpty ? [] : new long[labels.Length];
        int next = 0;
        for (int i = 0; i < Rank; ++i)
        {
            bool reduced = axes.Contains((long)i);
            if (reduced && !keep) continue;
            labels[next] = Labels[i];
            if (shape.Length != 0) shape[next] = reduced ? 1 : Shape[i];
            ++next;
        }
        return new(labels, shape);
    }

    internal DimensionNames Permute(ReadOnlySpan<long> permutation)
    {
        if (permutation.Length != Rank) throw Invalid();
        var labels = new string?[Rank];
        long[] shape = Shape.IsEmpty ? [] : new long[Rank];
        int seen = 0;
        for (int i = 0; i < Rank; ++i)
        {
            int axis = Index(permutation[i]);
            if ((seen & 1 << axis) != 0) throw Invalid();
            seen |= 1 << axis;
            labels[i] = Labels[axis];
            if (shape.Length != 0) shape[i] = Shape[axis];
        }
        return new(labels, shape);
    }

    internal DimensionNames Flatten(int first, int last, string name)
    {
        if (first < 0 || first > last || last >= Rank) throw Invalid();
        var labels = Labels.AsSpan();
        if (Shape.IsEmpty) return new([.. labels[..first], name, .. labels[(last + 1)..]]);
        long size = 1;
        for (int i = first; i <= last; ++i) size = checked(size * Shape[i]);
        var d = Shape.AsSpan();
        return new([.. labels[..first], name, .. labels[(last + 1)..]], [.. d[..first], size, .. d[(last + 1)..]]);
    }

    internal DimensionNames Unflatten(int axis, string?[] names, long[] sizes)
    {
        if (sizes.Length is 0 or > MaximumRank || sizes.Length != names.Length) throw Invalid();
        var labels = Labels.AsSpan();
        string?[] expanded = [.. labels[..axis], .. names, .. labels[(axis + 1)..]];
        if (Shape.IsEmpty || sizes.Contains(-1L)) return new(expanded);
        var d = Shape.AsSpan();
        return new(expanded, [.. d[..axis], .. sizes, .. d[(axis + 1)..]]);
    }

    private static InvalidDataException Invalid() => new("Invalid, repeated or unknown tensor dimension name.");
}

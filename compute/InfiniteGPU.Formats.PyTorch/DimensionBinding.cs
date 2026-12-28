using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

/// <summary>Ephemeral sender-side labels, consumed before building a positional FX step.</summary>
public sealed record AtenDimensionList(string Name, string?[] Labels) : AtenArgument(Name);

public sealed record DimensionBinding(LibrarySchema Positional, AtenArguments Arguments, DimensionNames Result)
{
    public static DimensionBinding Resolve(LibrarySchema named, DimensionNames source, AtenArguments arguments)
    {
        var schema = AtenOperations.PositionalSchema(named) ?? throw Invalid();
        ValidateNames(named, arguments);
        var values = new List<AtenArgument>(arguments.Values.Length);
        foreach (var value in arguments.Values)
        {
            if (value is AtenText axis && axis.Name is "dim" or "dim0" or "dim1" or "dim2" or "start_dim" or "end_dim")
                values.Add(new AtenInteger(axis.Name, source.Index(axis.Value)));
            else if (value is AtenDimensionList { Name: "dim" } list)
                values.Add(new AtenIntegers(list.Name, source.Resolve(list.Labels)));
            else if (value.Name is not ("out_dim" or "outdim" or "names" or "dims"))
                values.Add(value);
        }

        string Name(string key) => (arguments.Get(key) as AtenText)?.Value ?? throw Invalid();
        string?[] Names(string key) => (arguments.Get(key) as AtenDimensionList)?.Labels ?? throw Invalid();
        var result = source;
        if (named is { Name: "flatten", Overload: "DimnameList" })
        {
            var axes = source.Resolve(Names("dims"));
            for (int i = 1; i < axes.Length; ++i)
                if (axes[i] != axes[i - 1] + 1) throw Invalid();
            values.Add(new AtenInteger("start_dim", axes[0]));
            values.Add(new AtenInteger("end_dim", axes[^1]));
        }
        var positional = new AtenArguments([.. values]);
        positional.Validate(schema);
        int Axis(string key) => source.Index(positional.Integer(key));
        switch (named.Name)
        {
            case "rename" or "rename_" or "refine_names":
                string?[] renamed = arguments.Get("names") is AtenNone ? new string?[source.Rank] : Names("names");
                result = source.Rename(renamed, named.Name == "refine_names");
                break;
            case "empty":
                var size = positional.Axes("size");
                result = new(arguments.Get("names") is null or AtenNone ? new string?[size.Length] : Names("names"), size);
                break;
            case "flatten":
                result = source.Flatten(Axis("start_dim"), Axis("end_dim"), Name("out_dim"));
                break;
            case "unflatten":
                result = source.Unflatten(Axis("dim"), Names("names"), positional.Axes("sizes"));
                break;
            case "transpose":
                var order = Enumerable.Range(0, source.Rank).Select(i => (long)i).ToArray();
                int left = Axis("dim0"), right = Axis("dim1");
                (order[left], order[right]) = (order[right], order[left]);
                result = source.Permute(order);
                break;
            case "diagonal":
                int first = Axis("dim1"), second = Axis("dim2");
                if (first == second) throw Invalid();
                var remaining = source.Remove([first, second], false);
                result = new([.. remaining.Labels, Name("outdim")]);
                break;
            case "squeeze" or "squeeze_":
                int squeeze = Axis("dim");
                if (source.Shape.IsEmpty || source.Shape[squeeze] != 1) throw Invalid();
                result = source.Remove([squeeze], false);
                break;
            case "select" or "unbind":
                result = source.Remove([Axis("dim")], false);
                break;
            case "all" or "any" or "max" or "mean" or "min" or "median" or "nanmedian" or "mode" or "kthvalue"
                or "norm" or "logsumexp" or "prod" or "std" or "std_mean" or "sum" or "var" or "var_mean":
                result = source.Remove(positional.Axes("dim"), positional.Flag("keepdim"));
                break;
            case "cat" or "concat" or "concatenate" or "gather" or "index_select":
                result = new(source.Labels.AsSpan());
                break;
            case "align_to" or "align_as" or "align_tensors":
                throw Invalid(); // The alignment planner returns a sequence of positional views.
        }
        return new(schema, positional, result);
    }

    private static void ValidateNames(LibrarySchema schema, AtenArguments args)
    {
        if (args.Values == null || args.Values.Length > schema.Attributes.Length) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var arg in args.Values)
        {
            if (arg == null || !seen.Add(arg.Name) || Array.Find(schema.Attributes, a => a.Name == arg.Name) is not { } attr)
                throw Invalid();
            if (arg is AtenNone)
            {
                if (!attr.Nullable) throw Invalid();
                continue;
            }
            if (attr.Type == "str" && arg is not AtenText) throw Invalid();
            if (attr.Type is "List[str]" or "Optional[List[str]]" &&
                arg is not AtenDimensionList { Labels.Length: <= DimensionNames.MaximumRank }) throw Invalid();
            if (arg is AtenDimensionList && attr.Type is not ("List[str]" or "Optional[List[str]]"))
                throw Invalid();
        }
        if (schema.Attributes.Any(a => a.Required && !seen.Contains(a.Name))) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Invalid named ATen overload or dimension arguments.");
}

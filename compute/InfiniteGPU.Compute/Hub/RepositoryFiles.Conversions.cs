using System.Text.RegularExpressions;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

internal static partial class RepositoryFiles
{
    [GeneratedRegex(@"\Aflax_model(?:-\d{5}-of-\d{5})?\.msgpack\z", RegexOptions.CultureInvariant)]
    internal static partial Regex FlaxName();

    [GeneratedRegex(@"\Atf_model(?:-\d{5}-of-\d{5})?\.h5\z", RegexOptions.CultureInvariant)]
    internal static partial Regex TensorFlowName();

    internal sealed record CheckpointFormat(string Stem, string Extension, Regex Names)
    {
        internal string File => Stem + Extension;

        internal string Shard(int i, int count) =>
            FormattableString.Invariant($"{Stem}-{i:00000}-of-{count:00000}{Extension}");

        internal bool HasSource(IReadOnlyList<PipelineFile> files) =>
            files.Any(f => Names.IsMatch(f.Remote) || f.Remote == File + ".index.json");

        internal bool Matches(PipelineFile file) => Names.IsMatch(file.Name) &&
            file.Remote.EndsWith(Extension, StringComparison.Ordinal);
    }

    internal static readonly CheckpointFormat Flax = new("flax_model", ".msgpack", FlaxName());
    internal static readonly CheckpointFormat Keras = new("tf_model", ".h5", TensorFlowName());

    internal static bool IsConverted(string name) =>
        name.EndsWith(".msgpack", StringComparison.Ordinal) || name.EndsWith(".h5", StringComparison.Ordinal);

    internal static bool IsGguf(PipelineFile file) => !file.Remote.Contains('/') && HubReference.Relative(file.Remote)
        && file.Remote.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);
}

namespace InfiniteGPU.Compute.Hub;

public enum InputProcessor { Text, Media, TextAndMedia }

/// <summary>Processor files pinned to the same folder and commit as the model.
/// No configuration can add a path, URL, source file or remote class.</summary>
public sealed class ProcessorSnapshot
{
    private readonly IReadOnlyDictionary<string, byte[]> _files;
    public long Bytes { get; }
    public string Sha256 { get; }
    public InputProcessor Kind { get; }

    internal ProcessorSnapshot(IReadOnlyDictionary<string, byte[]> files, InputProcessor kind)
    {
        if (!Complete(files.Keys, kind) || files.Keys.Any(name => !Accepts(name, kind)))
            throw new InvalidDataException("The selected processor is incomplete.");
        Kind = kind;
        _files = files;
        Bytes = files.Values.Sum(bytes => bytes.LongLength);
        Sha256 = SnapshotIdentity.Complete(files);
    }

    /// <summary>Decoding needs only the pinned vocabulary, even when the model also processed a file.</summary>
    public string VocabularySha256() => Kind switch
    {
        InputProcessor.Text => Sha256,
        InputProcessor.TextAndMedia => SnapshotIdentity.Complete(_files
            .Where(item => Accepts(item.Key, InputProcessor.Text))
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal)),
        _ => throw new InvalidDataException("This processor has no vocabulary.")
    };

    internal static bool Complete(IEnumerable<string> names, InputProcessor kind)
    {
        if (kind != InputProcessor.TextAndMedia) return names.Any(name => Required(name, kind));
        bool text = false, media = false;
        foreach (var name in names)
        {
            text |= Required(name, InputProcessor.Text);
            media |= Required(name, InputProcessor.Media);
            if (text && media) return true;
        }
        return false;
    }

    internal static bool Required(string name, InputProcessor kind) => kind switch
    {
        InputProcessor.Text => name is "tokenizer.json" or "vocab.txt" or "vocab.json" or
            "tokenizer.model" or "spiece.model" or "sentencepiece.bpe.model" or "sentencepiece.model",
        InputProcessor.Media => name is "preprocessor_config.json" or "processor_config.json",
        _ => false
    };

    internal static bool Accepts(string name, InputProcessor kind) =>
        kind == InputProcessor.TextAndMedia ? Accepts(name, InputProcessor.Text) || Accepts(name, InputProcessor.Media) :
        Required(name, kind) ||
        kind == InputProcessor.Text &&
            name is "tokenizer_config.json" or "special_tokens_map.json" or "added_tokens.json" or "merges.txt";

    public void WriteFiles(string directory, CancellationToken ct)
    {
        string target = Directory.CreateDirectory(Path.Combine(directory, "processor")).FullName;
        foreach (var (name, data) in _files)
        {
            ct.ThrowIfCancellationRequested();
            using var output = new FileStream(Path.Combine(target, name), FileMode.CreateNew, FileAccess.Write);
            output.Write(data);
        }
    }
}

public sealed partial class HubClient
{
    private async Task<ProcessorSnapshot> ReadProcessorAsync(HubLocation location, PublicRepository manifest,
        HubReadPolicy policy, long metadata, InputProcessor kind, CancellationToken ct)
    {
        var files = manifest.Files.Where(f => ProcessorSnapshot.Accepts(f.Remote, kind)).ToArray();
        long left = Math.Min(32L << 20, policy.MaxMetadataBytes - metadata);
        if (!ProcessorSnapshot.Complete(files.Select(f => f.Remote), kind))
            throw new NotSupportedException("The selected model does not include this processor.");
        foreach (var file in files)
        {
            if (file.Bytes <= 0 || file.Bytes > left)
                throw new InvalidDataException("The processor exceeds the metadata budget.");
            left -= file.Bytes;
        }
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in files)
            result.Add(file.Remote, await ReadDescriptionAsync(location.Resolve(manifest.Revision, file.Remote), file, policy, ct));
        return new(result, kind);
    }
}

using System.Globalization;
using System.Runtime.CompilerServices;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Exact source semantics. Opset 17 may select a schema introduced at opset 13.</summary>
public readonly record struct OperationSignature(string Domain, string Name, string Revision, string Overload)
{
    public override string ToString() =>
        $"{Domain}::{Name}{(Overload.Length == 0 ? "" : "." + Overload)}@{Revision}";
}

/// <summary>
/// Shared by parsers, scheduling and capability checks. A family is a search hint only.
/// A kernel must bind the exact signature, arguments and types before it can run.
/// </summary>
public sealed class OperationContract
{
    public OperationSignature Id { get; }
    public LibrarySchema? Schema { get; }
    public OperationKind? Candidate { get; }
    public OperatorEffects Effects { get; }
    public PartitionRule Partition { get; }
    public bool IsExtension => Schema == null;
    public bool HasAliases { get; }

    internal OperationContract(LibrarySchema schema, string torchVersion)
    {
        Schema = schema;
        HasAliases = schema.Inputs.Any(p => p.Alias != null) || schema.Outputs.Any(p => p.Alias != null);
        var effects = schema.WritesState ? OperatorEffects.State : OperatorEffects.None;
        if (schema.Domain == "aten")
        {
            Id = new("aten", schema.Name, torchVersion, schema.Overload);
            Candidate = OperationNames.Torch(schema.Name);
            // Aliasing, mutation and RNG must survive source import. Only a converter
            // that has checked the actual arguments may replace an opaque call.
            Effects = effects | OperatorEffects.Opaque;
            Partition = PartitionRule.Whole;
        }
        else
        {
            var key = OperatorKey.Onnx(schema.Domain, schema.Name,
                schema.Since ?? throw new InvalidDataException("Missing ONNX schema version."));
            Id = Identity(key);
            var rules = OperatorSchemas.Standard.Resolve(key);
            Candidate = OperationNames.Onnx(schema.Domain, schema.Name);
            Effects = effects | rules.Effects;
            Partition = rules.Rule;
        }
    }

    internal OperationContract(OperatorSchema extension)
    {
        Id = Identity(extension.Key);
        Effects = extension.Effects;
        Partition = extension.Rule;
    }

    private static OperationSignature Identity(OperatorKey key) =>
        new(key.Domain.Length == 0 ? "ai.onnx" : key.Domain, key.Name,
            key.Version.ToString(CultureInfo.InvariantCulture), "");
}

/// <summary>
/// Common index for all pinned source signatures plus the calling host's extra domains.
/// Materializes contracts lazily, so opening a model never enumerates the inventory.
/// </summary>
public sealed class OperationCatalog
{
    private readonly LibrarySchemas schemas;
    private readonly ConditionalWeakTable<LibrarySchema, OperationContract> contracts = new();
    private readonly OperatorRegistry<OperationContract> extensions;
    private readonly OperationContract[] extra;
    public static OperationCatalog Standard { get; } = new([]);

    public OperationCatalog(IEnumerable<OperatorSchema> platformOperations)
    {
        ArgumentNullException.ThrowIfNull(platformOperations);
        schemas = LibrarySchemas.Standard;
        var entries = OperatorSchemas.BuiltIns().Where(s => s.Key.Domain.Length != 0)
            .Concat(platformOperations).Select(s =>
            {
                s.Key.Validate();
                if (s.Key.Domain is "" or "aten" or "ai.onnx" ||
                    s.Key.Domain.StartsWith("ai.onnx.", StringComparison.Ordinal))
                    throw new ArgumentException("Extension domains cannot replace standard operators.");
                return (s.Key, Value: new OperationContract(s));
            }).ToArray();
        extensions = new(entries);
        extra = entries.Select(entry => entry.Value).ToArray();
    }

    public OperationContract? Onnx(OperatorKey key)
    {
        key.Validate();
        key = OperatorKey.Onnx(key.Domain, key.Name, key.Version);
        return schemas.Onnx(key) is { } schema ? Get(schema) : extensions.Find(key);
    }

    public OperationContract? Aten(string version, string operation) =>
        schemas.Aten(version, operation) is { } schema ? Get(schema) : null;

    public IEnumerable<OperationContract> Enumerate() =>
        schemas.EnumerateSignatures().Select(Get).Concat(extra);

    private OperationContract Get(LibrarySchema schema) =>
        contracts.GetValue(schema, value => new(value, schemas.TorchVersion));
}

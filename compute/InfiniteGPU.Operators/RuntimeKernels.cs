using System.Collections.Frozen;
using System.IO.Compression;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Operators;

[Flags]
public enum KernelProviders { None = 0, Cpu = 1, DirectMl = 2 }

/// <summary>Catalog entries indicate registered dense types. An accelerator still has to place the graph.</summary>
public interface IRuntimeKernels
{
    string RuntimeVersion { get; }
    KernelProviders Providers(OperatorKey schema, string typeParameter, ScalarType type);
}

/// <summary>Registrations generated from the same versions used by the desktop and the portable CPU worker.</summary>
public sealed class RuntimeKernels : IRuntimeKernels
{
    private readonly record struct Constraint(KernelProviders Provider, int Since, int Until, uint Types);
    private readonly record struct Slot(string Domain, string Name, string Variable);
    private readonly FrozenDictionary<Slot, Constraint[]> _index;
    public string RuntimeVersion { get; }
    public static RuntimeKernels Desktop { get; } = new(KernelRuntimeDto.DesktopVersion);
    private static readonly Lazy<RuntimeKernels> Portable = new(() => new("1.23.2"));
    private static readonly Lazy<RuntimeKernels> Extended = new(() => new(KernelRuntimeDto.CpuVersion));
    public static RuntimeKernels CpuExtension => Extended.Value;

    public static IRuntimeKernels ForVersion(string version) => version switch
    {
        KernelRuntimeDto.DesktopVersion => Desktop,
        KernelRuntimeDto.CpuVersion => CpuExtension,
        "1.23.2" => Portable.Value,
        _ => throw new NotSupportedException("No kernel catalog for this ONNX Runtime release.")
    };

    private RuntimeKernels(string version)
    {
        RuntimeVersion = version;
        using var resource = typeof(RuntimeKernels).Assembly.GetManifestResourceStream("InfiniteGPU.Compute.RuntimeKernels")
            ?? throw Invalid();
        using var archive = new GZipStream(resource, CompressionMode.Decompress);
        using var data = JsonDocument.Parse(archive);
        var root = data.RootElement;
        if (root.GetProperty("version").GetInt32() != 1) throw Invalid();
        var index = new Dictionary<Slot, List<Constraint>>();
        foreach (var registration in root.GetProperty("runtimes").GetProperty(version).EnumerateArray())
        {
            var provider = registration[0].GetString() switch
            {
                "cpu" => KernelProviders.Cpu, "dml" => KernelProviders.DirectMl, _ => throw Invalid()
            };
            var domain = registration[1].GetString() ?? throw Invalid();
            var name = registration[2].GetString() ?? throw Invalid();
            int first = registration[3].GetInt32(), last = registration[4].GetInt32();
            foreach (var parameter in registration[5].EnumerateObject())
            {
                var slot = new Slot(domain, name, parameter.Name);
                uint mask = 0;
                foreach (var item in parameter.Value.EnumerateArray())
                    mask |= Bit(Parse(item.GetString() ?? throw Invalid()));
                if (!index.TryGetValue(slot, out var constraints)) index.Add(slot, constraints = []);
                constraints.Add(new(provider, first, last, mask));
            }
        }
        _index = index.ToFrozenDictionary(p => p.Key, p => p.Value.ToArray());
    }

    /// <param name="schema">Use the operator's SinceVersion, not the opset imported by the model.</param>
    public KernelProviders Providers(OperatorKey schema, string typeParameter, ScalarType type)
    {
        var result = KernelProviders.None;
        if (_index.TryGetValue(new(schema.Domain, schema.Name, typeParameter), out var entries))
            foreach (var registration in entries)
                if (registration.Since <= schema.Version && schema.Version <= registration.Until &&
                    (registration.Types & Bit(type)) != 0)
                    result |= registration.Provider;
        return result;
    }

    /// <summary>Candidate dense CPU registrations absent from every provider in the other runtime.
    /// The caller still has to resolve the actual schema, bind its type variable and consider portable rewrites.</summary>
    public IEnumerable<(OperatorKey Key, string Variable, ScalarType Type)> AdditionalCpuTypes(RuntimeKernels baseline)
    {
        foreach (var (slot, entries) in _index)
        foreach (var entry in entries)
        {
            if (entry.Provider != KernelProviders.Cpu) continue;
            var key = new OperatorKey(slot.Domain, slot.Name, entry.Since);
            for (int id = 1; id < 32; id++)
            {
                var type = (ScalarType)id;
                if ((entry.Types & Bit(type)) != 0 && KernelProfileDto.CanTransfer(id) &&
                    baseline.Providers(key, slot.Variable, type) == KernelProviders.None)
                    yield return (key, slot.Variable, type);
            }
        }
    }

    internal static ScalarType Parse(string type) => type switch
    {
        "float" => ScalarType.Float32,
        "double" => ScalarType.Float64,
        _ => ValueShape.Parse(type)
    };

    private static uint Bit(ScalarType type) => (uint)type is > 0 and < 32 ? 1u << (int)type : 0;
    private static InvalidDataException Invalid() => new("Invalid built-in kernel table.");
}

using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>One immutable identity for inspection, quote, dispatch, cached headers and worker replay.</summary>
public static class ComponentSelection
{
    public static string Key(IReadOnlyDictionary<string, string>? pins, PipelineAdapter? adapter = null)
    {
        pins = WithBase(pins, adapter);
        if (pins is not { Count: > 0 }) return "";
        if (pins.Count > 32) throw Invalid();
        var canonical = new StringBuilder();
        foreach (var (candidate, value) in pins.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (candidate is not { Length: > 0 and <= 384 } || !HubLocation.Valid(candidate) ||
                HubLocation.Parse(candidate) is not { Checkpoint: null } source || value == null ||
                value.Length > 0 && (value.Length != source.Repository.Length + 41 ||
                    !value.StartsWith(source.Repository + "@", StringComparison.Ordinal) ||
                    !HubRevision.ValidCommit(value[^40..])))
                throw Invalid();
            canonical.Append(candidate).Append('=').Append(value).Append('\n');
        }
        if (adapter != null)
        {
            canonical.Append(FormattableString.Invariant(
                $"adapter:{adapter.Version}:{adapter.Basis}:{adapter.File}:{adapter.Scaling}:{adapter.Scale:R}:{adapter.Alpha:R}"));
            if (adapter.BasisFile != null) canonical.Append("\ncheckpoint:").Append(adapter.BasisFile);
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    private static IReadOnlyDictionary<string, string>? WithBase(IReadOnlyDictionary<string, string>? pins,
        PipelineAdapter? adapter)
    {
        if (adapter == null) return pins;
        if (!adapter.IsValid() || pins is { Count: > 32 }) throw Invalid();
        var (key, pin) = adapter.Pin();
        if (pins != null && pins.TryGetValue(key, out string? selected))
        {
            if (selected == pin) return pins;
            if (selected is not { Length: 0 } && !pin.Equals(selected, StringComparison.OrdinalIgnoreCase)) throw Invalid();
        }
        var merged = pins == null ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(pins, StringComparer.Ordinal);
        merged[key] = pin;
        return merged;
    }

    public static string Uri(string model, string revision, IReadOnlyDictionary<string, string>? pins,
        PipelineAdapter? adapter = null)
    {
        string key = Key(pins, adapter);
        return $"https://huggingface.co/{model}/tree/{revision}#pipeline" + (key.Length == 0 ? "" : "." + key);
    }

    public static HubReadPolicy Apply(HubReadPolicy policy, IReadOnlyDictionary<string, string>? selected,
        PipelineAdapter? adapter = null)
    {
        if (policy.Adapter != null && adapter != null && policy.Adapter != adapter) throw Invalid();
        adapter ??= policy.Adapter;
        selected = WithBase(selected, adapter);
        if (selected is not { Count: > 0 }) return policy;
        _ = Key(selected);
        var pins = new Dictionary<string, string>(policy.PinnedComponents ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach (var (key, target) in selected)
        {
            if (pins.TryGetValue(key, out string? configured))
            {
                if (target.Length > 0 && !configured.Equals(target, StringComparison.OrdinalIgnoreCase)) throw Invalid();
            }
            else pins.Add(key, target);
        }
        return policy with
        {
            PinnedComponents = pins,
            Adapter = adapter,
            SelectedComponents = new Dictionary<string, string>(selected, StringComparer.Ordinal)
        };
    }

    public static void Check(IReadOnlyDictionary<string, string>? selected, IReadOnlyDictionary<string, string> actual,
        PipelineAdapter? adapter = null, PipelineAdapter? observed = null)
    {
        if (adapter != observed) throw Invalid();
        selected = WithBase(selected, adapter);
        if (selected == null) return;
        foreach (var (candidate, value) in selected)
            if (!actual.TryGetValue(candidate, out var pin) || value.Length > 0 &&
                !value.Equals(pin, StringComparison.OrdinalIgnoreCase)) throw Invalid();
    }

    /// <summary>A component assignment must contain exactly the revision pins negotiated at inspection.
    /// No server defaults or unrelated configured models can select additional sources on this PC.</summary>
    public static HubReadPolicy Replay(HubReadPolicy policy, IReadOnlyDictionary<string, string>? selected,
        PipelineAdapter? adapter, IReadOnlyDictionary<string, byte[]>? headers)
    {
        if (policy.Adapter != null && policy.Adapter != adapter ||
            adapter != null && !Pinned(adapter, selected, policy.PinnedComponents) ||
            selected is { Count: > 32 } || selected != null &&
            selected.Any(pair => string.IsNullOrEmpty(pair.Value) || policy.PinnedComponents == null ||
                !policy.PinnedComponents.TryGetValue(pair.Key, out string? pin) ||
                !pair.Value.Equals(pin, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("This lease has missing or inconsistent component revisions.");
        // Clear all catalog-side choices first. In particular, Apply with
        // no requested pins must not inherit another model's adapter or inputs.
        var worker = policy with
        {
            PinnedComponents = new Dictionary<string, string>(StringComparer.Ordinal),
            SelectedComponents = null, IncludeAlternatives = false, AutoResolveComponents = false
        };
        return Apply(worker, selected, adapter).ForWorker(headers);
    }

    public static bool Pinned(PipelineAdapter adapter, IReadOnlyDictionary<string, string>? selected,
        IReadOnlyDictionary<string, string>? configured)
    {
        if (!adapter.IsValid() || selected == null || configured == null) return false;
        var (key, pin) = adapter.Pin();
        return selected.TryGetValue(key, out string? actual) && actual == pin &&
            configured.TryGetValue(key, out string? expected) && expected == pin;
    }

    private static ArgumentException Invalid() =>
        new("The selected components must match the model's declared public repositories and revisions.");
}

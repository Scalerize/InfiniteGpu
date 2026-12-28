using System.Collections.Frozen;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Versioned dispatcher shared by capability descriptions, shape functions and backend rules.
/// A binding applies from its declared version up to the next registered change.</summary>
public sealed class OperatorRegistry<T> where T : class
{
    private readonly FrozenDictionary<(string Domain, string Name), (OperatorKey Key, T Value)[]> _entries;

    public OperatorRegistry(IEnumerable<(OperatorKey Key, T Value)> registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        _entries = registrations.GroupBy(r => (r.Key.Domain, r.Key.Name)).ToFrozenDictionary(g => g.Key, g =>
        {
            var versions = g.OrderByDescending(r => r.Key.Version).ToArray();
            for (int i = 0; i < versions.Length; i++)
            {
                var (key, value) = versions[i];
                key.Validate();
                ArgumentNullException.ThrowIfNull(value);
                if (i > 0 && key.Version == versions[i - 1].Key.Version)
                    throw new ArgumentException($"Duplicate registration for {key.Domain}/{key.Name}@{key.Version}.");
            }
            return versions;
        });
    }

    public T? Find(OperatorKey key) => Binding(key)?.Value;

    /// <summary>Retain the revision that introduced a rule alongside the requested opset.</summary>
    public (OperatorKey Key, T Value)? Binding(OperatorKey key)
    {
        key.Validate();
        if (_entries.TryGetValue((key.Domain, key.Name), out var versions))
            foreach (var registration in versions)
                if (registration.Key.Version <= key.Version) return registration;
        return null;
    }
}

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private sealed record ResolvedComponent(string Selector, HubLocation Location, PublicRepository Source)
    {
        internal string Reference => Location.Repository + "@" + Source.Revision;
        internal PipelineFile Origin(PipelineFile file)
        {
            string path = Location.Folder + file.Remote;
            return file with { Remote = path, Component = new(Location.Repository, Source.Revision, path) };
        }
    }

    private sealed class ComponentSet(ComponentRequirement[] requirements,
        IReadOnlyDictionary<string, ResolvedComponent> resolved)
    {
        private readonly Dictionary<string, (string Candidate, string Pin)> _requested = new(StringComparer.Ordinal);

        internal IReadOnlyDictionary<string, ResolvedComponent> Resolved => resolved;
        internal IReadOnlyDictionary<string, string> Pins => resolved.Values.DistinctBy(x => x.Selector)
            .ToDictionary(x => x.Selector, x => x.Reference, StringComparer.Ordinal);

        internal void Remember(string role, string candidate, string selection) => _requested[role] = (candidate, selection);

        // A missing sibling must not discard an explicit pin. Include custom
        // candidates in the role that authorized them, but never leak unrelated
        // server configuration or present an unpinned choice as a verified pin.
        internal ModelAlternatives Alternatives(string repository, string revision)
        {
            var pins = new Dictionary<string, string>(Pins, StringComparer.Ordinal);
            var choices = requirements.Select(role =>
            {
                if (!_requested.TryGetValue(role.Role, out var item)) return role;
                if (item.Pin.Length != 0) pins.TryAdd(item.Candidate, item.Pin);
                if (!role.AllowCompatibleSource || role.Candidates.Contains(item.Candidate, StringComparer.Ordinal))
                    return role;
                return role with { Candidates = [.. role.Candidates, item.Candidate] };
            }).ToArray();
            return new(repository, revision, [], [], [], false) { Components = choices, ComponentPins = pins };
        }
    }

    /// <summary>Pin a selected public component or subdirectory without downloading its weights.
    /// The caller passes the exact candidate as the key in HubReadPolicy.PinnedComponents.</summary>
    public async Task<string> PinComponentAsync(string candidate, CancellationToken ct, HubReadPolicy? policy = null)
    {
        var location = ComponentLocation(candidate);
        policy ??= new();
        string? revision = ComponentSource.BaseRevision(policy, location.Repository, candidate);
        var source = await ReadRepositoryAsync(location.Repository, revision, policy, ct);
        if (location.Folder.Length != 0) _ = Subdirectory(source, location.Folder);
        return location.Repository + "@" + source.Revision;
    }

    private static HubLocation ComponentLocation(string candidate)
    {
        if (candidate is not { Length: > 0 and <= 384 } || !HubLocation.Valid(candidate) ||
            HubLocation.Parse(candidate) is not { Checkpoint: null } location ||
            candidate.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || ComponentCheckpoint.IsState(candidate))
            throw new InvalidDataException("A dependency must be a public Hub repository or component folder.");
        return location;
    }

    private static ModelLoadException ComponentFailure(string repository, PublicRepository source,
        ComponentSet components, string message, ModelLoadFailure failure = ModelLoadFailure.NeedsBase,
        Exception? cause = null) =>
        new(failure, message, components.Alternatives(HubLocation.Parse(repository).Repository, source.Revision), cause);

    private async Task<ComponentSet> ResolveComponentsAsync(string repository, PublicRepository manifest,
        ComponentRequirement[] requirements, HubReadPolicy policy, CancellationToken ct, bool requireSelection = false)
    {
        var resolved = new Dictionary<string, ResolvedComponent>(StringComparer.Ordinal);
        var result = new ComponentSet(requirements, resolved);
        var selected = new List<(string Role, string Candidate, HubLocation Location, string? Revision)>();
        // A catalog can carry unrelated server configuration. Only an explicit
        // selection (or its exact replay in a worker lease) can replace a source.
        var choicesFromCaller = policy.SelectedComponents ??
            (policy.CheckpointHeaders == null ? null : policy.PinnedComponents);
        var other = choicesFromCaller?.Keys.Except(requirements.SelectMany(x => x.Candidates), StringComparer.Ordinal)
            .ToArray() ?? [];
        ComponentRequirement? substitute = null;
        if (other.Length > 0)
        {
            var alternatives = requirements.Where(r => r.AllowCompatibleSource).ToArray();
            if (other.Length != 1 || alternatives.Length != 1)
                throw ComponentFailure(repository, manifest, result, "The selected source has no unique component role.");
            substitute = alternatives[0];
        }
        bool missing = false;
        foreach (var requirement in requirements)
        {
            foreach (string candidate in requirement.Candidates) _ = ComponentLocation(candidate);
            // A configured revision may constrain a choice, but must never
            // imply consent to a replacement or restricted base.
            var choices = requirement.Candidates.Where(c => choicesFromCaller?.ContainsKey(c) == true).ToArray();
            if (requirement == substitute) choices = [.. choices, .. other];
            // Defaults apply only to roles left open by the customer. A worker
            // can replay exactly the selected components, never other defaults.
            if (choices.Length == 0 && !requireSelection && policy.CheckpointHeaders == null)
                choices = requirement.Candidates.Where(c => policy.PinnedComponents?.ContainsKey(c) == true).ToArray();
            if (choices.Length > 1)
                throw ComponentFailure(repository, manifest, result, "Select a single source for each component.");
            if (choices.Length == 0)
            {
                if (requirement.Optional) continue;
                if (requireSelection || !policy.AutoResolveComponents || policy.CheckpointHeaders != null ||
                    requirement.Candidates.Length != 1)
                {
                    missing = true;
                    continue;
                }
                choices = requirement.Candidates;
            }
            string selector = choices[0];
            var location = ComponentLocation(selector);
            string? revision = ComponentSource.BaseRevision(policy, location.Repository, selector);
            // The catalog can resolve the current public commit for a source
            // the caller actually chose. It cannot pick the source itself.
            if (requireSelection && revision == null && choicesFromCaller?.GetValueOrDefault(selector) != "")
                throw ComponentFailure(repository, manifest, result, "Select a revision of this component.");
            if (location.Repository.Equals(HubLocation.Parse(repository).Repository, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A model cannot select itself as an external component.");
            if (policy.SelectedComponents?.TryGetValue(selector, out string? explicitChoice) == true)
                result.Remember(requirement.Role, selector, explicitChoice);
            selected.Add((requirement.Role, selector, location, revision));
        }
        // Do not fetch a partial chain when the catalog still needs an explicit choice.
        if (missing) throw ComponentFailure(repository, manifest, result, "Select the missing model components.");
        foreach (var group in selected.GroupBy(x => x.Location.Repository, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            string[] pins = group.Select(x => x.Revision).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (pins.Length > 1) throw new InvalidDataException("Components from one repository must share a revision.");
            PublicRepository source;
            try
            {
                source = await ReadRepositoryAsync(group.Key, pins.FirstOrDefault(),
                    policy with { IncludeAlternatives = true }, ct);
            }
            catch (Exception ex) when (ex is ModelLoadException { Failure: ModelLoadFailure.AccessRequired } ||
                ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound or
                    System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized })
            {
                throw ComponentFailure(repository, manifest, result,
                    "A required component is not publicly available at the selected revision.", cause: ex);
            }
            foreach (var (role, selector, location, _) in group)
            {
                var files = location.Folder.Length == 0 ? source : Subdirectory(source, location.Folder);
                resolved.Add(role, new(selector, location, files));
            }
        }
        return result;
    }
}

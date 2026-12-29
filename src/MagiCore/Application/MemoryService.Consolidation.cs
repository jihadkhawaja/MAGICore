using System.Globalization;
using System.Text.Json;

namespace MagiCore;

public sealed partial class MemoryService
{
    private const string SummaryType = "consolidated_memory";
    private const string ObservationType = "session_observation";
    private const string ReflectionType = "memory_reflection";

    private static IEnumerable<Memory> SelectEvidence(IEnumerable<Memory> memories, int maxItems) =>
        memories.Where(m => m.MemoryType is not (SummaryType or ObservationType or ReflectionType)
                && IsSearchable(m, null) && !(m.ExpiresAt <= DateTimeOffset.UtcNow))
            .OrderByDescending(m => m.UpdatedAt).ThenBy(m => m.Id, StringComparer.Ordinal).Take(maxItems);

    private static object OwnerKey(Memory m) => new { m.UserId, m.AgentId, m.RunId, m.Scope, m.Behavior };

    public async Task<IReadOnlyList<Memory>> ConsolidateAsync(MemoryFilter? filter = null, int maxItems = 10, CancellationToken cancellationToken = default)
    {
        if (maxItems < 0) throw new ArgumentOutOfRangeException(nameof(maxItems));
        if (maxItems == 0) return [];
        await maintenanceLock.WaitAsync(cancellationToken);
        try
        {
            var evidence = await GetAllAsync(filter, cancellationToken);
            var summaries = new List<Memory>();
            foreach (var group in SelectEvidence(evidence, maxItems).GroupBy(OwnerKey))
            {
                var summary = await DeriveAsync(group.ToArray(), SummaryType, null, 0, cancellationToken);
                if (summary is not null) summaries.Add(summary);
            }
            return summaries;
        }
        finally { maintenanceLock.Release(); }
    }

    public async Task<ObservationResult> ObserveAsync(MemoryFilter filter, ObservationOptions? options = null, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(filter);
        Guard.NotNullOrWhiteSpace(filter.UserId);
        options ??= new ObservationOptions();
        if (options.MaxItems <= 0 || options.ObservationTokens <= 0 || options.ReflectionTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(options));

        await maintenanceLock.WaitAsync(cancellationToken);
        try
        {
            var records = await GetAllAsync(filter, cancellationToken);
            var observations = new List<Memory>();
            var reflections = new List<Memory>();
            foreach (var group in SelectEvidence(records, options.MaxItems).GroupBy(OwnerKey))
            {
                var current = new List<Memory>();
                foreach (var session in group.GroupBy(m => m.Metadata.GetValueOrDefault("session_id"), StringComparer.Ordinal))
                {
                    var observation = await DeriveAsync(session.ToArray(), ObservationType, options, options.ObservationTokens, cancellationToken);
                    if (observation is not null) current.Add(observation);
                }
                observations.AddRange(current);
                if (current.Count == 0) continue;
                var reflection = await DeriveAsync(current, ReflectionType, options, options.ReflectionTokens, cancellationToken);
                if (reflection is not null) reflections.Add(reflection);
            }
            return new ObservationResult(observations, reflections);
        }
        finally { maintenanceLock.Release(); }
    }

    private async Task<Memory?> DeriveAsync(IReadOnlyList<Memory> sources, string type, ObservationOptions? options,
        int budget, CancellationToken token)
    {
        var owner = sources[0];
        var provenance = JsonSerializer.Serialize(sources.Select(m => new MemorySource(m.Id, MemoryProvenance.Revision(m))));
        var filter = new MemoryFilter(owner.UserId, owner.AgentId, owner.RunId, owner.Scope,
            Behavior: owner.Behavior, MemoryType: type);
        var text = options is null ? string.Join(" ", sources.Select(m => m.Text))
            : await CompressAsync(sources, options, budget, token);
        if (string.IsNullOrWhiteSpace(text)) return null;
        var previous = (await GetAllAsync(filter, token)).FirstOrDefault(m => SameOwner(owner, m)
            && m.Metadata.GetValueOrDefault(MemoryProvenance.Key) == provenance && m.Text == text);
        if (previous is not null) return previous;
        if (consolidationVerifier is not null && !(await consolidationVerifier.VerifyAsync(sources, text, token)).IsValid)
            return null;

        // Only common attributes describe the entire group. Never promote event time from one member.
        var metadata = owner.Metadata.Where(pair => pair.Key != MemoryProvenance.Key
                && pair.Key != TemporalMemoryMetadata.ReferenceTimeKey && !pair.Key.StartsWith("summary_", StringComparison.Ordinal)
                && sources.All(m => m.Metadata.TryGetValue(pair.Key, out var value) && value == pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        metadata["summary_source_count"] = sources.Count.ToString(CultureInfo.InvariantCulture);
        metadata["summary_window_start"] = sources.Min(m => m.CreatedAt).ToString("O");
        metadata["summary_window_end"] = sources.Max(m => m.UpdatedAt).ToString("O");
        metadata["summary_generated_at"] = DateTimeOffset.UtcNow.ToString("O");
        var add = new MemoryAddOptions
        {
            UserId = owner.UserId, AgentId = owner.AgentId, RunId = owner.RunId, Scope = owner.Scope,
            Behavior = owner.Behavior, Metadata = metadata, MemoryType = type, Infer = false, Deduplicate = false,
            ExpiresAt = sources.Min(m => m.ExpiresAt)
        };
        var result = await SaveInputsAsync([new MemoryInput(text, owner.Scope, metadata, Behavior: owner.Behavior,
            MemoryType: type)], add, token, provenance);
        return result.Memories.FirstOrDefault();
    }

    private static async Task<string> CompressAsync(IReadOnlyList<Memory> sources, ObservationOptions options, int budget, CancellationToken token)
    {
        int Count(string text)
        {
            var count = options.CountTokens?.Invoke(text) ?? text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (count < 0) throw new InvalidOperationException("Token counts must be nonnegative.");
            return count;
        }
        if (options.Compressor is not null)
        {
            var output = await options.Compressor.CompressAsync(sources, budget, token);
            if (Count(output) > budget) throw new InvalidOperationException("Compressed memory exceeds the token budget.");
            return output;
        }

        // Extract whole statements only. Cutting a sentence can reverse its meaning.
        var result = string.Empty;
        foreach (var text in sources.Select(m => m.Text).SelectMany(t => t.Split('\n')).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var next = result.Length == 0 ? text : result + "\n" + text;
            if (Count(next) <= budget) result = next;
        }
        return result;
    }
}

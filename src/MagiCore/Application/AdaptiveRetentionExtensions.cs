namespace MagiCore;

/// <summary>Opt-in maintenance over a filtered set. Ordinary reads never update usage or remove records.</summary>
public static class AdaptiveRetentionExtensions
{
    public static Task<IReadOnlyList<RetentionCandidate>> PreviewRetentionAsync(this IMemoryService memory,
        MemoryFilter filter, AdaptiveRetentionOptions options, CancellationToken cancellationToken = default) =>
        RunAsync(memory, filter, options, false, cancellationToken);

    /// <summary>Recomputes the policy and performs normal history-preserving deletes. Serialize writers during maintenance.</summary>
    public static Task<IReadOnlyList<RetentionCandidate>> ApplyRetentionAsync(this IMemoryService memory,
        MemoryFilter filter, AdaptiveRetentionOptions options, CancellationToken cancellationToken = default) =>
        RunAsync(memory, filter, options, true, cancellationToken);

    private static async Task<IReadOnlyList<RetentionCandidate>> RunAsync(IMemoryService memory,
        MemoryFilter filter, AdaptiveRetentionOptions options, bool apply, CancellationToken cancellationToken)
    {
        Guard.NotNull(memory);
        Guard.NotNull(filter);
        Guard.NotNullOrWhiteSpace(filter.UserId);
        Guard.NotNull(options);
        if (options.Capacity < 0 || options.AsOf == default || !Compatibility.IsFinite(options.HalfLifeDays) || options.HalfLifeDays <= 0)
            throw new ArgumentOutOfRangeException(nameof(options));

        cancellationToken.ThrowIfCancellationRequested();
        var records = await memory.GetAllAsync(filter, cancellationToken).ConfigureAwait(false);
        var visible = records.Where(x => x.UpdatedAt <= options.AsOf && MemoryFilterEvaluator.Matches(x, filter, options.AsOf))
            .ToDictionary(x => x.Id, StringComparer.Ordinal);
        var protectedIds = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<RetentionCandidate>();
        var active = 0;
        foreach (var record in visible.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var usage = options.Usage is not null && options.Usage.TryGetValue(record.Id, out var value) ? value : new MemoryUsage();
            if (usage is null || usage.UseCount < 0 || !Compatibility.IsFinite(usage.Utility)
                || usage.Utility < 0 || usage.Utility > 1 || usage.LastUsedAt > options.AsOf)
                throw new ArgumentException("Invalid usage count, utility or last-use time.", nameof(options));
            var expired = record.ExpiresAt <= options.AsOf;
            if (!expired) active++;
            if (usage.Protected || (AgentLearningExtensions.Pending(record) && !expired))
            {
                protectedIds.Add(record.Id);
                continue;
            }

            var last = usage.LastUsedAt is { } used && used > record.UpdatedAt ? used : record.UpdatedAt;
            var age = Math.Max(0, (options.AsOf - last).TotalDays);
            var freshness = Math.Pow(0.5, age / options.HalfLifeDays);
            var frequency = usage.UseCount / (usage.UseCount + 1d);
            var score = (usage.Utility + frequency + freshness) / 3;
            candidates.Add(new RetentionCandidate(record.Id, score, expired));
        }

        // Keeping a derived record while evicting its support would silently invalidate it.
        var pending = new Queue<string>(protectedIds);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var source in visible[pending.Dequeue()].GetSources())
                if (!source.IsTrajectory && visible.ContainsKey(source.Id) && protectedIds.Add(source.Id))
                    pending.Enqueue(source.Id);
        }
        var excess = Math.Max(0, active - options.Capacity);
        var selected = candidates.Where(x => !protectedIds.Contains(x.MemoryId))
            .OrderByDescending(x => x.Expired).ThenBy(x => x.Score).ThenBy(x => x.MemoryId, StringComparer.Ordinal);
        var removed = new List<RetentionCandidate>();
        foreach (var candidate in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!candidate.Expired && excess == 0) break;
            if (apply)
            {
                var current = await memory.GetAsync(candidate.MemoryId, cancellationToken).ConfigureAwait(false);
                if (current is null || current.UpdatedAt != visible[candidate.MemoryId].UpdatedAt
                    || !MemoryFilterEvaluator.Matches(current, filter, options.AsOf)) continue;
                await memory.DeleteAsync(candidate.MemoryId, cancellationToken).ConfigureAwait(false);
            }
            removed.Add(candidate);
            if (!candidate.Expired) excess--;
        }
        return removed;
    }
}

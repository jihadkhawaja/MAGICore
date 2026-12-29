namespace MagiCore;

public sealed partial class MemoryService : IMemoryMaintenance
{
    private readonly SemaphoreSlim maintenanceLock = new(1, 1);

    private static bool IsSearchable(Memory memory, MemoryFilter? filter) =>
        memory.MemoryType is not ("agent_experience" or "agent_intention") || filter?.MemoryType == memory.MemoryType;

    private static bool SameOwner(Memory left, Memory right) =>
        left.UserId == right.UserId && left.AgentId == right.AgentId && left.RunId == right.RunId
        && left.Scope == right.Scope && left.Behavior == right.Behavior;

    private static bool MatchesTrajectory(TrajectoryRecord record, MemoryFilter? filter) =>
        filter is null || ((filter.UserId is null || record.UserId == filter.UserId)
        && (filter.AgentId is null || record.AgentId == filter.AgentId)
        && (filter.RunId is null || record.RunId == filter.RunId));

    private static bool MatchesRevision(TrajectoryRecord record, MemorySource source) => source.IsMessage
        ? record.Messages.Any(m => MemoryProvenance.MessageRevision(record, m) == source.Revision)
        : MemoryProvenance.TrajectoryRevision(record) == source.Revision;

    private static bool HasTraceAttributes(Memory memory, TrajectoryRecord trace, MemorySource source) =>
        memory.Metadata.GetValueOrDefault("session_id") == trace.SessionId
        && trace.Metadata.All(pair => pair.Key == "session_id" || (source.IsMessage && pair.Key == "role")
            || (memory.Metadata.TryGetValue(pair.Key, out var value) && pair.Value == value));

    private async Task<IReadOnlyList<SearchResult>> FilterVisibleAsync(IReadOnlyList<SearchResult> results, MemoryFilter? filter, CancellationToken cancellationToken)
    {
        var visible = new List<SearchResult>(results.Count);
        var validation = new SourceValidation(this, filter, cancellationToken);
        foreach (var item in results)
            if (IsSearchable(item.Memory, filter) && await validation.IsValidAsync(item.Memory))
                visible.Add(item);
        return visible;
    }

    // Per-read cache only. A correction, expiration or rollback must affect the next read.
    private sealed class SourceValidation(MemoryService service, MemoryFilter? filter, CancellationToken token,
        DateTimeOffset? at = null, IReadOnlyDictionary<string, Memory>? snapshot = null)
    {
        private readonly DateTimeOffset now = at ?? DateTimeOffset.UtcNow;
        private readonly Dictionary<string, Memory?> validated = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (TrajectoryRecord Trace, HashSet<string> Messages)> trajectories = new(StringComparer.Ordinal);

        public async Task<bool> IsValidAsync(Memory memory, int depth = 0)
        {
            token.ThrowIfCancellationRequested();
            if (!memory.Metadata.ContainsKey(MemoryProvenance.Key)) return true;
            if (depth >= 32) return false;
            IReadOnlyList<MemorySource> sources;
            try { sources = memory.GetSources(); }
            catch (InvalidDataException) { return false; }
            foreach (var source in sources)
            {
                if (source.IsTrajectory)
                {
                    // Trajectories have no transaction history. Historical extraction snapshots
                    // remain auditable until explicitly forgotten.
                    if (at.HasValue) continue;
                    if (!trajectories.TryGetValue(source.Id, out var cached))
                    {
                        var record = await service.trajectoryStore.GetTrajectoryAsync(source.Id, token);
                        if (record is null) return false;
                        cached = (record, record.Messages.Select(m => MemoryProvenance.MessageRevision(record, m)).ToHashSet(StringComparer.Ordinal));
                        trajectories[source.Id] = cached;
                    }
                    var trace = cached.Trace;
                    if (trace.UserId != memory.UserId || trace.AgentId != memory.AgentId
                        || trace.RunId != memory.RunId || !MatchesTrajectory(trace, filter)
                        || !HasTraceAttributes(memory, trace, source)) return false;
                    if (source.IsMessage
                        ? !cached.Messages.Contains(source.Revision)
                        : MemoryProvenance.TrajectoryRevision(trace) != source.Revision) return false;
                    continue;
                }
                if (!validated.TryGetValue(source.Id, out var parent))
                {
                    validated[source.Id] = null; // A cycle fails closed.
                    parent = snapshot is null ? await service.store.GetAsync(source.Id, token)
                        : snapshot.TryGetValue(source.Id, out var item) ? item : null;
                    if (parent is null || parent.ExpiresAt <= now || !await IsValidAsync(parent, depth + 1)) return false;
                    validated[source.Id] = parent;
                }
                if (parent is null || !SameOwner(memory, parent) || MemoryProvenance.Revision(parent) != source.Revision) return false;
                if (filter?.Metadata is not null)
                {
                    var attributes = parent.Metadata.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                    foreach (var pair in memory.Metadata)
                        if (pair.Key.StartsWith("summary_", StringComparison.Ordinal) || pair.Key == MemoryProvenance.Key)
                            attributes[pair.Key] = pair.Value;
                    if (!MemoryFilterEvaluator.MatchesExpression(attributes, filter.Metadata)) return false;
                }
            }
            return true;
        }
    }

    private async Task RebuildLinksAsync(RollbackResult result, CancellationToken token)
    {
        foreach (var id in result.AffectedMemoryIds)
        {
            await RemoveEnrichmentAsync(id, token);
            var memory = await GetAsync(id, token);
            if (memory is not null && IsSearchable(memory, null))
                await ApplyEnrichmentAsync(await PrepareEnrichmentAsync(memory.Text, token), id, token);
        }
    }
}

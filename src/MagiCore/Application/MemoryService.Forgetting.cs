using System.Text.Json;

namespace MagiCore;

public sealed partial class MemoryService
{
    public async Task<IReadOnlyList<Memory>> ExtractOnDemandAsync(string queryOrTask, MemoryFilter? filter = null, CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(queryOrTask);
        await maintenanceLock.WaitAsync(cancellationToken);
        try
        {
            var result = new List<Memory>();
            var selection = filter is null ? null : filter with { Metadata = null };
            await foreach (var trace in trajectoryStore.GetTrajectoriesAsync(selection, cancellationToken))
            {
                if (!MatchesTrajectory(trace, selection) || trace.Messages.Count == 0) continue;
                var metadata = trace.Metadata.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                metadata["session_id"] = trace.SessionId;
                var add = new MemoryAddOptions
                {
                    UserId = trace.UserId, AgentId = trace.AgentId, RunId = trace.RunId,
                    Scope = filter?.Scope ?? MemoryScope.User, Prompt = queryOrTask, Metadata = metadata,
                    Behavior = filter?.Behavior ?? MemoryBehavior.Normal
                };
                // The local extractor yields each message independently. A contextual extractor
                // can combine any messages, so its unit of evidence is the full episode.
                if (extractor is BasicMemoryExtractor)
                {
                    var messages = new Dictionary<MemoryInput, string>();
                    foreach (var message in trace.Messages)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (filter?.Metadata is not null)
                        {
                            var attributes = new Dictionary<string, string>(metadata) { ["role"] = message.Role };
                            if (!MemoryFilterEvaluator.MatchesExpression(attributes, filter.Metadata)) continue;
                        }
                        var inputs = await extractor.ExtractAsync([message], add, cancellationToken);
                        foreach (var input in inputs)
                        {
                            if (filter?.MemoryType is not null && filter.MemoryType != input.MemoryType) continue;
                            var source = new MemorySource(trace.Id, MemoryProvenance.MessageRevision(trace, message), true, true);
                            messages[input with { Scope = add.Scope, Behavior = add.Behavior }] = JsonSerializer.Serialize(new[] { source });
                        }
                    }
                    if (messages.Count > 0)
                        result.AddRange((await SaveInputsAsync(messages.Keys, add, cancellationToken, messageSources: messages)).Memories);
                }
                else
                {
                    if (filter?.Metadata is not null && !MemoryFilterEvaluator.MatchesExpression(metadata, filter.Metadata)) continue;
                    var source = new MemorySource(trace.Id, MemoryProvenance.TrajectoryRevision(trace), true);
                    var inputs = await extractor.ExtractAsync(trace.Messages, add, cancellationToken);
                    var selected = inputs.Where(item => filter?.MemoryType is null || filter.MemoryType == item.MemoryType)
                        .Select(item =>
                        {
                            var attributes = item.Metadata?.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
                                ?? new Dictionary<string, string>(StringComparer.Ordinal);
                            foreach (var pair in metadata) attributes[pair.Key] = pair.Value;
                            return item with { Scope = add.Scope, Behavior = add.Behavior, Metadata = attributes };
                        });
                    var saved = await SaveInputsAsync(selected, add, cancellationToken, JsonSerializer.Serialize(new[] { source }));
                    result.AddRange(saved.Memories);
                }
            }
            return result;
        }
        finally { maintenanceLock.Release(); }
    }

    public Task<int> ForgetAsync(string id, MemoryFilter filter, CancellationToken cancellationToken = default) =>
        ForgetCoreAsync(id, filter, false, cancellationToken);

    public Task<int> ForgetEpisodeAsync(string extractedMemoryId, MemoryFilter filter, CancellationToken cancellationToken = default) =>
        ForgetCoreAsync(extractedMemoryId, filter, true, cancellationToken);

    private async Task<int> ForgetCoreAsync(string id, MemoryFilter filter, bool wholeEpisode, CancellationToken cancellationToken)
    {
        Guard.NotNullOrWhiteSpace(id);
        Guard.NotNull(filter);
        Guard.NotNullOrWhiteSpace(filter.UserId);
        if (store is not IMemoryPurgeStore purge)
            throw new NotSupportedException("This store does not support permanent forgetting.");

        await maintenanceLock.WaitAsync(cancellationToken);
        try
        {
            var all = new List<Memory>();
            await foreach (var memory in store.GetAllAsync(new MemoryFilter(filter.UserId, IncludeExpired: true), cancellationToken))
                if (memory.UserId == filter.UserId) all.Add(memory);
            var current = all.FirstOrDefault(m => m.Id == id);
            var history = await purge.GetSnapshotsForPurgeAsync(filter.UserId, cancellationToken);
            all.AddRange(history.Where(m => m.UserId == filter.UserId));
            var target = current ?? all.Where(m => m.Id == id).OrderByDescending(m => m.UpdatedAt).FirstOrDefault();
            if (target is null || !MemoryFilterEvaluator.Matches(target, filter)) return 0;

            // Include hidden and deleted derivatives so rollback cannot recreate the claim.
            var owned = all.Where(m => SameOwner(target, m)).ToArray();
            var dependencies = owned.Select(m => (m.Id, Sources: m.GetSources())).ToArray();
            var traces = dependencies.Where(d => d.Id == id).SelectMany(d => d.Sources)
                .Where(s => s.IsTrajectory).Distinct().ToArray();
            if (wholeEpisode && (traces.Length != 1 || traces[0].IsMessage))
                throw new ArgumentException("Select a memory derived from an entire contextual episode.", nameof(id));
            if (traces.Length > 0 && trajectoryStore is not ITrajectoryPurgeStore)
                throw new NotSupportedException("The trajectory store cannot remove source material.");

            // One raw episode can be projected under different filters or by different extractors.
            // Never remove shared evidence if any projection is outside the authorized selection.
            foreach (var source in traces)
            {
                foreach (var projection in all)
                {
                    foreach (var sibling in projection.GetSources().Where(s => s.IsTrajectory && s.Id == source.Id))
                    {
                        if (sibling.IsMessage && source.IsMessage && sibling != source) continue;
                        if (sibling != source || !SameOwner(target, projection)
                            || !MemoryFilterEvaluator.Matches(projection, filter with { IncludeExpired = true }))
                            throw new InvalidOperationException("This evidence is shared across projections or scopes.");
                        if (!wholeEpisode && !source.IsMessage && projection.Id != id)
                            throw new InvalidOperationException("Shared evidence requires explicit episode forgetting.");
                    }
                }
            }
            var ids = new HashSet<string>(StringComparer.Ordinal) { id };
            bool changed;
            do
            {
                changed = false;
                foreach (var item in dependencies)
                    if (!ids.Contains(item.Id) && item.Sources.Any(s => s.IsTrajectory ? traces.Contains(s) : ids.Contains(s.Id)))
                        changed |= ids.Add(item.Id);
            } while (changed);

            var owner = new MemoryFilter(target.UserId, target.AgentId, target.RunId, target.Scope);
            foreach (var source in traces)
            {
                var trace = await trajectoryStore.GetTrajectoryAsync(source.Id, cancellationToken);
                if (trace is not null && (trace.UserId != target.UserId || trace.AgentId != target.AgentId
                    || trace.RunId != target.RunId || !MatchesRevision(trace, source)
                    || !HasTraceAttributes(target, trace, source)))
                    throw new InvalidOperationException("Source trajectory does not match the requested scope.");
                if (!wholeEpisode && !source.IsMessage && trace?.Messages.Count > 1)
                    throw new InvalidOperationException("Contextual extraction requires explicit episode forgetting.");
            }

            foreach (var source in traces)
                await ((ITrajectoryPurgeStore)trajectoryStore).PurgeSourceAsync(source, owner, cancellationToken);
            foreach (var affected in ids)
            {
                await RemoveEnrichmentAsync(affected, cancellationToken);
                await RemoveVectorAsync(affected, cancellationToken);
            }
            await purge.PurgeAsync(ids, cancellationToken);
            return ids.Count;
        }
        finally { maintenanceLock.Release(); }
    }
}

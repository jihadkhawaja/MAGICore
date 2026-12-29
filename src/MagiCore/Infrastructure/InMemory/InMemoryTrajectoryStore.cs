using System.Collections.Concurrent;

namespace MagiCore;

public sealed class InMemoryTrajectoryStore : ITrajectoryStore, ITrajectoryPurgeStore
{
    private readonly ConcurrentDictionary<string, TrajectoryRecord> trajectories = new(StringComparer.Ordinal);
    private readonly object sync = new();

    Task ITrajectoryPurgeStore.PurgeSourceAsync(MemorySource source, MemoryFilter owner, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!trajectories.TryGetValue(source.Id, out var trace)) return Task.CompletedTask;
            if (trace.UserId != owner.UserId || trace.AgentId != owner.AgentId || trace.RunId != owner.RunId
                || (owner.Metadata is not null && !MemoryFilterEvaluator.MatchesExpression(trace.Metadata, owner.Metadata)))
                throw new InvalidOperationException("Trajectory owner changed.");
            if (source.IsMessage)
            {
                var kept = trace.Messages.Where(m => MemoryProvenance.MessageRevision(trace, m) != source.Revision).ToArray();
                if (kept.Length == 0) trajectories.TryRemove(source.Id, out _);
                else trajectories[source.Id] = trace with { Messages = kept };
            }
            else if (MemoryProvenance.TrajectoryRevision(trace) == source.Revision)
                trajectories.TryRemove(source.Id, out _);
            else
                throw new InvalidOperationException("Trajectory revision changed.");
        }
        return Task.CompletedTask;
    }

    public Task AppendTrajectoryAsync(TrajectoryRecord record, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (trajectories.TryGetValue(record.Id, out var existing) && (existing.UserId != record.UserId
                || existing.AgentId != record.AgentId || existing.RunId != record.RunId))
                throw new InvalidOperationException("Trajectory ID belongs to another scope.");
            trajectories[record.Id] = record;
        }
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<TrajectoryRecord> GetTrajectoriesAsync(
        MemoryFilter? filter = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = trajectories.Values.OrderBy(t => t.CreatedAt).ToArray();
        foreach (var item in list)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (filter is not null)
            {
                if (filter.UserId is not null && !string.Equals(item.UserId, filter.UserId, StringComparison.Ordinal)) continue;
                if (filter.AgentId is not null && !string.Equals(item.AgentId, filter.AgentId, StringComparison.Ordinal)) continue;
                if (filter.RunId is not null && !string.Equals(item.RunId, filter.RunId, StringComparison.Ordinal)) continue;
                if (filter.Metadata is not null && !MemoryFilterEvaluator.MatchesExpression(item.Metadata, filter.Metadata)) continue;
            }
            yield return item;
        }
    }

    public Task<TrajectoryRecord?> GetTrajectoryAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        trajectories.TryGetValue(id, out var record);
        return Task.FromResult<TrajectoryRecord?>(record);
    }

    public Task ResetAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            trajectories.Clear();
        }
        return Task.CompletedTask;
    }
}

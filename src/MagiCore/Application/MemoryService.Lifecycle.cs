namespace MagiCore;

public sealed partial class MemoryService : IMemoryService
{
    public async Task<Memory?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        var memory = await store.GetAsync(id, cancellationToken);
        return memory is not null && await new SourceValidation(this, null, cancellationToken).IsValidAsync(memory) ? memory : null;
    }

    public Task<IReadOnlyList<MemoryHistoryEntry>> GetHistoryAsync(string id, CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(id);
        return store.GetHistoryAsync(id, cancellationToken);
    }

    public async Task<IReadOnlyList<Memory>> GetAllAsync(MemoryFilter? filter = null, CancellationToken cancellationToken = default)
    {
        var result = new List<Memory>();
        var validation = new SourceValidation(this, filter, cancellationToken);
        await foreach (var memory in store.GetAllAsync(filter, cancellationToken))
            if (await validation.IsValidAsync(memory)) result.Add(memory);
        return result;
    }

    public async Task<IReadOnlyList<Memory>> GetAllAtAsync(DateTimeOffset pointInTime, MemoryFilter? filter = null, CancellationToken cancellationToken = default)
    {
        if (store is not ITemporalMemoryStore temporalStore)
            throw new NotSupportedException($"The configured memory store '{store.GetType().Name}' does not support point-in-time reads.");
        var records = await temporalStore.GetAllAtAsync(pointInTime, filter, cancellationToken);
        if (!records.Any(m => m.Metadata.ContainsKey(MemoryProvenance.Key))) return records;
        var scope = new MemoryFilter(filter?.UserId, filter?.AgentId, filter?.RunId, filter?.Scope);
        var snapshot = await temporalStore.GetAllAtAsync(pointInTime, scope, cancellationToken);
        var validation = new SourceValidation(this, filter, cancellationToken, pointInTime, snapshot.ToDictionary(m => m.Id));
        var visible = new List<Memory>();
        foreach (var memory in records)
            if (await validation.IsValidAsync(memory)) visible.Add(memory);
        return visible;
    }

    public async Task<MemoryPage> GetPageAsync(MemoryPageOptions pageOptions, MemoryFilter? filter = null, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(pageOptions);
        if (pageOptions.Offset < 0) throw new ArgumentOutOfRangeException(nameof(pageOptions));
        if (pageOptions.Limit < 0) throw new ArgumentOutOfRangeException(nameof(pageOptions));
        var memories = await GetAllAsync(filter, cancellationToken);
        return new MemoryPage(memories.Skip(pageOptions.Offset).Take(pageOptions.Limit).ToArray(), memories.Count, pageOptions.Offset, pageOptions.Limit);
    }

    public async Task<int> ForgetStaleAsync(TimeSpan retentionWindow, MemoryFilter? filter = null, CancellationToken cancellationToken = default)
    {
        if (retentionWindow < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retentionWindow));
        var cutoff = DateTimeOffset.UtcNow - retentionWindow;
        var stale = (await GetAllAsync(filter is null ? new MemoryFilter(IncludeExpired: true) : filter with { IncludeExpired = true }, cancellationToken))
            .Where(memory => memory.UpdatedAt < cutoff || memory.CreatedAt < cutoff || (memory.ExpiresAt.HasValue && memory.ExpiresAt.Value < DateTimeOffset.UtcNow))
            .ToArray();
        foreach (var memory in stale) await DeleteAsync(memory.Id, cancellationToken);
        return stale.Length;
    }

    public async Task<RollbackResult> RollbackAsync(DateTimeOffset pointInTime, MemoryFilter? filter = null, CancellationToken cancellationToken = default)
    {
        var result = await store.RollbackAsync(pointInTime, filter, cancellationToken);
        await indexLock.WaitAsync(cancellationToken);
        try
        {
            vectors.Clear();
        }
        finally
        {
            indexLock.Release();
        }
        await RebuildLinksAsync(result, cancellationToken);
        return result;
    }

    public async Task<RollbackResult> RollbackToHistoryAsync(string historyEntryId, CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(historyEntryId);
        var result = await store.RollbackToHistoryAsync(historyEntryId, cancellationToken);
        await indexLock.WaitAsync(cancellationToken);
        try
        {
            vectors.Clear();
        }
        finally
        {
            indexLock.Release();
        }
        await RebuildLinksAsync(result, cancellationToken);
        return result;
    }

    public async Task<TrajectoryRecord> AppendTrajectoryAsync(TrajectoryRecord record, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(record);
        await trajectoryStore.AppendTrajectoryAsync(record, cancellationToken);
        return record;
    }

    public async Task<Memory> UpdateAsync(string id, MemoryUpdate update, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(update);
        if (update.Text is not null) Guard.NotNullOrWhiteSpace(update.Text);
        var (existing, storedVector) = update.Text is null && store is IMemoryEmbeddingReader reader
            ? await reader.GetWithEmbeddingAsync(id, cancellationToken)
            : (await store.GetAsync(id, cancellationToken), null);
        if (existing is null) throw new KeyNotFoundException($"Memory '{id}' was not found.");
        if (update.Metadata?.ContainsKey(MemoryProvenance.Key) == true
            && (!existing.Metadata.TryGetValue(MemoryProvenance.Key, out var original) || update.Metadata[MemoryProvenance.Key] != original))
            throw new ArgumentException("Provenance is managed by the service.", nameof(update));
        var updatedMetadata = CreateUpdatedMetadata(existing, update);
        var updated = existing with
        {
            Text = update.Text ?? existing.Text,
            Metadata = updatedMetadata,
            ExpiresAt = update.UpdateExpiration ? update.ExpiresAt : existing.ExpiresAt,
            Hash = update.Text is null ? existing.Hash : ComputeHash(update.Text),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var updatedVector = storedVector ?? await embeddings.GenerateVectorCoreAsync(updated.Text, cancellationToken);
        var enrichment = update.Text is null || !IsSearchable(updated, null) ? null : await PrepareEnrichmentAsync(updated.Text, cancellationToken);
        var history = CreateHistoryEntry(updated, MemoryHistoryEvent.Update, existing.Text, updated.Text, embedding: updatedVector);

        await store.SaveBatchAsync([new MemoryWriteRecord(updated, updatedVector, history!)], cancellationToken);

        await indexLock.WaitAsync(cancellationToken);
        try { vectors[id] = updatedVector.ToArray(); }
        finally { indexLock.Release(); }

        if (enrichment is not null)
        {
            await ApplyEnrichmentAsync(enrichment, id, cancellationToken);
        }
        return updated;
    }

    public Task<Memory> UpdateAsync(string id, string text, IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default) =>
        UpdateAsync(id, new MemoryUpdate { Text = text, Metadata = metadata }, cancellationToken);

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        var existing = await store.GetAsync(id, cancellationToken);
        if (existing is not null) await RemoveEnrichmentAsync(id, cancellationToken);
        var history = existing is null ? null : CreateHistoryEntry(existing, MemoryHistoryEvent.Delete, existing.Text, null, DateTimeOffset.UtcNow, true);

        await store.DeleteAsync(id, history, cancellationToken);

        await indexLock.WaitAsync(cancellationToken);
        try { vectors.Remove(id); }
        finally { indexLock.Release(); }
    }

    public async Task<int> DeleteAllAsync(MemoryFilter? filter = null, CancellationToken cancellationToken = default)
    {
        var memories = new List<Memory>();
        await foreach (var item in store.GetAllAsync(filter, cancellationToken)) memories.Add(item);
        foreach (var memory in memories) await RemoveEnrichmentAsync(memory.Id, cancellationToken);

        var records = memories.Select(memory => new MemoryDeleteRecord(memory, CreateHistoryEntry(memory, MemoryHistoryEvent.Delete, memory.Text, null, DateTimeOffset.UtcNow, true)!)).ToArray();
        var deleted = await store.DeleteAllAsync(filter, records, cancellationToken);
        foreach (var memory in memories) await RemoveVectorAsync(memory.Id, cancellationToken);
        return deleted;
    }

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await store.ResetAsync(cancellationToken);
        await trajectoryStore.ResetAsync(cancellationToken);
        await indexLock.WaitAsync(cancellationToken);
        try { vectors.Clear(); }
        finally { indexLock.Release(); }
        await entityStore.ResetAsync(cancellationToken);
        if (graphStore is not null) await graphStore.ResetAsync(cancellationToken);
    }

    private static IReadOnlyDictionary<string, string> CreateUpdatedMetadata(Memory existing, MemoryUpdate update)
    {
        var metadata = (update.Metadata ?? existing.Metadata).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (existing.Metadata.ContainsKey(MemoryProvenance.Key))
        {
            // Keep derived attributes bound to the source selection, even on metadata replacement.
            if (metadata.Any(pair => !existing.Metadata.TryGetValue(pair.Key, out var value) || value != pair.Value))
                throw new ArgumentException("Change the source metadata and regenerate the derived record.", nameof(update));
            foreach (var pair in existing.Metadata) metadata[pair.Key] = pair.Value;
        }
        if (update.UpdateReferenceTime)
        {
            if (update.ReferenceTime.HasValue) AddReferenceTime(metadata, update.ReferenceTime);
            else metadata.Remove(TemporalMemoryMetadata.ReferenceTimeKey);
        }
        else if (!metadata.ContainsKey(TemporalMemoryMetadata.ReferenceTimeKey)
            && existing.Metadata.TryGetValue(TemporalMemoryMetadata.ReferenceTimeKey, out var referenceTime))
        {
            metadata[TemporalMemoryMetadata.ReferenceTimeKey] = referenceTime;
        }
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(metadata);
    }

    private static MemoryHistoryEntry? CreateHistoryEntry(Memory memory, MemoryHistoryEvent eventType, string? oldMemory, string? newMemory, DateTimeOffset? updatedAt = null, bool isDeleted = false, IReadOnlyList<float>? embedding = null)
    {
        return new MemoryHistoryEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            MemoryId = memory.Id,
            Event = eventType,
            Snapshot = memory,
            Embedding = embedding,
            OldMemory = oldMemory,
            NewMemory = newMemory,
            CreatedAt = memory.CreatedAt,
            UpdatedAt = updatedAt ?? memory.UpdatedAt,
            IsDeleted = isDeleted,
            ActorId = memory.Metadata.TryGetValue("actor_id", out var actorId) ? actorId : null,
            Role = memory.Metadata.TryGetValue("role", out var role) ? role : null
        };
    }

    private async Task RemoveVectorAsync(string memoryId, CancellationToken cancellationToken)
    {
        await indexLock.WaitAsync(cancellationToken);
        try { vectors.Remove(memoryId); }
        finally { indexLock.Release(); }
    }
}

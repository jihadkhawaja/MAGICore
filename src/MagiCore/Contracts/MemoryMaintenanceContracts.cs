namespace MagiCore;

public interface IMemoryCompressor
{
    Task<string> CompressAsync(IReadOnlyList<Memory> sources, int maxTokens, CancellationToken cancellationToken = default);
}

/// <summary>Optional capability. Forgetting permanently removes records and their history.</summary>
public interface IMemoryMaintenance
{
    Task<int> ForgetAsync(string id, MemoryFilter filter, CancellationToken cancellationToken = default);
    Task<int> ForgetEpisodeAsync(string extractedMemoryId, MemoryFilter filter, CancellationToken cancellationToken = default);
    Task<ObservationResult> ObserveAsync(MemoryFilter filter, ObservationOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>Implementations must enumerate even deleted snapshots and purge history as well as active records.</summary>
public interface IMemoryPurgeStore
{
    Task<IReadOnlyList<Memory>> GetSnapshotsForPurgeAsync(string userId, CancellationToken cancellationToken);
    Task PurgeAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken);
}

/// <summary>Remove only matching message revisions, or an entire matching trajectory revision.</summary>
public interface ITrajectoryPurgeStore
{
    Task PurgeSourceAsync(MemorySource source, MemoryFilter owner, CancellationToken cancellationToken);
}

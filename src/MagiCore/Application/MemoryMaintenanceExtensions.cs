namespace MagiCore;

public static class MemoryMaintenanceExtensions
{
    public static Task<int> ForgetAsync(this IMemoryService service, string id, MemoryFilter filter, CancellationToken cancellationToken = default) =>
        GetMaintenance(service).ForgetAsync(id, filter, cancellationToken);

    public static Task<int> ForgetEpisodeAsync(this IMemoryService service, string extractedMemoryId, MemoryFilter filter, CancellationToken cancellationToken = default) =>
        GetMaintenance(service).ForgetEpisodeAsync(extractedMemoryId, filter, cancellationToken);

    public static Task<ObservationResult> ObserveAsync(this IMemoryService service, MemoryFilter filter, ObservationOptions? options = null, CancellationToken cancellationToken = default) =>
        GetMaintenance(service).ObserveAsync(filter, options, cancellationToken);

    private static IMemoryMaintenance GetMaintenance(IMemoryService service) => service as IMemoryMaintenance
        ?? throw new NotSupportedException("This service does not implement IMemoryMaintenance.");
}

using System.Text.Json;

namespace MagiCore;

/// <summary>A dependency on an exact revision of a memory or trajectory.</summary>
public sealed record MemorySource(string Id, string Revision, bool IsTrajectory = false, bool IsMessage = false);

public static class MemoryProvenance
{
    internal const string Key = "magicore.sources.v1";

    public static IReadOnlyList<MemorySource> GetSources(this Memory memory)
    {
        Guard.NotNull(memory);
        if (!memory.Metadata.TryGetValue(Key, out var json)) return [];
        try
        {
            var sources = JsonSerializer.Deserialize<MemorySource[]>(json);
            if (sources is { Length: > 0 } && sources.All(s => s is not null &&
                !string.IsNullOrEmpty(s.Id) && !string.IsNullOrEmpty(s.Revision))) return sources;
        }
        catch (JsonException) { }
        throw new InvalidDataException("Invalid memory provenance.");
    }

    internal static string Revision(Memory memory) =>
        memory.UpdatedAt.UtcDateTime.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + memory.Hash;

    internal static string MessageRevision(TrajectoryRecord trace, Message message) =>
        Compatibility.Sha256Hex(JsonSerializer.Serialize(new
        {
            trace.SessionId,
            Metadata = trace.Metadata.OrderBy(p => p.Key, StringComparer.Ordinal),
            Message = message
        }));

    internal static string TrajectoryRevision(TrajectoryRecord record) =>
        Compatibility.Sha256Hex(JsonSerializer.Serialize(record.Messages.Select(m => MessageRevision(record, m))));
}

/// <summary>Budgets are measured by CountTokens, or whitespace-separated words by default.</summary>
public sealed record ObservationOptions
{
    public int MaxItems { get; init; } = 100;
    public int ObservationTokens { get; init; } = 128;
    public int ReflectionTokens { get; init; } = 256;
    public Func<string, int>? CountTokens { get; init; }
    public IMemoryCompressor? Compressor { get; init; }
}

public sealed record ObservationResult(IReadOnlyList<Memory> Observations, IReadOnlyList<Memory> Reflections);

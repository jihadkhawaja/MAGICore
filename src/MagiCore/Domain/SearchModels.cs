namespace MagiCore;

public sealed record MemoryPageOptions
{
    public int Offset { get; init; }
    public int Limit { get; init; } = 20;
}

public sealed record MemoryPage(IReadOnlyList<Memory> Results, int Total, int Offset, int Limit);

public sealed record MemoryTimeRange(DateTimeOffset? Start = null, DateTimeOffset? End = null);

public sealed record TemporalQueryInterpretation(
    MemoryTimeRange Range,
    double Confidence,
    string? MatchedText = null);

public static class TemporalMemoryMetadata
{
    public const string ReferenceTimeKey = "magicore.reference_time";
}

/// <summary>Optional expansion of current hybrid text searches across eligible memories.</summary>
public sealed record AdaptiveSearchOptions
{
    /// <summary>Maximum relation distance from a named query endpoint. Zero disables graph traversal.</summary>
    public int MaxHops { get; init; } = 2;

    /// <summary>Follow-up rounds through shared named entities, even without a graph. Zero disables them.</summary>
    public int MaxExpansionRounds { get; init; } = 1;

    /// <summary>Upper bound on candidates from each channel and on the fused ranking pool.</summary>
    public int MaxCandidates { get; init; } = 128;
}

public sealed record MemorySearchOptions
{
    public AdaptiveSearchOptions? Adaptive { get; init; }
    public MemoryFilter? Filter { get; init; }
    public int TopK { get; init; } = 20;
    public double Threshold { get; init; } = 0.1;
    public bool Rerank { get; init; }
    public bool Explain { get; init; }
    public bool Hybrid { get; init; } = true;
    public MemoryBehavior? Behavior { get; init; }
    public bool IncludeNonFactual { get; init; }
    public double RecencyBias { get; init; }
    public TimeSpan? FreshnessWindow { get; init; }
    public MemoryTimeRange? TimeRange { get; init; }
    public bool EnableTemporalSearch { get; init; }
    public DateTimeOffset? ReferenceTime { get; init; }
    public double MinimumTemporalConfidence { get; init; } = 0.8;
    public bool IncludeUndatedMemories { get; init; } = true;
}

public sealed record SearchScoreDetails(
    double Semantic,
    double Keyword = 0,
    double Entity = 0,
    double? Reranker = null,
    double Raw = 0,
    double MaxPossible = 1,
    double Threshold = 0)
{
    /// <summary>Shortest eligible graph path in adaptive search, or zero without a path.</summary>
    public int GraphHops { get; init; }

    /// <summary>First round that discovered this memory through shared entities.</summary>
    public int ExpansionRound { get; init; }

    /// <summary>Independent lexical or link evidence used as a lower bound on the hybrid score.</summary>
    public double EvidenceFloor { get; init; }
}

public sealed record SearchResult(Memory Memory, double Score, SearchScoreDetails? ScoreDetails = null);

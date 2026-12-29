namespace MagiCore;

/// <summary>One observed procedure outcome. Reuse AttemptId for retries of the same report.</summary>
public sealed record AgentExperience(
    string AttemptId, string Task, string Procedure, bool Succeeded, string Feedback,
    DateTimeOffset CompletedAt, double? Cost = null, string? Context = null, string? Supersedes = null);

/// <summary>Advisory guidance computed from currently visible attempts. Warnings contain failure feedback.</summary>
public sealed record ProcedureGuidance(
    string Procedure, int Attempts, int Successes, double? MeanCost, bool Recommended,
    string? LastSuccessFeedback, IReadOnlyList<string> Warnings, IReadOnlyList<string> MemoryIds)
{
    public double SuccessRate => Attempts == 0 ? 0 : (double)Successes / Attempts;
}

public enum IntentionStatus { Pending, Completed, Cancelled }

/// <summary>A reminder. When both constraints are supplied, the cue must occur at or after DueAt.</summary>
public sealed record AgentIntention(string Text, DateTimeOffset? DueAt = null, string? Cue = null);

public sealed record DueIntention(string MemoryId, AgentIntention Intention);

/// <summary>Host-provided usage for a single memory. Utility is between zero and one.</summary>
public sealed record MemoryUsage(int UseCount = 0, double Utility = 0, DateTimeOffset? LastUsedAt = null, bool Protected = false);

/// <summary>Bound the number of active records in one filtered population, including protected records.</summary>
public sealed record AdaptiveRetentionOptions(
    int Capacity, DateTimeOffset AsOf, IReadOnlyDictionary<string, MemoryUsage>? Usage = null,
    double HalfLifeDays = 30);

/// <summary>A proposed removal or a completed removal when retention was applied.</summary>
public sealed record RetentionCandidate(string MemoryId, double Score, bool Expired);

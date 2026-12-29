using System.Runtime.CompilerServices;
using System.Text.Json;

namespace MagiCore;

/// <summary>Scoped, deterministic procedure guidance and prospective memory. No action is executed.</summary>
public static class AgentLearningExtensions
{
    internal const string ExperienceType = "agent_experience";
    internal const string IntentionType = "agent_intention";
    private const string ExperienceKey = "magicore.experience.v1";
    private const string IntentionKey = "magicore.intention.v1";
    private const string StatusKey = "magicore.intention.status";
    private static readonly ConditionalWeakTable<IMemoryService, SemaphoreSlim> Transitions = new();

    public static Task<AddResult> RecordExperienceAsync(this IMemoryService memory, AgentExperience experience,
        MemoryAddOptions options, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(experience);
        if (!Valid(experience)) throw new ArgumentException("Invalid attempt, feedback, cost or supersession.", nameof(experience));
        var scope = ForWrite(memory, options, ExperienceType, ExperienceKey, experience);
        return memory.AddAsync(Describe(experience), scope with { ReferenceTime = experience.CompletedAt }, cancellationToken);
    }

    /// <summary>Ranks procedures for an exact task and context. The most recent outcome and a majority must be successful.</summary>
    public static async Task<IReadOnlyList<ProcedureGuidance>> RecallProceduresAsync(this IMemoryService memory,
        string task, MemoryFilter filter, string? context = null, int topK = 10, CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(task);
        if (topK < 0) throw new ArgumentOutOfRangeException(nameof(topK));
        var scope = ForRead(memory, filter, ExperienceType);
        cancellationToken.ThrowIfCancellationRequested();
        if (topK == 0) return [];
        var attempts = new List<(string Id, AgentExperience Report)>();
        foreach (var item in await memory.GetAllAsync(scope, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MemoryFilterEvaluator.Matches(item, scope) && Read<AgentExperience>(item, ExperienceKey) is { } report && Valid(report)
                && report.Task == task && report.Context == context && item.Text == Describe(report))
                attempts.Add((item.Id, report));
        }

        // Do not turn retries into extra votes or choose between contradictory reports for one attempt.
        var unique = attempts.GroupBy(x => x.Report.AttemptId, StringComparer.Ordinal)
            .Where(group => group.All(x => x.Report == group.First().Report))
            .Select(group => group.OrderBy(x => x.Id, StringComparer.Ordinal).First())
            .OrderByDescending(x => x.Report.CompletedAt).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
        var superseded = unique.Where(x => x.Report.Succeeded && x.Report.Supersedes is not null)
            .Select(x => x.Report.Supersedes!).ToHashSet(StringComparer.Ordinal);
        var guidance = new List<ProcedureGuidance>();
        foreach (var procedure in unique.GroupBy(x => x.Report.Procedure, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reports = procedure.Select(x => x.Report).ToArray();
            var successes = reports.Count(x => x.Succeeded);
            var latestSuccess = reports.Where(x => x.CompletedAt == reports[0].CompletedAt).All(x => x.Succeeded);
            guidance.Add(new ProcedureGuidance(procedure.Key, reports.Length, successes,
                reports.Average(x => x.Cost),
                latestSuccess && successes > reports.Length / 2 && !superseded.Contains(procedure.Key),
                reports.FirstOrDefault(x => x.Succeeded)?.Feedback,
                reports.Where(x => !x.Succeeded).Select(x => x.Feedback).Distinct(StringComparer.Ordinal).ToArray(),
                procedure.Select(x => x.Id).ToArray()));
        }
        return guidance.OrderByDescending(x => x.Recommended).ThenByDescending(x => x.SuccessRate)
            .ThenByDescending(x => x.Successes).ThenBy(x => x.MeanCost ?? double.MaxValue)
            .ThenBy(x => x.Procedure, StringComparer.Ordinal).Take(topK).ToArray();
    }

    public static Task<AddResult> RememberIntentionAsync(this IMemoryService memory, AgentIntention intention,
        MemoryAddOptions options, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(intention);
        if (!Valid(intention)) throw new ArgumentException("Provide text and a due time or a nonblank cue.", nameof(intention));
        var scope = ForWrite(memory, options, IntentionType, IntentionKey, intention);
        if (intention.DueAt >= scope.ExpiresAt) throw new ArgumentException("An intention must be due before it expires.", nameof(intention));
        return memory.AddAsync(intention.Text, scope, cancellationToken);
    }

    /// <summary>Poll pending reminders at an explicit time. Polling does not acknowledge or execute them.</summary>
    public static async Task<IReadOnlyList<DueIntention>> GetDueIntentionsAsync(this IMemoryService memory,
        MemoryFilter filter, DateTimeOffset at, string? cue = null, CancellationToken cancellationToken = default)
    {
        var scope = ForRead(memory, filter, IntentionType);
        var due = new List<DueIntention>();
        foreach (var item in await memory.GetAllAsync(scope, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!MemoryFilterEvaluator.Matches(item, scope) || item.ExpiresAt <= at || !Pending(item)
                || Read<AgentIntention>(item, IntentionKey) is not { } intention
                || !Valid(intention) || item.Text != intention.Text.Trim() || intention.DueAt > at
                || (intention.Cue is not null && intention.Cue != cue)) continue;
            due.Add(new DueIntention(item.Id, intention));
        }
        return due.OrderBy(x => x.Intention.DueAt).ThenBy(x => x.MemoryId, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Returns true only for a pending reminder changed to a terminal state in this scope.</summary>
    public static async Task<bool> ResolveIntentionAsync(this IMemoryService memory, string memoryId,
        MemoryFilter filter, IntentionStatus status, CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(memoryId);
        if (status is not (IntentionStatus.Completed or IntentionStatus.Cancelled)) throw new ArgumentOutOfRangeException(nameof(status));
        var scope = ForRead(memory, filter, IntentionType);
        var gate = Transitions.GetValue(memory, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var item = await memory.GetAsync(memoryId, cancellationToken).ConfigureAwait(false);
            if (item is null || !MemoryFilterEvaluator.Matches(item, scope) || !Pending(item)) return false;
            var metadata = item.Metadata.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
            metadata[StatusKey] = status.ToString();
            await memory.UpdateAsync(memoryId, new MemoryUpdate { Metadata = metadata }, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { gate.Release(); }
    }

    internal static bool Pending(Memory item) => item.MemoryType == IntentionType
        && item.Metadata.TryGetValue(StatusKey, out var status) && status == nameof(IntentionStatus.Pending);

    private static bool Valid(AgentIntention item) => !string.IsNullOrWhiteSpace(item.Text)
        && (item.Cue is null ? item.DueAt.HasValue : !string.IsNullOrWhiteSpace(item.Cue));

    private static bool Valid(AgentExperience item) => !string.IsNullOrWhiteSpace(item.AttemptId)
        && !string.IsNullOrWhiteSpace(item.Task) && !string.IsNullOrWhiteSpace(item.Procedure)
        && !string.IsNullOrWhiteSpace(item.Feedback) && item.CompletedAt != default
        && (item.Cost is null || (Compatibility.IsFinite(item.Cost.Value) && item.Cost >= 0))
        && (item.Supersedes is null || (!string.IsNullOrWhiteSpace(item.Supersedes) && item.Supersedes != item.Procedure));

    private static string Describe(AgentExperience item) =>
        $"{item.Task}: {item.Procedure} {(item.Succeeded ? "succeeded" : "failed")}. {item.Feedback}".Trim();

    private static T? Read<T>(Memory item, string key) where T : class
    {
        if (!item.Metadata.TryGetValue(key, out var json) || string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return null; }
    }

    private static MemoryFilter ForRead(IMemoryService memory, MemoryFilter filter, string type)
    {
        Guard.NotNull(memory);
        Guard.NotNull(filter);
        Guard.NotNullOrWhiteSpace(filter.UserId);
        Guard.NotNullOrWhiteSpace(filter.AgentId);
        if ((filter.MemoryType is not null && filter.MemoryType != type) || filter.Behavior is not (null or MemoryBehavior.Normal))
            throw new ArgumentException("Incompatible memory type or behavior.", nameof(filter));
        return filter with { MemoryType = type, Behavior = MemoryBehavior.Normal, IncludeExpired = false };
    }

    private static MemoryAddOptions ForWrite<T>(IMemoryService memory, MemoryAddOptions options, string type, string key, T value)
    {
        Guard.NotNull(memory);
        Guard.NotNull(options);
        Guard.NotNullOrWhiteSpace(options.UserId);
        Guard.NotNullOrWhiteSpace(options.AgentId);
        if ((options.MemoryType is not null && options.MemoryType != type) || options.Behavior != MemoryBehavior.Normal)
            throw new ArgumentException("Incompatible memory type or behavior.", nameof(options));
        var metadata = options.Metadata?.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        metadata[key] = JsonSerializer.Serialize(value);
        if (type == IntentionType) metadata[StatusKey] = nameof(IntentionStatus.Pending);
        return options with { MemoryType = type, Metadata = metadata, Infer = false, Deduplicate = false };
    }
}

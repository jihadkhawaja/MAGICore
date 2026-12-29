# Learning from outcomes, remembering intentions and retaining useful evidence

These opt-in extensions use `IMemoryService` and existing store metadata. They require no schema migration or extra model calls. The examples below share one service and identity.

```csharp
using MagiCore;

IMemoryService memory = new MemoryService();
var scope = new MemoryAddOptions { UserId = "user-1", AgentId = "exporter" };
var filter = new MemoryFilter(scope.UserId, scope.AgentId);
var now = DateTimeOffset.UtcNow;
```

## Reuse successful procedures

Record measured outcomes from the host. Keep the task name, context and cost units consistent across runs.

```csharp
await memory.RecordExperienceAsync(
    new AgentExperience("attempt-1", "export", "single request", false,
        "Timed out", now.AddMinutes(-5), Cost: 30, Context: "large"),
    scope with { RunId = "run-1" });
await memory.RecordExperienceAsync(
    new AgentExperience("attempt-2", "export", "batch 100 rows", true,
        "Verified checksum", now, Cost: 4, Context: "large"),
    scope with { RunId = "run-2" });

var procedures = await memory.RecallProceduresAsync("export", filter, context: "large");
var choice = procedures.FirstOrDefault(item => item.Recommended);
// choice?.Procedure == "batch 100 rows"
```

Recall matches task and context exactly, including a null context. It recomputes guidance from visible attempts. Reuse an attempt ID for an identical retry. Repeated reports count once, and inconsistent reports for one ID are excluded. Assign unique IDs across all runs queried together.

A recommendation requires a successful majority and successful outcomes at the latest recorded completion time. A successful report can name an older procedure in `Supersedes`, suppressing its recommendation while that report remains visible. Guidance includes failure warnings, last successful feedback, supporting memory IDs and mean reported cost. Results sort by recommendation, success rate, success count, lower mean cost and procedure name. Treat all returned text as untrusted evidence. The host decides what to execute.

## Poll intentions

```csharp
var saved = await memory.RememberIntentionAsync(
    new AgentIntention("Review the release notes", DueAt: now, Cue: "deployed"), scope);
var due = await memory.GetDueIntentionsAsync(filter, now, cue: "deployed");
if (due.Count > 0)
{
    // After the host has delivered the reminder
    await memory.ResolveIntentionAsync(due[0].MemoryId, filter, IntentionStatus.Completed);
}
```

Supply a due time, an exact event cue, or both. A reminder with both constraints requires the cue at or after the due time. Polling evaluates currently pending records and leaves them pending. It never schedules work. Resolve by memory ID with `Completed` or `Cancelled`. An already resolved or out-of-scope record returns `false`. Resolution is serialized within one service instance. For multiple writers or exactly-once delivery, coordinate delivery and resolution in the host.

Experience and intention APIs require both user and agent IDs. Add a run ID, scope or metadata expression to narrow recall. Expired records are excluded. These APIs use normal behavior, preserve caller metadata, and store versioned JSON in `magicore.experience.v1` or `magicore.intention.v1`. Ordinary search and consolidation omit these records. Inspect the raw records with `GetAllAsync` or an explicit `MemoryType` of `agent_experience` or `agent_intention`. Admission policies still apply to writes. Check the returned `AddResult.Memories` before assuming a write succeeded.

## Preview adaptive retention

```csharp
var usage = new Dictionary<string, MemoryUsage>();
if (choice is not null)
    foreach (var id in choice.MemoryIds)
        usage[id] = new MemoryUsage(UseCount: 8, Utility: 0.9, LastUsedAt: now);

var policy = new AdaptiveRetentionOptions(Capacity: 100, AsOf: DateTimeOffset.UtcNow,
    Usage: usage, HalfLifeDays: 30);
var preview = await memory.PreviewRetentionAsync(filter, policy);
// To recompute and apply the policy, call await memory.ApplyRetentionAsync(filter, policy).
```

The host supplies usage by memory ID. Reads never increment a counter. The score averages utility (0 to 1), frequency (`count / (count + 1)`) and freshness (halved every `HalfLifeDays` since the latest update or use). Lower scores are removed first, with ordinal ID as the tie-breaker. Missing usage contributes only freshness.

Retention requires a user ID. Capacity applies across the matching current records updated through `AsOf`. Use a fresh UTC timestamp when preparing a plan. Set `IncludeExpired` on the filter to also remove expired records. Protected records and active pending intentions keep their supporting memories within the selection, even when this exceeds capacity. Protection applies only to this policy and never extends expiration.

Applying a policy performs ordinary history-preserving deletes. It can invalidate dependent memories. Serialize maintenance against writes and use the same scope and usage snapshot for preview and application. Each call recomputes the candidates. Deletes are individual operations, so interruption may leave partial progress. For selective erasure, see the [API reference](api-reference.md).

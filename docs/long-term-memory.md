# Correcting, summarizing and forgetting memories

Use `MemoryService` or an `IMemoryService` returned by `MemoryServiceConfiguration`. These examples use the local defaults. Use the same configured service and store for each step.

## Keep evidence attached to a claim

```csharp
using MagiCore;

IMemoryService memory = new MemoryService();
var owner = new MemoryFilter("example", "planner");
var add = new MemoryAddOptions
{
    UserId = "example", AgentId = "planner",
    Metadata = new Dictionary<string, string> { ["session_id"] = "planning" }
};
var launch = (await memory.AddAsync("The launch is Monday.", add)).Memories.Single();
await memory.AddAsync("The venue is Boston.", add);
var summary = (await memory.ConsolidateAsync(owner)).Single();
var sources = summary.GetSources();

await memory.UpdateAsync(launch.Id, "The launch is Friday.");
var stale = await memory.GetAsync(summary.Id); // null
var current = (await memory.ConsolidateAsync(owner)).Single();
Console.WriteLine(current.Text);
```

Consolidation takes the most recently updated evidence up to `maxItems` and makes one summary per exact user, agent, run, scope and behavior. It excludes previous summaries, observations, reflections, experiences and intentions. Unchanged inputs and text reuse the same summary. Shared metadata and the earliest source expiration carry forward. Event time stays on the evidence. Filter by identity and metadata before consolidation.

`GetSources()` exposes the immediate dependencies recorded in the reserved `magicore.sources.v1` metadata. Current reads validate source revisions recursively. A correction, missing source, expired source or cycle hides a dependent claim. This check also covers text, batch and image search and graph link reads. It does not rewrite history. Rebuild with the same scoped consolidation or observation call after a correction. Point-in-time reads validate memory dependencies at the requested transaction time. Trajectories have no versioned history, so their historical extraction snapshots remain visible until purged.

## Build bounded observations

```csharp
var layers = await memory.ObserveAsync(owner, new ObservationOptions
{
    MaxItems = 100, ObservationTokens = 80, ReflectionTokens = 120
});
foreach (var reflection in layers.Reflections)
    Console.WriteLine(reflection.Text);
```

Each `session_id` gets a session observation. Missing session IDs form one group. A reflection combines those observations inside the same identity, run, scope and behavior. The local compressor keeps whole, distinct lines in newest-first input order and skips lines that do not fit. A group with no fitting text yields no result. Each derived record tracks every input considered, including omitted lines, so a source change can invalidate the entire group.

The default counter measures whitespace-separated words. Supply `CountTokens` for a specific tokenizer and `IMemoryCompressor` for a different summarizer. The service rejects oversized custom output and applies the configured `IConsolidationVerifier` to each new result. The host chooses when to refresh. No background worker runs.

## Forget a source permanently

```csharp
var removed = await memory.ForgetAsync(launch.Id, owner);
Console.WriteLine($"Purged {removed} memory IDs including dependent summaries.");
```

**Forgetting is irreversible.** Require a trusted user ID, and narrow the filter to the authorized agent, run, scope and metadata. A mismatch returns zero. Set `IncludeExpired` to select an expired source. A selected ID includes its previous revisions. The service also removes dependent records, even if they have already been hidden or deleted, plus their vectors, links and history. Forgetting a summary alone leaves its parent evidence intact. Use `DeleteAsync` for ordinary history-preserving deletion on stores that support history.

- `AppendTrajectoryAsync` stores evidence for `ExtractOnDemandAsync`. Extraction runs within each trajectory and retains its owner and session. The local extractor links individual messages. Forgetting one extraction removes matching message revisions in that trajectory, including identical repeats. Other messages remain. A correction to the extracted text survives replay of the unchanged message.
- A contextual extractor can combine all messages in a trajectory. If several messages or facts share that evidence, `ForgetAsync` refuses the ambiguous request. Only call `ForgetEpisodeAsync(extractedMemoryId, filter)` when the caller authorizes removal of that entire contextual episode and its derived facts. A shared projection outside the permitted selection or a conflicting revision blocks removal.
- The API cannot remove information from unrelated sources, external logs, backups or model providers. Host applications must also prevent reimport of forgotten input. A record with no stored lineage cannot identify its original trajectory.

## Storage and upgrades

The new fields use existing metadata. No database schema change is required. Older summaries and extracted facts have no dependency information. Review or remove old derivatives under the deployment's retention policy and regenerate from trusted originals. A broad consolidation can now yield several summaries. Check callers that assume a single result. Review any use of custom extractors that previously received multiple trajectories in one prompt.

Use a persistent `ITrajectoryStore` with a persistent memory store if extracted facts must survive restart. Missing trajectories hide their current derivatives. Keep metadata and message serialization stable. Coordinate writers across services during maintenance. A single service serializes consolidation, observation, extraction and forgetting, but ordinary writes, separate adapters and provider calls do not form a distributed transaction. After cancellation or a provider failure, verify the remaining records and retry incomplete cleanup.

`IMemoryMaintenance` is an optional service capability forwarded by the telemetry decorator. Permanent forgetting requires `IMemoryPurgeStore` and, for trajectory evidence, `ITrajectoryPurgeStore`. All built-in memory stores and the in-memory trajectory store implement their corresponding capabilities. Unsupported stores reject the operation. Qdrant has no historical snapshots to purge. VectorData deployments should configure a dedicated persistent history collection with filtered enumeration and deletion support. Plan for a scan of scoped memories and history to discover dependencies.

See [adaptive search](adaptive-search.md), [agent learning and intentions](agent-learning.md) and [provider behavior](providers-and-persistence.md).

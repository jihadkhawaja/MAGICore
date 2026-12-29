# Adaptive search and event-time recall

Ordinary text searches keep the existing ranking policy. If event dates, stale sources or hidden records eliminate vector candidates, the service now widens a full result page until the eligible pool is filled or the store runs out of matches. This also works for image queries with an explicit date range. A batch starts with one vector request and only retries individual queries that need more candidates. Qdrant also pages past points rejected by local expiration or metadata checks.

## Follow related evidence

Turn on adaptive search for a current hybrid text query when the answer spans multiple memories. No new storage schema or model is required.

```csharp
using MagiCore;

var service = new MemoryService();
var owner = new MemoryAddOptions { UserId = "example-user" };
await service.AddAsync("The rollout owner is Morgan.", owner);
await service.AddAsync("Morgan works in Oslo.", owner);
await service.AddAsync("Oslo closes at four.", owner);

var options = new MemorySearchOptions
{
    Filter = new MemoryFilter(UserId: owner.UserId),
    Adaptive = new AdaptiveSearchOptions
    {
        MaxExpansionRounds = 2,
        MaxHops = 2,
        MaxCandidates = 64
    },
    Explain = true,
    TopK = 5
};
var evidence = await service.SearchAsync("rollout", options);
foreach (var hit in evidence)
    Console.WriteLine($"{hit.Score:F2}  {hit.ScoreDetails?.ExpansionRound}  {hit.Memory.Text}");
```

The default entity extractor links the rollout to Morgan and then Oslo. A configured graph store also enables traversal in both directions from relation endpoints named in the query. Each step requires an eligible supporting memory. Links never cross a user, agent, run, scope or behavior boundary, even when the corresponding filter field is a wildcard. Specify identity and metadata filters for the requesting principal as usual.

The service searches lexical matches independently of the vector shortlist. It follows shared entities from those matches and traverses graph relations breadth first. Expansion stops when it exhausts new links or reaches the applicable depth or candidate limit. Setting either depth to zero disables that channel. With `Explain` enabled, `ExpansionRound` and `GraphHops` report the first round and shortest graph distance respectively. Zero indicates no discovery by that channel.

Adaptive scoring uses the same semantic, BM25 and matching entity signals as ordinary hybrid search over the combined candidates. Independent evidence sets a minimum score, shown as `EvidenceFloor` in explanations. A match without a positive vector score gets half the Dice overlap of distinct query and memory terms. The floor for a shared entity is `0.3 / (1 + round)`, and a direct graph path gets `1 / (1 + 0.25 * hops)`. The highest signal wins, so a weak association cannot compound with a strong direct match. These are deterministic heuristics. Tune thresholds on your own workload. The service filters by score before optional reranking and recency weighting.

## Costs and limits

`MaxCandidates` bounds each channel's eligible candidates and the fused pool before reranking. `TopK` limits the returned evidence. The portable implementation scans the filtered memories and reads the configured relation and entity indexes per query. The candidate limit does not cap rows read, bytes transferred or memory needed for those indexes. Use narrow scopes for large datasets. A selective time filter can also cause repeated, increasingly large store requests.

`SearchManyAsync` supports the same options. Adaptive expansion requires `Hybrid = true`. Image and historical searches ignore adaptive options and never traverse current links. Historical searches reconstruct state at the supplied transaction time, while `TimeRange` continues to select events within that state.

namespace MagiCore;

public sealed partial class MemoryService
{
    private async Task<IReadOnlyList<SearchResult>> ExpandCandidatesAsync(
        string query, MemorySearchOptions search, AdaptiveSearchOptions adaptive, MemoryTimeRange? range,
        IReadOnlyList<SearchResult> semantic, IReadOnlyDictionary<string, double> entityBoosts, CancellationToken cancellationToken)
    {
        // The portable store contract has no inverted index. Build an eligible lookup once
        // so a missing, expired, stale or out-of-scope edge can never act as a bridge.
        var eligible = (await GetAllAsync(search.Filter, cancellationToken))
            .Where(m => IsSearchable(m, search.Filter) && MemoryFilterEvaluator.Matches(m, search.Filter)
                && (range is null || IsInTimeRange(m, range, search.IncludeUndatedMemories)))
            .ToDictionary(m => m.Id, StringComparer.Ordinal);
        var queryTokens = HybridSearchScorer.Tokenize(query);
        var queryTerms = queryTokens.ToHashSet(StringComparer.Ordinal);
        var lexical = eligible.Values
            .Select(m => (m.Id, Score: Overlap(m)))
            .Where(hit => hit.Score > 0)
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Id, StringComparer.Ordinal)
            .Take(adaptive.MaxCandidates)
            .ToDictionary(hit => hit.Id, hit => hit.Score, StringComparer.Ordinal);
        var vectors = semantic.Where(hit => eligible.TryGetValue(hit.Memory.Id, out var current)
                && hit.Memory.UpdatedAt == current.UpdatedAt)
            .ToDictionary(hit => hit.Memory.Id, hit => Compatibility.IsFinite(hit.Score)
                ? Compatibility.Clamp(hit.Score, -1, 1) : 0, StringComparer.Ordinal);
        var paths = graphStore is null || adaptive.MaxHops == 0
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : Traverse(await graphStore.GetRelationsAsync(cancellationToken: cancellationToken),
                eligible, queryTokens, adaptive, cancellationToken);
        var related = lexical.Count == 0 || adaptive.MaxExpansionRounds == 0
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : ExpandEntities(await entityStore.GetAllAsync(cancellationToken), eligible, lexical.Keys, adaptive, cancellationToken);

        var pool = vectors.Keys.Union(lexical.Keys, StringComparer.Ordinal).Union(paths.Keys, StringComparer.Ordinal)
            .Union(related.Keys, StringComparer.Ordinal)
            .Select(id => new SearchResult(eligible[id], vectors.GetValueOrDefault(id)))
            .ToArray();
        // Keep BM25, semantic and matching entity signals. A weak association should
        // never compound with an unrelated, already strong semantic result.
        return HybridSearchScorer.ScoreAndRank(query, pool, entityBoosts, double.MinValue, pool.Length, search.Explain)
            .Select(Fuse)
            .Where(hit => hit.Score >= search.Threshold)
            .OrderByDescending(hit => hit.Score)
            .ThenByDescending(hit => lexical.GetValueOrDefault(hit.Memory.Id))
            .Take(adaptive.MaxCandidates)
            .ToArray();

        double Overlap(Memory memory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var terms = HybridSearchScorer.Tokenize(memory.Text).ToHashSet(StringComparer.Ordinal);
            if (terms.Count == 0) return 0;
            return 2d * terms.Count(queryTerms.Contains) / (terms.Count + queryTerms.Count);
        }

        SearchResult Fuse(SearchResult hit)
        {
            var id = hit.Memory.Id;
            var hops = paths.GetValueOrDefault(id);
            var round = related.GetValueOrDefault(id);
            double floor = 0;
            if (vectors.GetValueOrDefault(id) <= 0) floor = lexical.GetValueOrDefault(id) / 2;
            if (hops > 0) floor = Math.Max(floor, 1d / (1 + 0.25 * hops));
            if (round > 0) floor = Math.Max(floor, 3d / (10d * (1 + round)));
            var details = hit.ScoreDetails is null ? null : hit.ScoreDetails with
            {
                GraphHops = hops, ExpansionRound = round, EvidenceFloor = floor, Threshold = search.Threshold
            };
            return hit with { Score = Math.Max(hit.Score, floor), ScoreDetails = details };
        }
    }

    private sealed record Endpoint(string Name, string UserId, string? AgentId, string? RunId,
        MemoryScope Scope, MemoryBehavior Behavior);

    private static Dictionary<string, int> ExpandEntities(IReadOnlyList<MemoryEntity> entities,
        IReadOnlyDictionary<string, Memory> eligible, IEnumerable<string> seeds,
        AdaptiveSearchOptions adaptive, CancellationToken cancellationToken)
    {
        // Only a visible memory can introduce a new entity for the next round.
        var links = new List<(Endpoint Entity, string Id)>();
        foreach (var entity in entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var id in entity.LinkedMemoryIds.OrderBy(id => id, StringComparer.Ordinal))
            {
                if (eligible.TryGetValue(id, out var m))
                    links.Add((new Endpoint(entity.Id, m.UserId, m.AgentId, m.RunId, m.Scope, m.Behavior), id));
            }
        }
        var byMemory = links.ToLookup(link => link.Id, link => link.Entity);
        var byEntity = links.ToLookup(link => link.Entity, link => link.Id);
        var work = new Queue<(string Id, int Depth)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var expanded = new HashSet<Endpoint>();
        var related = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var seed in seeds)
            if (seen.Add(seed)) work.Enqueue((seed, 0));
        while (work.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (id, depth) = work.Dequeue();
            foreach (var entity in byMemory[id])
            {
                if (!expanded.Add(entity)) continue;
                foreach (var next in byEntity[entity])
                {
                    if (!seen.Add(next)) continue;
                    related.Add(next, depth + 1);
                    if (related.Count == adaptive.MaxCandidates) return related;
                    if (depth + 1 < adaptive.MaxExpansionRounds) work.Enqueue((next, depth + 1));
                }
            }
        }
        return related;
    }

    private static Dictionary<string, int> Traverse(IReadOnlyList<MemoryRelation> relations,
        IReadOnlyDictionary<string, Memory> eligible, string[] queryTokens,
        AdaptiveSearchOptions adaptive, CancellationToken cancellationToken)
    {
        var neighbors = new Dictionary<Endpoint, List<(Endpoint Next, string MemoryId)>>();
        foreach (var relation in relations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!eligible.TryGetValue(relation.MemoryId, out var source)) continue;
            var left = new Endpoint(string.Join(" ", HybridSearchScorer.Tokenize(relation.Source)),
                source.UserId, source.AgentId, source.RunId, source.Scope, source.Behavior);
            var right = left with { Name = string.Join(" ", HybridSearchScorer.Tokenize(relation.Target)) };
            if (left.Name.Length == 0 || right.Name.Length == 0) continue;
            Link(left, right, source.Id);
            Link(right, left, source.Id);
        }

        var phrase = " " + string.Join(" ", queryTokens) + " ";
        var visited = new HashSet<Endpoint>();
        var frontier = new Queue<(Endpoint Node, int Depth)>();
        foreach (var node in neighbors.Keys)
        {
            if (!phrase.Contains(" " + node.Name + " ", StringComparison.Ordinal)) continue;
            visited.Add(node);
            frontier.Enqueue((node, 0));
        }

        var paths = new Dictionary<string, int>(StringComparer.Ordinal);
        while (frontier.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (node, depth) = frontier.Dequeue();
            var distance = depth + 1;
            foreach (var edge in neighbors[node])
            {
                paths.TryAdd(edge.MemoryId, distance);
                if (paths.Count == adaptive.MaxCandidates) return paths;
                if (distance < adaptive.MaxHops && visited.Add(edge.Next))
                    frontier.Enqueue((edge.Next, distance));
            }
        }
        return paths;

        void Link(Endpoint from, Endpoint to, string id)
        {
            if (!neighbors.TryGetValue(from, out var links)) neighbors.Add(from, links = []);
            links.Add((to, id));
        }
    }
}

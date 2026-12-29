using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace MagiCore.Tests;

public sealed class AdaptiveSearchTests
{
    private static readonly DateTimeOffset Reference = new(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly MemoryFilter Filter = new("alice", Metadata: new MetadataFilter("team", FilterOperator.Equal, "blue"));

    private static Memory Fact(string id, string text, int year = 2024, string team = "blue") =>
        new()
        {
            Id = id, Text = text, UserId = "alice",
            Metadata = new Dictionary<string, string>
            {
                ["team"] = team,
                [TemporalMemoryMetadata.ReferenceTimeKey] = Reference.AddYears(year - 2024).ToString("O")
            }
        };

    [Theory]
    [InlineData(false, 61)]
    [InlineData(true, 1001)]
    public async Task DateFilterRefillsSingleAndBatchBeyondVectorWindow(bool interpret, int count)
    {
        const string query = "Atlas in 2024";
        var store = new InMemoryStore();
        var embeddings = new LocalEmbeddingGenerator(32);
        var service = new MemoryService(store, embeddings);
        var vector = await embeddings.GenerateVectorAsync(query);
        for (var index = 0; index < count; index++)
            await store.SaveAsync(Fact($"noise{index}", "Other event", 2025), vector);
        await store.SaveAsync(Fact("hidden", "Wrong metadata", team: "red"), vector);
        await store.SaveAsync(Fact("target", "Earlier event"), await embeddings.GenerateVectorAsync("Atlas"));

        var options = new MemorySearchOptions
        {
            TopK = 5, Filter = Filter, EnableTemporalSearch = interpret,
            TimeRange = interpret ? null : new MemoryTimeRange(Reference, Reference),
            IncludeUndatedMemories = false
        };
        Assert.Equal("target", Assert.Single(await service.SearchAsync(query, options)).Memory.Id);
        var batch = await service.SearchManyAsync([query, query], options);
        Assert.Equal(2, batch.Count);
        Assert.All(batch, hits => Assert.Equal("target", Assert.Single(hits).Memory.Id));
    }

    [Fact]
    public async Task DateFilterRefillsImageSearchWithoutRegeneratingTextVectors()
    {
        var service = new MemoryService(imageEmbeddings: new LocalImageEmbeddingGenerator(64));
        var options = new MemoryAddOptions { Infer = false, ReferenceTime = Reference };
        var target = Assert.Single((await service.AddAsync(new byte[] { 5, 1, 2 }, "image/png", options)).Memories);
        byte[] query = [1, 2, 3, 4, 5];
        for (var i = 0; i < 61; i++)
            await service.AddAsync(query, "image/png", options with { ReferenceTime = Reference.AddYears(1) });
        var hit = Assert.Single(await service.SearchAsync(query, "image/png", new MemorySearchOptions
        {
            TopK = 1, Threshold = -1, TimeRange = new MemoryTimeRange(Reference, Reference)
        }));
        Assert.Equal(target.Id, hit.Memory.Id);
    }

    [Fact]
    public async Task AdaptiveSearchFindsIndependentLexicalAndGraphEvidenceAndStopsOnCycles()
    {
        var graph = new InMemoryGraphStore();
        var store = new InMemoryStore();
        var embeddings = new LocalEmbeddingGenerator(32);
        var service = new MemoryService(store, embeddings, graphStore: graph);
        var vector = await embeddings.GenerateVectorAsync("Atlas");
        for (var i = 0; i < 61; i++)
            await store.SaveAsync(Fact($"noise{i}", "Unrelated"), vector);
        await store.SaveAsync(Fact("first", "project owner"));
        await store.SaveAsync(Fact("second", "office address"));
        await store.SaveAsync(Fact("lexical", "Atlas"));
        await graph.UpsertAsync([new("Atlas", "led by", "Jo")], "first");
        await graph.UpsertAsync([new("Jo", "works at", "Oslo"), new("Oslo", "hosts", "Jo")], "second");

        var options = new MemorySearchOptions { Filter = Filter, TopK = 2, Explain = true };
        Assert.DoesNotContain(await service.SearchAsync("Atlas", options), r => r.Memory.Id == "second");
        var expanded = options with { Adaptive = new AdaptiveSearchOptions { MaxHops = 100, MaxCandidates = 4 } };
        var hits = await service.SearchAsync("Atlas", expanded);
        Assert.Equal(["first", "second"], hits.Select(h => h.Memory.Id));
        Assert.Equal(2, hits[1].ScoreDetails!.GraphHops);
        var batched = Assert.Single(await service.SearchManyAsync(["Atlas"], expanded));
        Assert.Equal(hits, batched);
        var limited = await service.SearchAsync("Atlas", expanded with { Adaptive = new() { MaxHops = 1, MaxCandidates = 1 } });
        Assert.Equal("first", Assert.Single(limited).Memory.Id);

        var lexical = await service.SearchAsync("Atlas", options with { Adaptive = new() { MaxHops = 0, MaxCandidates = 2 } });
        Assert.Contains(lexical, hit => hit.Memory.Id == "lexical" && hit.ScoreDetails!.EvidenceFloor == 0.5);
    }

    [Fact]
    public async Task SharedEntitiesCanIntroduceNewEvidenceInLaterRoundsWithoutGraphStore()
    {
        var store = new InMemoryStore();
        var entities = new InMemoryEntityStore();
        var service = new MemoryService(store, entityStore: entities);
        await store.SaveAsync(Fact("seed", "Atlas owner"));
        await store.SaveAsync(Fact("office", "Team office"));
        await store.SaveAsync(Fact("policy", "Hours"));
        await entities.UpsertLinksAsync([new("Kim")], "seed");
        await entities.UpsertLinksAsync([new("Kim"), new("Oslo")], "office");
        await entities.UpsertLinksAsync([new("Oslo")], "policy");
        var options = new MemorySearchOptions { Filter = Filter, Adaptive = new(), Explain = true, Threshold = 0.05 };
        Assert.DoesNotContain(await service.SearchAsync("Atlas", options), r => r.Memory.Id == "policy");
        var second = await service.SearchAsync("Atlas", options with { Adaptive = new() { MaxExpansionRounds = 2 } });
        Assert.Contains(second, r => r.Memory.Id == "policy" && r.ScoreDetails!.ExpansionRound == 2);
        await store.SaveAsync(Fact("office", "Team office", team: "red"));
        var isolated = await service.SearchAsync("Atlas", options with { Adaptive = new() { MaxExpansionRounds = 2 } });
        Assert.Equal("seed", Assert.Single(isolated).Memory.Id);
    }

    [Fact]
    public async Task EveryBridgeMustBeEligibleAndBelongToTheSameOwner()
    {
        var graph = new InMemoryGraphStore();
        var store = new InMemoryStore();
        var service = new MemoryService(store, graphStore: graph);
        var bridge = Fact("bridge", "first");
        await store.SaveAsync(Fact("target", "second"));
        await graph.UpsertAsync([new("Atlas", "led by", "Jo")], "bridge");
        await graph.UpsertAsync([new("Jo", "works at", "Oslo")], "target");
        var options = new MemorySearchOptions
        {
            Filter = Filter, Adaptive = new(), TimeRange = new MemoryTimeRange(Reference, Reference)
        };
        foreach (var invalid in new[]
        {
            bridge with { UserId = "bob" }, bridge with { RunId = "other" }, bridge with { AgentId = "other" },
            bridge with { ExpiresAt = DateTimeOffset.UnixEpoch }, bridge with { Behavior = MemoryBehavior.Dreaming },
            Fact("bridge", "first", team: "red"), Fact("bridge", "first", 2025)
        })
        {
            await store.SaveAsync(invalid);
            Assert.DoesNotContain(await service.SearchAsync("Atlas", options), r => r.Memory.Id == "target");
        }
        await store.SaveAsync(bridge);
        Assert.Contains(await service.SearchAsync("Atlas", options), r => r.Memory.Id == "target");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignEntityAloneCannotLowerVisibleScores(bool adaptive)
    {
        var store = new InMemoryStore();
        var entities = new InMemoryEntityStore();
        var embeddings = new LocalEmbeddingGenerator();
        var service = new MemoryService(store, embeddings, entityStore: entities);
        var options = new MemorySearchOptions { Filter = Filter, Adaptive = adaptive ? new() : null };
        await store.SaveAsync(Fact("visible", "Other"), await embeddings.GenerateVectorAsync("Atlas"));
        var before = Assert.Single(await service.SearchAsync("Atlas", options));
        await store.SaveAsync(Fact("hidden", "Atlas") with { UserId = "bob" });
        await entities.UpsertLinksAsync([new("Atlas")], "hidden");
        var after = Assert.Single(await service.SearchAsync("Atlas", options));
        Assert.Equal(before, after);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QdrantRefillsServerPageAfterMetadataExclusion(bool batch)
    {
        using var client = new HttpClient(new PageHandler());
        var store = new QdrantMemoryStore(client, new QdrantMemoryStoreOptions
        {
            Endpoint = new Uri("https://qdrant.invalid/"), EmbeddingDimensions = 2
        });
        float[] vector = [1, 0];
        var hits = batch
            ? Assert.Single(await store.SearchBatchAsync([vector], Filter, 1))
            : await store.SearchAsync(vector, Filter, 1);
        Assert.Equal("eligible", Assert.Single(hits).Memory.Id);
    }

    private sealed class PageHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken);
            var batch = json!["searches"] is not null;
            var body = batch ? json["searches"]![0]! : json;
            var offset = body["offset"]?.GetValue<int>() ?? 0;
            Assert.InRange(offset, 0, 1);
            var memory = offset == 0 ? Fact("excluded", "Other", team: "red") : Fact("eligible", "Current");
            var page = new[] { new { score = 1, payload = new { memory } } };
            object result = batch ? new[] { page } : page;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { result }) };
        }
    }
}

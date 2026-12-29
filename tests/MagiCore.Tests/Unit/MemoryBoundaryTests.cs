using Xunit;

namespace MagiCore.Tests;

public sealed class MemoryBoundaryTests
{
    private static readonly MemoryFilter Owner = new("demo", "helper");
    private static readonly MemoryAddOptions Add = new() { UserId = "demo", AgentId = "helper" };
    private static readonly TrajectoryRecord Episode = new()
    {
        Id = "episode", UserId = "demo", AgentId = "helper", SessionId = "s1",
        Messages = [new("user", "Launch Monday"), new("assistant", "Venue Boston")]
    };

    [Fact]
    public async Task SessionRoleAndSummaryFiltersPreserveSourceVisibilityAndCorrections()
    {
        var service = new MemoryService();
        var filter = Owner with { Metadata = new FilterGroup(FilterLogic.And,
            new MetadataFilter("session_id", FilterOperator.Equal, "s1"),
            new MetadataFilter("role", FilterOperator.Equal, "user")) };
        await service.AppendTrajectoryAsync(Episode);
        var source = Assert.Single(await service.ExtractOnDemandAsync("launch", filter));
        var edited = await service.UpdateAsync(source.Id, "Launch Friday");
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)edited.Metadata).Clear());
        Assert.Empty(await service.ExtractOnDemandAsync("launch", filter));
        Assert.Equal("Launch Friday", Assert.Single(await service.GetAllAsync(filter)).Text);
        var summary = Assert.Single(await service.ConsolidateAsync(filter));
        Assert.Equal(summary.Id, Assert.Single(await service.GetAllAsync(Owner with
        {
            Metadata = new MetadataFilter("summary_source_count", FilterOperator.Equal, "1")
        })).Id);
        Assert.Equal(2, await service.ForgetAsync(source.Id, filter));
        Assert.Equal("Venue Boston", Assert.Single(await service.ExtractOnDemandAsync("venue", Owner)).Text);
    }

    [Fact]
    public async Task ForgettingSharedContextRequiresExplicitEpisodeSelection()
    {
        var trajectories = new InMemoryTrajectoryStore();
        IMemoryService service = new MemoryServiceConfiguration
        {
            Extractor = new ContextExtractor(), TrajectoryStore = trajectories, Telemetry = new InMemoryTelemetryCollector()
        }.CreateService();
        await service.AppendTrajectoryAsync(Episode);
        var facts = await service.ExtractOnDemandAsync("facts", Owner);
        Assert.Equal(2, facts.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ForgetAsync(facts[0].Id, Owner));
        Assert.NotNull(await trajectories.GetTrajectoryAsync(Episode.Id));
        Assert.Equal(2, (await service.GetAllAsync(Owner)).Count);
        Assert.Equal(2, await service.ForgetEpisodeAsync(facts[0].Id, Owner));
        Assert.Empty(await service.ExtractOnDemandAsync("facts", Owner));
        Assert.Empty(await service.GetHistoryAsync(facts[1].Id));
    }

    [Fact]
    public async Task TraceMetadataCannotBeOverriddenByExtractorOrLaterUpdate()
    {
        var service = new MemoryService(extractor: new ContextExtractor());
        await service.AppendTrajectoryAsync(Episode with { Metadata = new Dictionary<string, string> { ["team"] = "blue" } });
        var blue = Owner with { Metadata = new MetadataFilter("team", FilterOperator.Equal, "blue") };
        var red = Owner with { Metadata = new MetadataFilter("team", FilterOperator.Equal, "red") };
        var facts = await service.ExtractOnDemandAsync("facts", blue);
        Assert.Equal(2, facts.Count);
        Assert.All(facts, m => Assert.Equal("blue", m.Metadata["team"]));
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(facts[0].Id,
            new MemoryUpdate { Metadata = new Dictionary<string, string> { ["team"] = "red" } }));
        Assert.Empty(await service.GetAllAsync(red));
        Assert.Equal(0, await service.ForgetEpisodeAsync(facts[0].Id, red));
        Assert.Equal(2, (await service.GetAllAsync(blue)).Count);
        Assert.Equal(2, await service.ForgetEpisodeAsync(facts[0].Id, blue));
    }

    [Fact]
    public async Task SourceSharedBetweenScopesCannotBeRemovedThroughOneProjection()
    {
        var service = new MemoryService();
        await service.AppendTrajectoryAsync(Episode);
        var projected = await service.ExtractOnDemandAsync("facts", Owner);
        await service.ExtractOnDemandAsync("facts", Owner with { Scope = MemoryScope.Session });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ForgetAsync(projected[0].Id, Owner with { Scope = MemoryScope.User }));
        Assert.Equal(4, (await service.GetAllAsync(Owner)).Count);
    }

    [Fact]
    public async Task MissingOrChangedEvidenceIsHiddenAfterRestart()
    {
        var store = new InMemoryStore();
        var trajectories = new InMemoryTrajectoryStore();
        var service = new MemoryService(store, trajectoryStore: trajectories);
        await service.AppendTrajectoryAsync(Episode);
        await service.ExtractOnDemandAsync("facts", Owner);
        Assert.Empty(await new MemoryService(store).GetAllAsync(Owner));
        Assert.Equal(2, (await new MemoryService(store, trajectoryStore: trajectories).GetAllAsync(Owner)).Count);
        await service.AppendTrajectoryAsync(Episode with { Metadata = new Dictionary<string, string> { ["team"] = "red" } });
        Assert.Empty(await service.GetAllAsync(Owner));
    }

    [Fact]
    public async Task ConflictDecisionsCannotMutateOtherScopesOrOperationalRecords()
    {
        var resolver = new Resolver();
        var service = new MemoryService(conflictResolver: resolver);
        var fact = Assert.Single((await service.AddAsync("Launch Monday", Add)).Memories);
        var other = Assert.Single((await service.AddAsync("Launch Monday", Add with { RunId = "another" })).Memories);
        var summary = Assert.Single(await service.ConsolidateAsync(Owner with { RunId = "another" }));
        var pending = Assert.Single((await service.RememberIntentionAsync(new("check build", Cue: "ready"), Add)).Memories);
        await service.ObserveAsync(Owner);
        foreach (var id in new[] { pending.Id, summary.Id, other.Id })
        {
            resolver.Target = id;
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddAsync(new[] { new Message("user", "change date") }, Add));
            Assert.Equal(fact.Id, Assert.Single(resolver.Seen).Id);
            Assert.NotNull(await service.GetAsync(id));
        }
    }

    private sealed class Resolver : IMemoryConflictResolver
    {
        public string Target { get; set; } = "";
        public IReadOnlyList<Memory> Seen { get; private set; } = [];
        public Task<IReadOnlyList<MemoryDecision>> ResolveAsync(IReadOnlyList<Message> messages,
            IReadOnlyList<Memory> existingMemories, MemoryAddOptions options, CancellationToken cancellationToken = default)
        {
            Seen = existingMemories;
            return Task.FromResult<IReadOnlyList<MemoryDecision>>([new("", MemoryAction.Delete, Target)]);
        }
    }

    private sealed class ContextExtractor : IMemoryExtractor
    {
        public Task<IReadOnlyList<MemoryInput>> ExtractAsync(IReadOnlyList<Message> messages,
            MemoryAddOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MemoryInput>>([new("Boston", Metadata: new Dictionary<string, string> { ["team"] = "red" }), new("Monday")]);
    }
}

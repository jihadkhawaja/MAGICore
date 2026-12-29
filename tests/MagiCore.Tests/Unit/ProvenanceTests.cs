using Xunit;

namespace MagiCore.Tests;

public sealed class ProvenanceTests
{
    private static readonly MemoryFilter Alice = new("alice");
    private static readonly MemoryAddOptions Add = new() { UserId = "alice" };

    [Fact]
    public async Task CorrectedLaunchIsCurrentInSingleBatchAndRebuiltSummary()
    {
        var service = new MemoryService();
        var launch = Assert.Single((await service.AddAsync("The launch is Monday.", Add)).Memories);
        await service.AddAsync("The venue is Boston.", Add);
        var old = Assert.Single(await service.ConsolidateAsync(Alice));
        Assert.Contains("Monday", old.Text);

        await service.UpdateAsync(launch.Id, "The launch is Friday.");
        Assert.Null(await service.GetAsync(old.Id));
        var search = new MemorySearchOptions { Filter = Alice, Threshold = 0 };
        var single = await service.SearchAsync("launch", search);
        var batch = Assert.Single(await service.SearchManyAsync(["launch"], search));
        foreach (var hits in new[] { single, batch })
        {
            Assert.Contains(hits, h => h.Memory.Id == launch.Id && h.Memory.Text.Contains("Friday"));
            Assert.DoesNotContain(hits, h => h.Memory.Text.Contains("Monday"));
        }
        var current = Assert.Single(await service.ConsolidateAsync(Alice));
        Assert.Contains("Friday", current.Text);
        Assert.DoesNotContain("Monday", current.Text);
        Assert.NotEqual(old.GetSources().Single(s => s.Id == launch.Id).Revision,
            current.GetSources().Single(s => s.Id == launch.Id).Revision);
    }

    [Fact]
    public async Task RepeatedConsolidationDoesNotSummarizeItselfOrTheObservationLayers()
    {
        var service = new MemoryService();
        var inputs = (await service.AddManyAsync(["Launch Monday.", "Meet Tuesday."], Add)).Memories;
        var first = Assert.Single(await service.ConsolidateAsync(Alice));
        await service.ObserveAsync(Alice);
        var second = Assert.Single(await service.ConsolidateAsync(Alice));
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(inputs.Select(m => m.Id).Order(), second.GetSources().Select(s => s.Id).Order());
        Assert.Single(await service.GetHistoryAsync(first.Id));
        Assert.Single(await service.GetAllAsync(Alice with { MemoryType = "consolidated_memory" }));
    }

    [Fact]
    public async Task BroadConsolidationSeparatesIdentitiesScopesAndNonFactualContent()
    {
        var service = new MemoryService();
        var options = new[]
        {
            Add, Add with { UserId = "bob" }, Add with { AgentId = "helper" },
            Add with { RunId = "other" }, Add with { Scope = MemoryScope.Session },
            Add with { Behavior = MemoryBehavior.Dreaming, Infer = false }
        };
        var inputs = new List<Memory>();
        foreach (var option in options)
            inputs.Add(Assert.Single((await service.AddAsync($"Claim {inputs.Count}", option)).Memories));

        var summaries = await service.ConsolidateAsync();
        Assert.Equal(inputs.Count, summaries.Count);
        foreach (var summary in summaries)
        {
            var original = inputs.Single(m => m.Id == Assert.Single(summary.GetSources()).Id);
            Assert.Equal((original.UserId, original.AgentId, original.RunId, original.Scope, original.Behavior, original.Text),
                (summary.UserId, summary.AgentId, summary.RunId, summary.Scope, summary.Behavior, summary.Text));
        }
        Assert.DoesNotContain(await service.SearchAsync("Claim", Alice), r => r.Memory.Behavior == MemoryBehavior.Dreaming);
    }

    [Fact]
    public async Task HistoricalReadAndRollbackUseTheSameSourceRevisionAsTheSummary()
    {
        var service = new MemoryService();
        var source = Assert.Single((await service.AddAsync("Launch Monday.", Add)).Memories);
        var summary = Assert.Single(await service.ConsolidateAsync(Alice));
        var instant = summary.UpdatedAt;
        Assert.True(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > instant, TimeSpan.FromSeconds(1)));
        var update = await service.UpdateAsync(source.Id, "Launch Friday.");
        var onlySummaries = Alice with { MemoryType = summary.MemoryType };

        Assert.Empty(await service.GetAllAtAsync(update.UpdatedAt, onlySummaries));
        Assert.Equal(summary.Id, Assert.Single(await service.GetAllAtAsync(instant, onlySummaries)).Id);
        var historical = await service.SearchAtAsync("launch", instant, new MemorySearchOptions { Filter = onlySummaries });
        Assert.Equal(summary.Id, Assert.Single(historical).Memory.Id);
        Assert.Null(await service.GetAsync(summary.Id));
        await service.RollbackAsync(instant, Alice);
        Assert.Equal(summary.Id, (await service.GetAsync(summary.Id))?.Id);
    }

    [Fact]
    public async Task ObservationsAreBoundedRepeatableAndInvalidatedTransitively()
    {
        var service = new MemoryService();
        var inputs = new List<Memory>();
        foreach (var session in new[] { "one", "two" })
        {
            var options = Add with { Metadata = new Dictionary<string, string> { ["session_id"] = session } };
            inputs.Add(Assert.Single((await service.AddAsync($"Launch {session}.", options)).Memories));
            await service.AddAsync("This long sentence must never be cut midstream.", options);
        }
        var budget = new ObservationOptions { ObservationTokens = 2, ReflectionTokens = 4 };
        var layers = await service.ObserveAsync(Alice, budget);
        Assert.Equal(2, layers.Observations.Count);
        Assert.All(layers.Observations, item => Assert.Equal($"Launch {item.Metadata["session_id"]}.", item.Text));
        var reflection = Assert.Single(layers.Reflections);
        Assert.Contains("Launch one.", reflection.Text);
        Assert.Contains("Launch two.", reflection.Text);
        Assert.Equal(layers.Observations.Select(m => m.Id).Order(), reflection.GetSources().Select(s => s.Id).Order());
        var repeated = await service.ObserveAsync(Alice, budget);
        Assert.Equal(reflection.Id, Assert.Single(repeated.Reflections).Id);

        await service.DeleteAsync(inputs[0].Id);
        Assert.Null(await service.GetAsync(reflection.Id));
        var surviving = Assert.Single(await service.GetAllAsync(Alice with { MemoryType = "session_observation" }));
        Assert.Equal("Launch two.", surviving.Text);
    }

    [Fact]
    public async Task SummaryExpiresWithEarliestEvidenceEvenAtHistoricalBoundary()
    {
        var service = new MemoryService();
        var cutoff = DateTimeOffset.UtcNow.AddDays(1);
        await service.AddAsync("Short-lived.", Add with { ExpiresAt = cutoff });
        await service.AddAsync("Durable.", Add);
        var summary = Assert.Single(await service.ConsolidateAsync(Alice));
        Assert.Equal(cutoff, summary.ExpiresAt);
        var filter = Alice with { MemoryType = summary.MemoryType };
        Assert.Single(await service.GetAllAtAsync(cutoff.AddTicks(-1), filter));
        Assert.Empty(await service.GetAllAtAsync(cutoff, filter));
    }

    [Fact]
    public async Task ForgetAfterDeletePurgesInvisibleDescendantsAndHistoryWithoutAffectingControl()
    {
        var service = new MemoryService();
        var target = Assert.Single((await service.AddAsync("Launch Monday.", Add)).Memories);
        var control = Assert.Single((await service.AddAsync("Venue Boston.", Add)).Memories);
        var summary = Assert.Single(await service.ConsolidateAsync(Alice));
        var layers = await service.ObserveAsync(Alice);
        var reflection = Assert.Single(layers.Reflections);
        await service.DeleteAsync(target.Id);
        Assert.NotEmpty(await service.GetHistoryAsync(target.Id));
        Assert.Null(await service.GetAsync(summary.Id));
        Assert.Equal(4, await service.ForgetAsync(target.Id, Alice));
        Assert.Equal(0, await service.ForgetAsync(target.Id, Alice));
        foreach (var memory in new[] { target, summary, Assert.Single(layers.Observations), reflection })
            Assert.Empty(await service.GetHistoryAsync(memory.Id));
        await service.RollbackAsync(reflection.UpdatedAt, Alice);
        Assert.Equal(control.Id, Assert.Single(await service.GetAllAsync(Alice)).Id);
    }

    [Fact]
    public async Task ForgetRequiresMatchingUserAgentRunAndMetadata()
    {
        var service = new MemoryService();
        var options = Add with { AgentId = "helper", RunId = "first", Metadata = new Dictionary<string, string> { ["team"] = "blue" } };
        var target = Assert.Single((await service.AddAsync("Launch Monday.", options)).Memories);
        await Assert.ThrowsAsync<ArgumentException>(() => service.ForgetAsync(target.Id, new MemoryFilter()));
        foreach (var filter in new[]
        {
            new MemoryFilter("bob"), Alice with { AgentId = "other" }, Alice with { RunId = "other" },
            Alice with { Metadata = new MetadataFilter("team", FilterOperator.Equal, "red") }
        })
            Assert.Equal(0, await service.ForgetAsync(target.Id, filter));
        Assert.NotNull(await service.GetAsync(target.Id));
        Assert.Single(await service.GetHistoryAsync(target.Id));
    }

    [Fact]
    public async Task ForgetOneExtractedMessageKeepsOtherMessagesAndOtherTenantsIntact()
    {
        var store = new InMemoryTrajectoryStore();
        var service = new MemoryService(trajectoryStore: store);
        var episode = new TrajectoryRecord
        {
            Id = "first", UserId = "alice", AgentId = "helper", RunId = "run", SessionId = "sample",
            Metadata = new Dictionary<string, string> { ["team"] = "blue" },
            Messages = [new Message("user", "Use blue folders."), new Message("user", "Prefer paper invoices.")]
        };
        await service.AppendTrajectoryAsync(episode);
        await service.AppendTrajectoryAsync(episode with { Id = "other", UserId = "bob" });
        await service.AppendTrajectoryAsync(episode with { Id = "red", Metadata = new Dictionary<string, string> { ["team"] = "red" } });
        var filter = new MemoryFilter("alice", "helper", "run", Metadata: new MetadataFilter("team", FilterOperator.Equal, "blue"));
        var extracted = await service.ExtractOnDemandAsync("preferences", filter);
        Assert.Equal(2, extracted.Count);
        var target = extracted.Single(m => m.Text == "Use blue folders.");
        var source = Assert.Single(target.GetSources());
        Assert.True(source.IsMessage && source.IsTrajectory);
        Assert.Equal(episode.Id, source.Id);
        await service.ForgetAsync(target.Id, filter);
        var kept = Assert.Single((await store.GetTrajectoryAsync(episode.Id))!.Messages);
        Assert.Equal("Prefer paper invoices.", kept.Content);
        Assert.Equal(2, (await store.GetTrajectoryAsync("other"))!.Messages.Count);
        Assert.Equal(2, (await store.GetTrajectoryAsync("red"))!.Messages.Count);
        await service.ExtractOnDemandAsync("preferences", filter);
        Assert.Equal(kept.Content, Assert.Single(await service.GetAllAsync(filter)).Text);
    }

    [Fact]
    public async Task VectorDataRestartPurgesDeletedAndDerivedSnapshotsFromPersistentCollections()
    {
        var memories = new InMemoryVectorRecordCollection<VectorDataMemoryRecord>("memories", m => m.Id, m => m.Vector);
        var history = new InMemoryVectorRecordCollection<VectorDataHistoryRecord>("history", h => h.Id);
        MemoryService Open() => new(new VectorDataMemoryStore(memories, history));
        var writer = Open();
        var source = Assert.Single((await writer.AddAsync("Launch Monday.", Add)).Memories);
        var summary = Assert.Single(await writer.ConsolidateAsync(Alice));
        var control = Assert.Single((await writer.AddAsync("Launch Friday.", Add)).Memories);
        await writer.DeleteAsync(source.Id);
        var entries = (await writer.GetHistoryAsync(source.Id)).Concat(await writer.GetHistoryAsync(summary.Id)).ToArray();
        Assert.Equal(3, entries.Length);
        foreach (var entry in entries) Assert.NotNull(await history.GetAsync(entry.Id));
        var restarted = Open();
        Assert.Equal(2, await restarted.ForgetAsync(source.Id, Alice));
        foreach (var entry in entries) Assert.Null(await history.GetAsync(entry.Id));
        Assert.Null(await memories.GetAsync(summary.Id));
        Assert.Equal(control.Id, Assert.Single(await Open().GetAllAsync(Alice)).Id);
        Assert.NotNull(await history.GetAsync(Assert.Single(await writer.GetHistoryAsync(control.Id)).Id));
    }

    [Fact]
    public async Task CallersCannotForgeOrStripSourceMetadata()
    {
        var service = new MemoryService();
        var source = Assert.Single((await service.AddAsync("Launch Monday.", Add)).Memories);
        var summary = Assert.Single(await service.ConsolidateAsync(Alice));
        var forged = new Dictionary<string, string> { ["magicore.sources.v1"] = "[]" };
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddAsync("Fake", Add with { Metadata = forged }));
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(source.Id, new MemoryUpdate { Metadata = forged }));
        var updated = await service.UpdateAsync(summary.Id, new MemoryUpdate { Metadata = new Dictionary<string, string>() });
        Assert.Equal(source.Id, Assert.Single(updated.GetSources()).Id);
        await service.DeleteAsync(source.Id);
        Assert.Null(await service.GetAsync(summary.Id));
    }

    [Fact]
    public async Task OversizedCustomCompressionCannotPersistAndDoesNotBlockNextObservation()
    {
        var service = new MemoryService();
        await service.AddAsync("Launch Monday.", Add);
        var options = new ObservationOptions { ObservationTokens = 3, CountTokens = text => text.Length, Compressor = new OversizedCompressor() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ObserveAsync(Alice, options));
        Assert.Single(await service.GetAllAsync(Alice));
        Assert.Single((await service.ObserveAsync(Alice)).Reflections);
    }

    [Fact]
    public async Task CyclicAndMalformedPersistedSourcesAreExcludedWithoutLosingValidMemories()
    {
        var store = new InMemoryStore();
        var service = new MemoryService(store);
        var valid = Assert.Single((await service.AddAsync("Valid launch.", Add)).Memories);
        var summary = Assert.Single(await service.ConsolidateAsync(Alice));
        // Import an invalid row through the storage contract, bypassing the service's write guards.
        var source = Assert.Single(summary.GetSources());
        var cycle = valid with { Metadata = summary.Metadata };
        Assert.Equal(cycle.Id, source.Id);
        await store.SaveAsync(cycle);
        await store.SaveAsync(summary with
        {
            Id = "malformed",
            Metadata = new Dictionary<string, string> { ["magicore.sources.v1"] = "{" }
        });
        var unrelated = Assert.Single((await service.AddAsync("Unaffected.", Add)).Memories);
        Assert.Null(await service.GetAsync(cycle.Id));
        Assert.Null(await service.GetAsync("malformed"));
        Assert.Equal(unrelated.Id, Assert.Single(await service.GetAllAsync(Alice)).Id);
    }

    [Fact]
    public async Task DecoratedServiceForwardsMaintenanceAndHonorsCancellation()
    {
        var telemetry = new InMemoryTelemetryCollector();
        IMemoryService service = new MemoryServiceConfiguration { Telemetry = telemetry }.CreateService();
        var source = Assert.Single((await service.AddAsync("Launch Monday.", Add)).Memories);
        var layers = await service.ObserveAsync(Alice);
        var reflection = Assert.Single(layers.Reflections);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ForgetAsync(source.Id, Alice, new CancellationToken(canceled: true)));
        Assert.NotNull(await service.GetAsync(reflection.Id));
        Assert.Equal(3, await service.ForgetAsync(source.Id, Alice));
        Assert.Empty(await service.GetAllAsync(Alice));
        Assert.Contains(telemetry.Events, e => e.Name == "magicore.observe");
        Assert.Contains(telemetry.Events, e => e.Name == "magicore.forget");
    }

    private sealed class OversizedCompressor : IMemoryCompressor
    {
        public Task<string> CompressAsync(IReadOnlyList<Memory> sources, int maxTokens, CancellationToken cancellationToken = default) =>
            Task.FromResult("Oversized");
    }
}

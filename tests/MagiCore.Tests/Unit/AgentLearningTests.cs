using Xunit;

namespace MagiCore.Tests;

public sealed class AgentLearningTests
{
    private static readonly DateTimeOffset At = new(2026, 3, 1, 1, 0, 0, TimeSpan.Zero);
    private static readonly MemoryAddOptions Scope = new()
    {
        UserId = "u", AgentId = "a", RunId = "r",
        Metadata = new Dictionary<string, string> { ["project"] = "sample" }
    };
    private static readonly MemoryFilter Filter = new("u", "a", "r", Metadata: new MetadataFilter("project", FilterOperator.Equal, "sample"));

    [Fact]
    public async Task GuidanceSurvivesRestartCombinesFailuresAndSuccessesAndIgnoresRetries()
    {
        var store = new InMemoryStore();
        var memory = new MemoryService(store);
        var failure = new AgentExperience("a", "export", "chunk", false, "Too large", At, 8);
        await memory.RecordExperienceAsync(failure, Scope);
        await memory.RecordExperienceAsync(failure, Scope);
        Assert.False(Assert.Single(await memory.RecallProceduresAsync("export", Filter)).Recommended);
        var success = failure with { AttemptId = "b", Succeeded = true, Feedback = "100 rows", Cost = 2, CompletedAt = At.AddMinutes(1) };
        await memory.RecordExperienceAsync(success, Scope);
        await memory.RecordExperienceAsync(success with { AttemptId = "c" }, Scope);
        var restarted = new MemoryService(store);
        var result = Assert.Single(await restarted.RecallProceduresAsync("export", Filter));
        Assert.True(result.Recommended);
        Assert.Equal(3, result.Attempts);
        Assert.Equal(2d / 3, result.SuccessRate);
        Assert.Equal(4d, result.MeanCost);
        Assert.Equal("100 rows", result.LastSuccessFeedback);
        Assert.Equal("Too large", Assert.Single(result.Warnings));
        Assert.Equal(3, result.MemoryIds.Count);
        await restarted.RecordExperienceAsync(failure with { AttemptId = "d", CompletedAt = At.AddMinutes(2) }, Scope);
        Assert.False(Assert.Single(await restarted.RecallProceduresAsync("export", Filter)).Recommended);
    }

    [Fact]
    public async Task GuidanceHonorsContextSupersessionAndFilteredBoundaries()
    {
        var memory = new MemoryService();
        var old = new AgentExperience("1", "load", "legacy", true, "ok", At, 1, "desktop");
        var replacement = old with { AttemptId = "2", Procedure = "current", Supersedes = "legacy", CompletedAt = At.AddHours(1) };
        await memory.RecordExperienceAsync(old, Scope);
        await memory.RecordExperienceAsync(replacement, Scope with { UserId = "other" });
        await memory.RecordExperienceAsync(replacement, Scope with { AgentId = "other" });
        await memory.RecordExperienceAsync(replacement, Scope with { Metadata = null });
        await memory.RecordExperienceAsync(replacement, Scope with { RunId = "other" });
        await memory.RecordExperienceAsync(replacement, Scope with { ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1) });
        Assert.Empty(await memory.RecallProceduresAsync("load", Filter));
        Assert.True(Assert.Single(await memory.RecallProceduresAsync("load", Filter, "desktop")).Recommended);
        await memory.RecordExperienceAsync(replacement, Scope);
        var ranked = await memory.RecallProceduresAsync("load", Filter, "desktop");
        Assert.Equal("current", ranked[0].Procedure);
        Assert.True(ranked[0].Recommended);
        Assert.False(ranked[1].Recommended);
        await Assert.ThrowsAsync<ArgumentException>(() => memory.RecallProceduresAsync("load", new MemoryFilter("u")));
    }

    [Fact]
    public async Task SpecialRecordsStayOutOfOrdinarySearchAndConsolidation()
    {
        var memory = new MemoryService();
        var attempt = new AgentExperience("1", "export", "chunk", true, "verified", At);
        await memory.RecordExperienceAsync(attempt, Scope);
        await memory.RememberIntentionAsync(new AgentIntention("export invoice", At), Scope);
        Assert.Empty(await memory.SearchAsync("export", Filter));
        Assert.Empty(await memory.ConsolidateAsync(Filter));
        Assert.Single(await memory.SearchAsync("export", Filter with { MemoryType = "agent_intention" }));
        Assert.Single(await memory.SearchAsync("export", Filter with { MemoryType = "agent_experience" }));
        await memory.RecordExperienceAsync(attempt with { Succeeded = false }, Scope);
        Assert.Empty(await memory.RecallProceduresAsync("export", Filter));
    }

    [Fact]
    public async Task CuesDeadlinesAndTerminalStatesAreScopedAndRepeatable()
    {
        var memory = new MemoryService();
        var intent = new AgentIntention("Check release notes", At, "deployed");
        var saved = Assert.Single((await memory.RememberIntentionAsync(intent, Scope)).Memories);
        Assert.Empty(await memory.GetDueIntentionsAsync(Filter, At.AddTicks(-1), "deployed"));
        Assert.Empty(await memory.GetDueIntentionsAsync(Filter, At, "failed"));
        Assert.Empty(await memory.GetDueIntentionsAsync(Filter with { AgentId = "other" }, At, "deployed"));
        Assert.False(await memory.ResolveIntentionAsync(saved.Id, Filter with { RunId = "other" }, IntentionStatus.Completed));
        Assert.False(await memory.ResolveIntentionAsync(saved.Id, Filter with
        {
            Metadata = new MetadataFilter("project", FilterOperator.Equal, "other")
        }, IntentionStatus.Cancelled));
        var due = Assert.Single(await memory.GetDueIntentionsAsync(Filter, At, "deployed"));
        Assert.Equal(saved.Id, due.MemoryId);
        Assert.Equal(due, Assert.Single(await memory.GetDueIntentionsAsync(Filter, At.AddHours(1), "deployed")));
        Assert.True(await memory.ResolveIntentionAsync(saved.Id, Filter, IntentionStatus.Completed));
        Assert.False(await memory.ResolveIntentionAsync(saved.Id, Filter, IntentionStatus.Cancelled));
        Assert.Empty(await memory.GetDueIntentionsAsync(Filter, At, "deployed"));
        var timer = Assert.Single((await memory.RememberIntentionAsync(intent with { Cue = null }, Scope)).Memories);
        var eventOnly = Assert.Single((await memory.RememberIntentionAsync(intent with { DueAt = null }, Scope)).Memories);
        Assert.Equal(timer.Id, Assert.Single(await memory.GetDueIntentionsAsync(Filter, At)).MemoryId);
        Assert.True(await memory.ResolveIntentionAsync(timer.Id, Filter, IntentionStatus.Cancelled));
        Assert.Equal(eventOnly.Id, Assert.Single(await memory.GetDueIntentionsAsync(Filter, At.AddDays(-1), "deployed")).MemoryId);
    }

    [Fact]
    public async Task RetentionHonorsUsageProtectionExpirationAndScopeWithStablePreview()
    {
        var memory = new MemoryService();
        var pinned = Assert.Single((await memory.AddAsync("pinned", Scope)).Memories);
        var helpful = Assert.Single((await memory.AddAsync("helpful", Scope)).Memories);
        var pending = Assert.Single((await memory.RememberIntentionAsync(new AgentIntention("remember", Cue: "cue"), Scope)).Memories);
        var idle = Assert.Single((await memory.AddAsync("idle", Scope)).Memories);
        var outside = Assert.Single((await memory.AddAsync("other", Scope with { AgentId = "other" })).Memories);
        var expired = Assert.Single((await memory.AddAsync("expired", Scope with { ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1) })).Memories);
        var options = new AdaptiveRetentionOptions(3, DateTimeOffset.UtcNow, new Dictionary<string, MemoryUsage>
        {
            [helpful.Id] = new(10, 1),
            [pinned.Id] = new(Protected: true)
        });
        Assert.Equal(idle.Id, Assert.Single(await memory.PreviewRetentionAsync(Filter, options)).MemoryId);
        var includeExpired = Filter with { IncludeExpired = true };
        var preview = await memory.PreviewRetentionAsync(includeExpired, options);
        Assert.Equal(new[] { expired.Id, idle.Id }, preview.Select(x => x.MemoryId));
        Assert.NotNull(await memory.GetAsync(idle.Id));
        Assert.Equal(preview, await memory.ApplyRetentionAsync(includeExpired, options));
        Assert.Empty(await memory.ApplyRetentionAsync(includeExpired, options));
        foreach (var retained in new[] { pinned, helpful, pending, outside }) Assert.NotNull(await memory.GetAsync(retained.Id));
        Assert.Null(await memory.GetAsync(idle.Id));
        Assert.Null(await memory.GetAsync(expired.Id));
    }

    [Fact]
    public async Task ProtectedSummaryPreservesItsSourceClosure()
    {
        var memory = new MemoryService();
        var first = Assert.Single((await memory.AddAsync("Launch day is Friday", Scope)).Memories);
        var second = Assert.Single((await memory.AddAsync("Venue is Boston", Scope)).Memories);
        var summary = Assert.Single(await memory.ConsolidateAsync(Filter));
        var other = Assert.Single((await memory.AddAsync("Unrelated", Scope)).Memories);
        var policy = new AdaptiveRetentionOptions(0, DateTimeOffset.UtcNow,
            new Dictionary<string, MemoryUsage> { [summary.Id] = new(Protected: true) });
        Assert.Equal(other.Id, Assert.Single(await memory.ApplyRetentionAsync(Filter, policy)).MemoryId);
        foreach (var record in new[] { first, second, summary }) Assert.NotNull(await memory.GetAsync(record.Id));
    }

    [Fact]
    public async Task InvalidUsageAndUnscopedMaintenanceDoNotDeleteAnything()
    {
        var memory = new MemoryService();
        var entry = Assert.Single((await memory.AddAsync("entry", Scope)).Memories);
        var policy = new AdaptiveRetentionOptions(0, DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<ArgumentException>(() => memory.ApplyRetentionAsync(new MemoryFilter(), policy));
        await Assert.ThrowsAsync<ArgumentException>(() => memory.ApplyRetentionAsync(Filter, policy with
        {
            Usage = new Dictionary<string, MemoryUsage> { [entry.Id] = new(Utility: double.NaN) }
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => memory.ApplyRetentionAsync(Filter, policy, new CancellationToken(true)));
        Assert.NotNull(await memory.GetAsync(entry.Id));
    }
}

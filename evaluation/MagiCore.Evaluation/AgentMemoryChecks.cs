using System.Diagnostics;

namespace MagiCore.Evaluation;

internal static partial class CapabilityRunner
{
    private static async Task CheckAgentMemoryAsync(ICollection<CapabilityCheckResult> checks, CancellationToken token)
    {
        await CheckAsync(checks, "Evidence scoring", "Agent memory", () =>
        {
            var question = new EvalQuestion("probe", "team", "multi-hop", "Who owns the launch?", "Dana and Morgan", ["Dana", "Morgan"])
            {
                EvidenceGroups = [["Dana"], ["Morgan", "M. Li"]],
                StaleEvidence = ["former owner"]
            };
            var partialHit = ScenarioRunner.ScoreRetrieval(question, ["Dana", "former owner"], 0);
            var fullHit = ScenarioRunner.ScoreRetrieval(question, ["DANA", "M. Li"], 0);
            var control = ScenarioRunner.ScoreRetrieval(question with { EvidenceGroups = [], StaleEvidence = [] }, ["Dana"], 0);
            Expect(partialHit.RetrievalHit && partialHit.CompleteEvidence == false && partialHit.StaleExposure == true,
                "A partial match or stale marker was scored incorrectly.");
            Expect(fullHit.CompleteEvidence == true && fullHit.StaleExposure == false && fullHit.RetrievedWords == 3,
                "Alternative evidence across memories or context size was scored incorrectly.");
            Expect(control.CompleteEvidence == false && control.StaleExposure is null, "Legacy evidence scoring regressed.");
            return Task.FromResult("Verified partial, alternative, stale and unannotated evidence.");
        });

        await CheckAsync(checks, "Cross-run task completion", "Agent memory", async () =>
        {
            var service = new MemoryService();
            var options = Options("cap-learning") with { AgentId = "exporter" };
            var filter = new MemoryFilter(options.UserId, options.AgentId);
            const string task = "export archive";
            var time = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
            async Task RecordAsync(int run, string procedure, bool success)
            {
                await service.RecordExperienceAsync(new AgentExperience($"attempt-{run}", task, procedure,
                    success, success ? "Checksum verified" : "Timeout", time.AddDays(run)),
                    options with { RunId = $"run-{run}" }, token);
            }

            // The simulated tool only succeeds with a chunked export. Each probe uses a new input.
            string[] inputs = ["archive-1", "archive-2", "archive-3"];
            var completed = new HashSet<string>();
            await RecordAsync(1, "single", false);
            await RecordAsync(2, "chunked", true);
            for (var index = 0; index < inputs.Length; index++)
            {
                var guidance = await service.RecallProceduresAsync(task, filter, cancellationToken: token);
                Expect(guidance.Any(item => item.Procedure == "single" && !item.Recommended && item.Warnings.Contains("Timeout")),
                    "Failure feedback disappeared or the failed procedure was recommended.");
                var choice = guidance.FirstOrDefault(item => item.Recommended)?.Procedure ?? "single";
                if (choice == "chunked") completed.Add(inputs[index]);
                await RecordAsync(index + 3, choice, completed.Contains(inputs[index]));
            }
            Expect(completed.Count == inputs.Length, $"Only {completed.Count}/{inputs.Length} exports succeeded.");
            var updated = await service.RecallProceduresAsync(task, filter, cancellationToken: token);
            Expect(updated.First().Successes == inputs.Length + 1, "New outcomes did not accumulate across runs.");
            return $"Completed {completed.Count}/{inputs.Length} simulated exports after one failure and one success.";
        });

        await CheckAsync(checks, "Forgetting after trajectory replay", "Agent memory", async () =>
        {
            var service = new MemoryService();
            var filter = new MemoryFilter("cap-forgetting");
            await service.AppendTrajectoryAsync(new TrajectoryRecord
            {
                Id = "episode", SessionId = "first", UserId = filter.UserId!,
                Messages = [new Message("user", "Use amber folders.")]
            }, token);
            var target = Single(await service.ExtractOnDemandAsync("Folder preference", filter, token));
            var control = Single((await service.AddAsync("Use paper invoices.", Options(filter.UserId!), token)).Memories);
            var derived = Single(await service.ConsolidateAsync(filter, cancellationToken: token));
            await service.ForgetAsync(target.Id, filter, token);
            await service.ExtractOnDemandAsync("Folder preference", filter, token);
            var retained = await service.GetAllAsync(filter, token);
            Expect(retained.All(item => !item.Text.Contains("amber", StringComparison.OrdinalIgnoreCase))
                && retained.Any(item => item.Id == control.Id), "Replay restored forgotten content or removed the control.");
            foreach (var id in new[] { target.Id, derived.Id })
                Expect((await service.GetHistoryAsync(id, token)).Count == 0, "Purged source or summary history survived.");
            return "No source or summary recovered after replay. The unrelated control survived.";
        });

        await CheckAsync(checks, "Event-time recall at increasing scale", "Agent memory", async () =>
        {
            var service = new MemoryService();
            var date = new DateTimeOffset(2023, 2, 1, 0, 0, 0, TimeSpan.Zero);
            var options = Options("cap-scale") with { ReferenceTime = date };
            var target = Single((await service.AddAsync("Atlas launch was scheduled for June in Oslo", options, token)).Memories);
            var search = new MemorySearchOptions
            {
                Filter = new MemoryFilter(options.UserId), TopK = 5, TimeRange = new MemoryTimeRange(date, date)
            };
            var measurements = new List<string>();
            var previous = 0;
            foreach (var size in new[] { 0, 60, 256 })
            {
                if (size > previous)
                    await service.AddManyAsync(Enumerable.Range(previous, size - previous).Select(index => $"Atlas launch {index}"),
                        options with { ReferenceTime = date.AddYears(2) }, token);
                previous = size;
                var latencies = new List<double>();
                for (var repeat = 0; repeat < 3; repeat++)
                {
                    var start = Stopwatch.GetTimestamp();
                    var results = await service.SearchAsync("Atlas launch", search, token);
                    latencies.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    Expect(Single(results).Memory.Id == target.Id, $"The dated fact was lost among {size} distractors.");
                }
                measurements.Add($"{size} distractors, 3/3 hits, median {latencies.Order().ElementAt(1):F3} ms");
            }
            return string.Join(" / ", measurements);
        });
    }
}

# MagiCore evaluation harness

This console application evaluates MagiCore in two complementary layers:

1. A deterministic capability suite exercises public memory features and records pass, fail, or skip evidence.
2. A memory-quality matrix follows an ingest -> search -> answer -> judge pipeline across extraction and retrieval configurations.

Each quality scenario gets an isolated in-memory `VectorDataMemoryStore` collection. The default corpus is self-contained and fictional, so no database or dataset download is required.

```mermaid
flowchart TD
    subgraph L1["Layer 1: Feature Capability Verification (Deterministic)"]
        direction LR
        C1[30 Feature Area Checks<br/>CRUD, Event Time, Rollback, Graph, Agent Memory] --> C2[In-Memory VectorStore & Doubles] --> C3[Deterministic Pass/Fail/Skip Verification]
    end

    subgraph L2["Layer 2: Longitudinal Quality Matrix (Model-Judged)"]
        direction LR
        A[120 conversation turns<br/>4 real-world domains] --> B[Ingest with scenario options<br/>behavior, infer, dedup, conflict resolution]
        B --> C[(In-Memory VectorData Store<br/>fresh collection per scenario)]
        D[40 questions<br/>5 LOCOMO categories] --> E[Search with scenario options<br/>hybrid, rerank, threshold, recency]
        C --> E
        E --> F[Answer generation<br/>from retrieved memories]
        F --> G[LLM judge vs<br/>reference answer]
        G --> H[Accuracy, retrieval hit rate,<br/>F1, BLEU-1, latency]
    end
```

## What it measures

The default [`evaldataset.realworld.json`](MagiCore.Evaluation/evaldataset.realworld.json) corpus models enterprise rollout, family care coordination, household and travel planning, and small-business operations. It includes corrections, preference drift, delayed plans, distractors, similar names, negation, sensitive-information boundaries, and facts spread across sessions.

| Conversations | Sessions | Turns | Questions | Categories |
| ---: | ---: | ---: | ---: | --- |
| 4 | 20 | 120 | 40 | single-hop, multi-hop, temporal, contradiction, adversarial |

| Category | Questions | What it tests |
| --- | ---: | --- |
| Single-hop | 12 | Recalling one stated fact among realistic distractors |
| Multi-hop | 8 | Combining evidence distributed across sessions |
| Temporal | 8 | Reconstructing changes to plans, ownership, and preferences |
| Contradiction | 4 | Preferring corrected/current facts over stale or similar facts |
| Adversarial | 8 | Declining requests for absent, sensitive, or invented details |

Metrics per quality scenario:

- **Accuracy (J-score)**: share of answers judged correct against the reference answer.
- **Mean F1 / BLEU-1**: token-overlap answer-quality metrics.
- **Retrieval hit rate**: share of answerable questions with expected evidence in retrieved memories.
- **Mean retrieved**: average candidate count returned per question; compare it with hit rate to measure retrieval selectivity.
- **Memories stored**, **mean search latency**, and **ingest time**.
- **Wilson 95% intervals** for accuracy and retrieval hit rate.

### Evidence quality and cost

The existing hit rate counts a match on any `evidence` phrase. **Complete evidence** requires every phrase across the retrieved memories. A question can supply `evidenceGroups` to define alternatives for that second metric. Each group must match at least one phrase. **Stale exposure** counts a question when the returned text includes any `staleEvidence` phrase, even alongside the correction. These checks use case-insensitive substrings and can miss paraphrases or flag a historical mention.

```json
{
  "evidence": ["April 21", "West Europe"],
  "evidenceGroups": [["April 21", "21 April"], ["West Europe"]],
  "staleEvidence": ["still scheduled for April 14"]
}
```

Complete evidence excludes adversarial and unannotated questions. Stale exposure uses only questions with stale annotations. The bundled longitudinal dataset has 32 questions eligible for complete evidence and two for stale exposure. JSON reports include each question's scores. Use the same dataset, top K and scenario when comparing runs.

Retrieved words count whitespace-separated words across returned memories. Token totals sum provider-reported usage across all answer and judge calls and exclude ingestion, embeddings and reranking. The total is unavailable when any usage count is missing or in retrieval-only mode.

### Local agent checks

Four deterministic checks cover evidence scoring, simulated export completion across runs, selective forgetting after replay and event-time recall with 0, 60 and 256 distractors. The export simulation uses a fixed tool rule and logs three new outcomes after one success and one failure. The forgetting check also verifies history removal and survival of an unrelated control. Each search size reports three probes and median latency. The suite checks correctness only, since timings vary by machine. Capability failures and scenario exceptions make the harness return a nonzero exit code.

The capability suite covers CRUD, raw and conversation ingestion, batching, deduplication, identity scopes, nested metadata filters, paging, bulk deletion, hybrid and batch search, score explanations, expiration, retention, event-time retrieval, point-in-time reads, rollback, consolidation verification, behavior retrieval policy, conflict actions, procedural memory, entity and graph lifecycle, admission gates, deferred trajectory extraction, image memory, and reset semantics.

Provider-specific integrations that cannot be validated without credentials, local models, external processes, or databases are reported as **SKIP** with a reason. A skip is not treated as a pass.

## Scenarios

`--list` prints the current matrix.

| Scenario | What it varies |
| --- | --- |
| `baseline` | LLM extraction, hybrid search, and deduplication |
| `realistic-long-haul` | Recency bias and a 90-day freshness window |
| `stale-forget` | Retention pruning, recency bias, and a 60-day freshness window |
| `no-hybrid` | Semantic vector search only |
| `llm-rerank` | Adds `LlmReranker` |
| `conflict-resolution` | Adds structured ADD/UPDATE/DELETE/NONE decisions |
| `no-dedup` | Disables deduplication |
| `infer-off` | Stores raw messages without LLM extraction |
| `adaptive` | Opt-in adaptive candidate fusion on raw messages without graph traversal. Compare with `infer-off`. |
| `strict-threshold` | Raises the search threshold to 0.3 |
| `event-time` | Opt-in session-dated ingestion and confidence-gated temporal filtering; use with `evaldataset.temporal.json` |
| `behavior-dreaming` | Dreaming behavior |
| `behavior-random-thoughts` | Random-thoughts behavior |
| `behavior-personal-memory` | Persona-shaped first-person memory |

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- An OpenAI-compatible API key for the live quality matrix

`--self-test` and `--validate-dataset` do not require credentials or Docker.

## Configure live mode

```powershell
Copy-Item .\evaluation\MagiCore.Evaluation\evalconfig.example.yaml .\evaluation\MagiCore.Evaluation\evalconfig.local.yaml
```

Add the API key to `evalconfig.local.yaml`, which is ignored by Git. The judge defaults to the chat model; configure a separate model for independent judging when appropriate. Embedding dimensions must match the selected embedding model.

## Run

```powershell
# Deterministic feature checks plus retrieval-only quality check
dotnet run --project .\evaluation\MagiCore.Evaluation\MagiCore.Evaluation.csproj -- --self-test

# Compare ordinary and adaptive retrieval on the same raw messages
dotnet run --project .\evaluation\MagiCore.Evaluation -c Release -- --self-test --scenario infer-off,adaptive

# Full capability and model-judged quality matrix
dotnet run --project .\evaluation\MagiCore.Evaluation\MagiCore.Evaluation.csproj

# A subset of quality scenarios
dotnet run --project .\evaluation\MagiCore.Evaluation\MagiCore.Evaluation.csproj -- --scenario baseline,llm-rerank

# Validate the bundled default dataset
dotnet run --project .\evaluation\MagiCore.Evaluation\MagiCore.Evaluation.csproj -- --validate-dataset

# Validate or run a custom dataset using evaldataset.realworld.json as the schema
dotnet run --project .\evaluation\MagiCore.Evaluation\MagiCore.Evaluation.csproj -- --dataset .\path\to\dataset.json --validate-dataset
dotnet run --project .\evaluation\MagiCore.Evaluation\MagiCore.Evaluation.csproj -- --dataset .\path\to\dataset.json

# List scenarios
dotnet run --project .\evaluation\MagiCore.Evaluation\MagiCore.Evaluation.csproj -- --list
```

Reports are written as JSON and Markdown to the configured `resultsDirectory`. With the example configuration, this is `results/` relative to the working directory. Each scenario uses its own reset in-memory VectorData collection and scenario-scoped user IDs.

## Evaluate event-time retrieval

The default longitudinal matrix remains unchanged for comparison with published results. The `event-time` scenario is opt-in because it is designed for questions containing explicit ISO dates or years and should be compared on the dedicated cross-year dataset.

```powershell
# Validate the dedicated dataset
dotnet run --project .\evaluation\MagiCore.Evaluation\MagiCore.Evaluation.csproj --configuration Release -- --dataset .\evaluation\MagiCore.Evaluation\evaldataset.temporal.json --validate-dataset

# Deterministic baseline-versus-event-time retrieval comparison
dotnet run --project .\evaluation\MagiCore.Evaluation\MagiCore.Evaluation.csproj --configuration Release -- --self-test --dataset .\evaluation\MagiCore.Evaluation\evaldataset.temporal.json --scenario baseline,event-time

# Model-judged comparison using evalconfig.local.yaml
dotnet run --project .\evaluation\MagiCore.Evaluation\MagiCore.Evaluation.csproj --configuration Release -- --dataset .\evaluation\MagiCore.Evaluation\evaldataset.temporal.json --scenario baseline,event-time
```

The event-time scenario parses each session's `yyyy-MM-dd` date into `MemoryAddOptions.ReferenceTime`, enables temporal search, and excludes undated candidates. Compare retrieval hit rate and mean retrieved together: a useful result preserves evidence hits while returning fewer cross-year distractors. Also inspect the exact-date and non-temporal questions in the JSON report to confirm strict filtering and fail-open behavior respectively.

## Interactive graph memory visualizer

Open [`visualizer/index.html`](visualizer/index.html) in a browser or read the [visualizer guide](visualizer/README.md). It can load evaluation JSON reports, compare scenarios and question outcomes, inspect retrieved memories, and explore knowledge-graph views.

## Cost and interpretation

- A full default run can make more than 1,000 model calls. Use `--scenario` while iterating.
- LLM extraction and judging are not deterministic; rerun before interpreting small differences.
- The fixed fictional corpus supports regression and comparative evaluation, not claims of production performance.
- Wilson intervals describe question-sampling uncertainty only; they do not capture model, provider, prompt, or run-to-run variance.

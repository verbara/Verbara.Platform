# Measurement plan: rescue-callback-follows-the-dial-outcome (frozen before any run)

Task 3.5 of OpenSpec change `rescue-callback-follows-the-dial-outcome`: the store-cost ABAB that the Platform
`openspec/config.yaml` hot-path rule owes, because tasks 1.6-1.8 and 2.5 edit `PostgresConversationStore.cs`, which
`ConversationClaimCostBench` covers through `AddPostgresStorage`. This file is committed before any benchmark of the
change runs, and it is not edited after. Bytes decide and time informs. Every run goes under
`verbara-meta/scripts/xr-heavy-lock.sh --quiet`.

The text between the two markers is the plan. Every run records its sha256. Re-check it before a run:

    awk '/^<!-- frozen-plan:begin -->$/{f=1;next} /^<!-- frozen-plan:end -->$/{f=0} f' \
      tests/Verbara.Platform.Benchmarks/Predictions/rescue-callback-follows-the-dial-outcome.md | sha256sum

<!-- frozen-plan:begin -->
  - **S-1, M-cost ABAB.** `ConversationClaimCostBench`, six operations, interleaved A/B/A/B.
    - *A* is `v2.45.0`, the latest Platform release tag before the branch (its `git archive`, with this commit's
      `ConversationClaimCostBench.cs` copied in unchanged and nothing else). *B* is the branch commit that carries this
      plan's benchmark code (its `git archive`). Both run on one fixed .NET SDK and ISA, recorded in the run, against
      one Postgres 18 container on loopback that every run recreates its database in.
    - *Operations.* The four existing ones, unchanged: `Inbound`, `Reply`, `InboundPublish`, `Save`. Two new ones:
      - `CountActiveWork`: `IConversationStore.CountActiveWorkAsync` (an API present at A and B) for the agent
        `bench-agent`. The statement this change edits that a caller runs per request (pause request, `/me`, the drain
        sweep). The seeded conversation is owned by no agent (the seed only moves it to Active), so the setup inserts
        two rows owned by `bench-agent` on another contact: one `Active`, one `WrapUp`, both with `{}` metadata, so
        B's two JSON predicates are evaluated on the `WrapUp` row. The setup checks the count is 2 at A and at B. The
        rows of the four existing operations are not touched.
      - `RescueCancelLookup`: the extra indexed `SELECT` of task 2.5,
        `IConversationStore.FindOpenOutsideRescueChainAsync(tenant, seeded contact, seeded conversation)`, which the
        rescue worker runs once per due call (not per sweep, not per request). The method does not exist at A, so the
        same file binds it once in `GlobalSetup` by name; at A the operation returns a completed task, so A is the
        "no statement" baseline and B − A is the whole cost of the added statement. The setup checks that B returns
        null (the seeded contact has no conversation outside the chain: the common path, no cancel).
    - *Prediction.* `Inbound`, `Reply`, `InboundPublish` and `Save`: B within 0.5 KiB and 0.2 ms of A per op (none
      of them runs a statement this change adds or edits; `SaveSql` is unchanged). `CountActiveWork`: B allocates
      within 0.5 KiB of A and its median is within 0.2 ms (two more JSON predicates on an owner-scoped,
      state-filtered count). `RescueCancelLookup`: B − A between 0.5 KiB and 8 KiB per op (one `NpgsqlCommand` with
      four parameters and one scalar read) and between 0.05 ms and 1 ms (one loopback round trip).
    - *Flip rule (bytes decide, time informs).* On any of the five operations present at both A and B: both B runs
      allocate more than A's larger run by more than 4 KiB or 15 % → stop, record it, and return D10/D11 to review
      before the PR. On `RescueCancelLookup` (A is the empty baseline, so a percentage means nothing): both B runs
      allocate more than 16 KiB per op over A's larger run, or both B medians exceed A's larger median by more than
      2 ms → stop, record it, and return D7 to review before the PR. On any operation, a time delta above 1 ms on
      loopback (outside the `RescueCancelLookup` round trip it predicts) is recorded and raised to the operator and
      does not stop the change alone. A result inside the prediction is recorded and changes nothing.
    - *Control, run first.* B built with `AUDIENCE_COST_CONTROL=true` in the environment: `AudienceCostControlStore.cs`
      wraps the store so `SaveAsync`, `CountActiveWorkAsync` and `FindOpenOutsideRescueChainAsync` each run twice.
      `Save`, `CountActiveWork` and `RescueCancelLookup` must each show added bytes per op over B1 of at least half of
      B1's own bytes for that operation (about one more call). An operation whose control does not show its bytes is void and
      concludes nothing; if `Save`'s does not show, the whole ABAB is void. `Inbound`, `Reply` and `InboundPublish`
      under the control are recorded and not judged.
    - *Order.* One lock hold: control, then A1, B1, A2, B2. Results per run: bytes/op and median per operation,
      pasted in `tasks.md` 3.5 and recorded in the campaign row.
    - *Not concluded here.* That the `RescueCancelLookup` plan uses `idx_conversations_contact`: the seeded table holds
      a handful of rows, where the planner may read them all. The index claim stays the store's comment (class L).
<!-- frozen-plan:end -->

## Re-run after review (2026-12-23, appended; the frozen text above is unchanged)

The first ABAB (run 2026-12-23, plan sha256 `19d681ad…b135`, B = `5810dc31`) tripped the flip rule on
`CountActiveWork`: both B runs allocated 5048/5047 B against A's 4096 B, +952 B = +23.2 %, over 15 %. The review the
rule asks for (D10) found the cost in how the statement was bound, not in what it means: B bound a fifth, typed
parameter (`WrapUpState`) and carried two `COALESCE(metadata->>'…', '') = 'true'` tests.

Code change, commit `04c41896` (`perf(rescue): bind no WrapUp parameter in CountActiveWorkAsync`): the statement is
one `static readonly` string, built once per process; the WrapUp state is the literal `20` from
`(int)ConversationState.WrapUp`, not a bound parameter; the "taken by the rescue" test is
`metadata @> '{"callbackRescueTaken":"true"}' OR metadata @> '{"callbackStuck":"true"}'`. Same meaning: `metadata`
is JSONB NOT NULL and holds a serialized `IReadOnlyDictionary<string, string>`, so every value is a JSON string and
containment holds exactly when the `COALESCE` form did; containment on a NOT NULL column never reads NULL inside the
`NOT`. `ListExpiredWrapUpAsync` and `TryTimeoutCloseWrapUpAsync` keep their predicate. The store contract tests
(`WrapUpOwnershipStoreContract`, InMemory and Postgres) pass unchanged.

The re-run keeps the frozen plan as written: the same six operations, predictions, flip rule, control and order (one
`xr-heavy-lock.sh --quiet` hold: control, A1, B1, A2, B2; A = `v2.45.0` with B's `ConversationClaimCostBench.cs`
copied in). Only B moves: B is the `git archive` of the commit that adds this section (on `04c41896`). Every run
records the plan sha256, which this section does not change (it lies outside the markers).

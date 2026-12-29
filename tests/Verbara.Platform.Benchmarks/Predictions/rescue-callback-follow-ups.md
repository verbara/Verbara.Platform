# Measurement plan: rescue-callback-follow-ups (frozen before any run)

Task 3.4 of OpenSpec change `rescue-callback-follow-ups`: the store-cost ABAB that the Platform `openspec/config.yaml`
hot-path rule owes, because task 1.4 edits `PostgresConversationStore.cs`, which `ConversationClaimCostBench` covers.
This file is committed before any run of the ABAB, and the text between the markers is not edited after. Bytes decide
and time informs. The whole run is one hold of `verbara-meta/scripts/xr-heavy-lock.sh --quiet`.

The text between the two markers is the plan. Every run records its sha256. Re-check it before a run:

    awk '/^<!-- frozen-plan:begin -->$/{f=1;next} /^<!-- frozen-plan:end -->$/{f=0} f' \
      tests/Verbara.Platform.Benchmarks/Predictions/rescue-callback-follow-ups.md | sha256sum

<!-- frozen-plan:begin -->
  - **Store-cost ABAB.** `ConversationClaimCostBench`, six operations, interleaved A/B/A/B.
    - *A* is `v2.45.0` (`bc525487ddbbd999fb6f40a9a109ae5f04be838b`), the latest Platform release tag before the branch
      (fork point `f3870c16`): its `git archive`, with B's `ConversationClaimCostBench.cs` copied in unchanged and
      nothing else. *B* is the branch head, a commit that contains this plan (its `git archive`). The run names B.
    - *Fixed environment.* .NET SDK 10.0.405. ISA, as BenchmarkDotNet prints it:
      `AVX-512F+CD+BW+DQ+VL+VBMI,AES,BMI1,BMI2,FMA,LZCNT,PCLMUL,POPCNT,AvxVnni VectorSize=256`. One container of
      `postgres@sha256:160c9d77c84f677c94b26bd4756374f9e5a482a2d225b727776e4d8ad864bf58` (18.7) on loopback, in which
      every run recreates its database. BenchmarkDotNet's default job. These are the predecessor's values
      (`rescue-callback-follows-the-dial-outcome`, task 3.5).
    - *Operations.* `Inbound`, `Reply`, `InboundPublish`, `Save`, `CountActiveWork`, `RescueCancelLookup`.
      `RescueCancelLookup` is the only one that runs the edited statement
      (`IConversationStore.FindOpenOutsideRescueChainAsync`, which the rescue worker runs once per due call).
    - *State of `RescueCancelLookup` at A: absent.* The method is not in the tree of `v2.45.0`; #834 (`f3870c16`), which
      is not in that tag, added it. So at A the operation is a completed task, the empty baseline, and B − A is the
      whole lookup, not only what this change adds to it. The setup prints the shape it bound: `absent` at A, `new` at
      B.
    - *What else B − A holds.* (1) The adapter of task 1.6, B only: one projection await and one delegate call per op,
      no reflection per op. It is part of B − A, small next to the 0.5-8 KiB band, and is not subtracted. (2) Every
      other change between `v2.45.0` and B, #834 included. The predecessor measured #834's own part on the first five
      (re-run of 2026-12-23): `CountActiveWork` 4096 → 4328 B (+232 B); the other four between −49 and +14 B per pair.
    - *Prediction.* `Inbound`, `Reply`, `InboundPublish`, `Save` and `CountActiveWork`: B within 0.5 KiB and 0.2 ms of A
      per op (none runs the edited lookup). `RescueCancelLookup`: B − A between 0.5 KiB and 8 KiB and between 0.05 ms
      and 1 ms per op. For reference, the predecessor's lookup read 4399 B and 0.089 ms in both B runs of its re-run,
      with four parameters. The statement of this change binds six (`TenantId`, `ContactId`, `OriginalId`, `DroppedAt`,
      `NotServedStates`, `AwaitingAgentStates`); task 3.4 says five, and its band is kept as written. The seeded contact
      has no row to return, so the read of the two result columns is not exercised.
    - *Flip rule (bytes decide, time informs).*
      - F1, on `Inbound`, `Reply`, `InboundPublish`, `Save` and `CountActiveWork`: both B runs allocate more than A's
        larger run by more than 4 KiB or 15 % → stop and return D1 to review before the PR.
      - F2, on `RescueCancelLookup`: both B runs allocate more than 16 KiB per op over A's larger run, or both B medians
        exceed A's larger median by more than 2 ms → stop and return D1 to review before the PR.
      - R1, on the five operations of F1: a time delta above 1 ms is recorded and raised to the operator. It does not
        stop the change alone.
      - Task 3.4's other pair for `RescueCancelLookup` (A `old`: predicted within 1 KiB and 0.5 ms, judged by F1 and R1)
        does not apply here, because A is `absent`. An A of that shape needs a new plan.
    - *How the result is read.* From BenchmarkDotNet's JSON: `Memory.BytesAllocatedPerOperation` and
      `Statistics.Median`. 1 KiB = 1024 B. A flip rule compares each of B1 and B2 with the larger of A1 and A2, and
      fires only if both pass the limit. The prediction and R1 are read pair by pair, B1 − A1 and B2 − A2, and one pair
      is enough. A result inside the prediction changes nothing. A result outside it that trips no flip rule is
      recorded as outside, and does not stop the change. The predecessor's `Reply` moved by +0.230, +0.239 and
      −0.280 ms in single pairs with no edited statement in its path, so such a delta alone
      does not show a cost of this change; it is recorded as outside the prediction all the same.
    - *Control, run first* (the predecessor's; task 3.4 does not list it, and it decides validity only). B built with
      `AUDIENCE_COST_CONTROL=true`, so `SaveAsync`, `CountActiveWorkAsync` and `FindOpenOutsideRescueChainAsync` each
      run twice. `Save`, `CountActiveWork` and `RescueCancelLookup` must each show added bytes over B1 of at least half
      of B1's own bytes. An operation whose control does not show them is void and concludes nothing; if `Save`'s does
      not, the whole ABAB is void. The other three are recorded under the control and not judged.
    - *Order.* One `--quiet` lock hold: both builds, a dry smoke of A and of B (unscored, setup checks only), control,
      A1, B1, A2, B2.
    - *What invalidates a run.* Any of: this plan is not in B's tree or its sha256 differs; a build or a run ends with a
      code other than 0; a run, an operation or a figure is missing; the SDK, ISA, runtime, processor or Postgres digest
      is not the fixed one or differs between runs; A1 and A2, or control, B1 and B2, are not of the same commit; the
      bound shape is not `absent` at A and `new` at B; the control's line is missing from the control log or present in
      another; the order differs; a raw file no longer matches its recorded sha256. An invalid ABAB concludes nothing
      and is repeated whole, never patched with one more run. The invalid results are kept and named.
    - *Not concluded here.* That the lookup uses `idx_conversations_contact` (the seeded table holds a handful of rows;
      `PostgresRescueCancelLookupPlanTests` reads the plan), and the cost of this change's statement against #834's.
<!-- frozen-plan:end -->

---
id: DF-SDE-2026-0032
title: Missing evidence, unknown names and disputed transitions block instead of passing silently
status: draft
type: decision-record
created: 2026-12-29
updated: 2026-12-29
tags: [execution, evaluator, obligations, contracts, consensus, construction]
supersedes: []
superseded_by: []
related_documents:
  - docs/architecture/execution-governance.md
  - docs/architecture/construction-plan-consensus.md
  - docs/architecture/document-persistence.md
  - docs/architecture/ordo-decision-events.md
  - src/Ordo.Core/Execution.fs
  - src/Ordo.Core/Transition.fs
  - src/Ordo.Core/ExecutionContract.fs
  - src/Ordo.Core/ConstructionPlanDispute.fs
  - src/Ordo.Core/ResourcePath.fs
provenance:
  contributions:
    EXE-20261229T072407654Z-5cf1af5d:
      operations: [created]
      at: 2026-12-29T07:24:07Z
      actor:
        kind: agent
        id: anthropic/claude-code
        provider: anthropic
        model: unknown
        runtime: claude-code
      reason: "Block on missing evidence, unknown names and disputed transitions"
---

# Context

A review found places where something missing was treated as something good:
- an execution that declared an evaluator could complete with no verdict;
- a transition was allowed when a required obligation was left out of its
  context, although the same obligation, supplied open, refused it;
- a contract could name a transition that does not exist in `humanOnly`, and
  the transition its author meant stayed open to agents;
- a combined plan dropped a disputed transition, and generated code then
  refused the pair as if someone had decided that.

# Decision

The owner approved these three rules. An agent chose the details under each.

1. **Missing evidence blocks.** An execution that declares an evaluator cannot
   complete until there is a current passing verdict. A transition is refused
   when an obligation it requires was not supplied. Each refusal names what is
   missing and says what to do.
2. **Unknown transition names are refused.** The host passes the names it
   knows. Ordo's own names are always known.
3. **A disputed transition refuses the combined plan** until the dispute is
   settled. The refusal names the pairs and the drafts. Generated code never
   turns a dispute into a refusal code.

Details chosen by the agent:

- `UnsatisfiedObligation` covers a missing record as well as an open one, so
  hosts that match on `TransitionFailure` keep compiling.
  `Transition.obligationReasons` tells them apart.
- Host names are passed through new functions, `ExecutionContract.parseWith`
  and `fromJsonWith`. `parse` and `fromJson` keep their signatures and know
  only Ordo's names.
- Two drafts that leave a pair undecided with different questions dispute it.
  A pair refused explicitly by one draft and by the pair rule in another is not
  disputed. Refusal codes are disputed only when the combined plan would report
  a code that a refusing draft did not give.
- An execution whose evaluator cannot run is left by abandoning it. There is no
  waiver, because a waiver would be a way to complete without a verdict.

Corrections made with it, which are defects rather than new rules:

- One path normalization, `ResourcePath`, serves evaluator references,
  boundary patterns and observed changes. An evaluator reference that names
  nothing definite is refused in a contract. Wildcards match `..` when they
  protect and not when they admit.
- Generated `reconcile` for documents no longer discards pending or unsaved
  work when asked about another save. The emitted text changed, so vocabulary 7
  now selects generator `ordo.construction/7.1`.
- A decision event with an unknown decision id is uncorrelated. It is no longer
  credited to decisions that share its packet or work item.

This amends DF-SDE-2026-0021, item 2: for a transition, a structural
disagreement now refuses the combined plan instead of leaving the operation
out.

# Alternatives

- **Add a new `TransitionFailure` case for a missing obligation.** Rejected: it
  would break every exhaustive match, and both cases mean "not settled".
- **Accept unknown names with a warning.** Rejected: the intended transition
  would still be unprotected.
- **Keep the combined plan and mark the disputed pair undecided.** Rejected by
  the approved rule. It would also write a transition state no draft proposed.

# Consequences

- The rules change published behavior, so by `docs/releasing.md` the next
  release is a major version. Hosts that keep their own copy of the completion
  rule must update it.
- `ContractError` and `ConsensusRefusal` have new cases. A host that matches
  every case gets a warning, or an error where warnings are errors.
- Hosts with transitions of their own must pass their names, or contracts
  that name them are refused.

# Limits

- A verdict names the evaluator, not the execution or the candidate revision.
  "Current" therefore means "for the evaluator as declared now": a pass from
  before a later edit, or from another execution, still counts. The host must
  record verdicts only for the candidate it evaluated.
- An evaluator reference to a directory protects nothing inside it.
- `ExecutionEnvelope.create` and `EvaluatorIdentity.create` do not refuse a
  reference that names nothing definite. Only the contract reader does.
- Other disputed constructs, such as invariants and capability bindings, are
  still left out of the combined plan and recorded as open questions.
- Paths are compared as text. Symbolic links, case-insensitive file systems and
  absolute paths remain the host's responsibility.
- `ExecutionEnvelope.withHumanOnly` does not check names.
- The tests use synthetic data only.

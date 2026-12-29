/// Evidence that is missing blocks, exactly as evidence that is bad does
/// (DF-SDE-2026-0032): completion needs the declared evaluator's verdict, and
/// a transition needs every obligation it requires to be supplied.
module Ordo.Tests.MissingEvidenceTests

open System
open Xunit
open Ordo.Core.Identifiers
open Ordo.Core.Json
open Ordo.Core.Capability
open Ordo.Core.Obligation
open Ordo.Core.Policy
open Ordo.Core.StateIdentity
open Ordo.Core.Transition
open Ordo.Core.ExecutionRole
open Ordo.Core.Evaluator
open Ordo.Core.MutationBoundary
open Ordo.Core.Authorization
open Ordo.Core.Execution

let private ok result = match result with Ok value -> value | Error error -> failwithf "unexpected error %A" error
let private t0 = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)

// ---------------------------------------------------------------- completion

let private agent = { Id = ok (ActorId.create "agent-1"); Kind = Agent; Provider = None; Model = None; Runtime = None }
let private human = { agent with Id = ok (ActorId.create "person-1"); Kind = Human }

let private evaluatorWith digest =
    EvaluatorIdentity.create [ { EvaluatorInput.Kind = GateCode; Reference = "scripts/gate.sh"; Digest = digest } ] |> ok

let private evaluator = evaluatorWith "sha256:1"

let private snapshot declared verification =
    let envelope =
        ExecutionEnvelope.create
            (ok (ExecutionId.create "EXE-1")) (ok (WorkItemId.create "W-1")) agent
            (RoleAuthority.defaultFor Implementation) "abc" MutationBoundary.empty declared t0
        |> ok

    { Envelope = envelope
      Ledger = StepLedger.empty envelope.Id
      ScopeEffects = []
      Verification = verification
      Policy = AuthorizationPolicy.permissive }

let private find action snapshot actor =
    LegalActions.compute snapshot actor |> List.find (fun a -> a.Action = action)

[<Fact>]
let ``an execution that declares an evaluator cannot complete without a verdict, whoever asks`` () =
    for actor in [ agent; human ] do
        let complete = find Complete (snapshot (Some evaluator) None) actor
        Assert.False complete.Available
        let reason = Assert.Single complete.Reasons
        // What is missing, and what to do about it.
        Assert.Contains("no verdict is recorded", reason)
        Assert.Contains("run the evaluator", reason)
        Assert.Contains("abandon", reason)

[<Fact>]
let ``only a current passing verdict completes`` () =
    let judged at verdict = Some(Evaluation.judge evaluator at verdict)
    let available verification = (find Complete (snapshot (Some evaluator) verification) agent).Available
    Assert.True(available (judged (Ok evaluator) VerdictPassed))
    Assert.False(available (judged (Ok evaluator) (VerdictFailed "red")))
    Assert.False(available (judged (Ok(evaluatorWith "sha256:2")) VerdictPassed))
    Assert.False(available (judged (Error "the gate did not start") VerdictPassed))
    let earlier = evaluatorWith "sha256:0"
    Assert.False(available (Some(Evaluation.judge earlier (Ok earlier) VerdictPassed)))

[<Fact>]
let ``a failed and a stale verdict say what to do next`` () =
    let reason at verdict = (find Complete (snapshot (Some evaluator) (Some(Evaluation.judge evaluator at verdict))) agent).Reasons |> Assert.Single
    let failed = reason (Ok evaluator) (VerdictFailed "red")
    Assert.StartsWith("verification failed: red", failed)
    Assert.Contains("evaluate again", failed)
    let stale = reason (Ok(evaluatorWith "sha256:2")) VerdictPassed
    Assert.StartsWith("verification is stale or its evaluator changed", stale)
    Assert.Contains("evaluate again", stale)
    Assert.Contains("start a new execution", stale)

[<Fact>]
let ``an execution without an evaluator still completes without a verdict`` () =
    Assert.True((find Complete (snapshot None None) agent).Available)

[<Fact>]
let ``an execution whose evaluator cannot run can always be abandoned`` () =
    Assert.True((find Abandon (snapshot (Some evaluator) None) agent).Available)

// --------------------------------------------------------------- obligations

let private obligationId text = ok (ObligationId.create text)
let private deploy = obligationId "reconcile-deploy-42"
let private review = obligationId "review-7"
let private state = StateSnapshot.take (ok (StateViewSchema.create "test" 1)) t0 (JString "current")
let private requirement = TransitionRequirement.create "publish" |> TransitionRequirement.requiringObligations [ deploy; review ]

let private context obligations =
    { CurrentState = state
      FormedAgainst = state.Fingerprint
      Held = CapabilitySet.empty
      Available = []
      Obligations = obligations
      Policy = { Id = ok (PolicyId.create "p"); Version = ok (PolicyVersion.create 1); Experimental = false }, PolicyAllows
      Now = t0 }

let private opened id = Obligation.create id (HumanReview "check") t0
let private settled id = opened id |> Obligation.satisfy "seen" t0

let private refusal obligations =
    match Transition.evaluate requirement (context obligations) with
    | TransitionRefused failures -> failures
    | other -> failwithf "expected a refusal, got %A" other

[<Fact>]
let ``a required obligation that was not supplied refuses the transition and is named`` () =
    Assert.Equal<TransitionFailure list>([ UnsatisfiedObligation [ deploy; review ] ], refusal [])
    Assert.Equal<TransitionFailure list>([ UnsatisfiedObligation [ review ] ], refusal [ settled deploy ])
    // An unrelated record does not stand in for the required one.
    Assert.Equal<TransitionFailure list>([ UnsatisfiedObligation [ review ] ], refusal [ settled deploy; settled (obligationId "other") ])

[<Fact>]
let ``supplying every required obligation, settled, allows the transition`` () =
    match Transition.evaluate requirement (context [ settled deploy; settled review ]) with
    | TransitionAllowed _ -> ()
    | other -> failwithf "expected the transition to be allowed, got %A" other
    Assert.Empty(Transition.obligationReasons requirement (context [ settled deploy; settled review ]))

[<Fact>]
let ``the reasons tell a missing record from an open and a blocked one and say what to do`` () =
    match Transition.obligationReasons requirement (context [ opened deploy ]) with
    | [ still; missing ] ->
        Assert.Contains("'reconcile-deploy-42' is still open", still)
        Assert.Contains("'review-7' is required but was not supplied", missing)
        Assert.Contains("supply its record", missing)
    | other -> failwithf "unexpected reasons %A" other
    let blocked = opened deploy |> Obligation.block "waiting on the vendor"
    Assert.Contains("waiting on the vendor", Transition.obligationReasons requirement (context [ blocked; settled review ]) |> Assert.Single)

[<Fact>]
let ``an open record is not hidden by a settled one with the same id`` () =
    Assert.Equal<TransitionFailure list>([ UnsatisfiedObligation [ deploy ] ], refusal [ settled deploy; opened deploy; settled review ])

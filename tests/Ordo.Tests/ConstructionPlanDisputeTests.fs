/// A combined plan is refused while its drafts disagree about what one
/// command does in one state (DF-SDE-2026-0032). Before this, dropping the
/// disputed operation let the pair rule refuse the pair, so a dispute became
/// a refusal in generated code. The gate fixture is synthetic test input.
module Ordo.Tests.ConstructionPlanDisputeTests

open System
open System.IO
open Xunit
open Ordo.Core.ConstructionIr
open Ordo.Core.ConstructionIrWire
open Ordo.Core.ConstructionPlan
open Ordo.Core.ConstructionPlanWire
open Ordo.Core.ConstructionPlanDispute
open Ordo.Core.ConstructionPlanConsensus

let private directory =
    let rec find (current: DirectoryInfo) =
        let candidate = Path.Combine(current.FullName, "tests", "fixtures", "construction", "gate-synthetic")
        if Directory.Exists candidate then candidate
        else
            match current.Parent with
            | null -> failwith "gate fixture missing from repository"
            | parent -> find parent
    find (DirectoryInfo AppContext.BaseDirectory)

let private read name = File.ReadAllText(Path.Combine(directory, name))
let private ok label value = match value with Ok x -> x | Error e -> failwithf "%s: %A" label e

let private prepared =
    prepareCohort
        (readManifest (read "source-manifest.json") |> ok "manifest")
        (readBlueprint (read "blueprint.json") |> ok "blueprint")
        "COH-GATE" (Set.singleton "DEC-GATE")
    |> ok "prepare"

let private plan = readPlan (read "plan.v4.json") |> ok "plan"
let private trace = plan.Operations |> List.pick (function DeclarePairRule r -> Some r.Trace | _ -> None)
let private adding operations = { plan with Operations = plan.Operations @ operations }
let private pair state command: PairDraft = { InState = state; OnCommand = command }

let private leads command from target guards =
    DefineTransition
        { TransitionDraft.Command = command; From = from; To = target
          Guards = guards |> List.map (fun g -> { GuardDraft.Name = g; Predicate = ExtensionPredicate }); Trace = trace }

let private undecided state command question = DeclareUndecidedTransition { Pair = pair state command; Question = question; Trace = trace }
let private refuses state command = DefineRefusal { RefusalDraft.Pair = pair state command; Trace = trace }
let private code state command name = AssignRefusalCode { Target = CodeTarget.Pair(pair state command); Code = name; Trace = trace }

let private digestOf draft = validate prepared draft |> ok "draft" |> digest

/// The one dispute, with each draft's number looked up by its digest.
let private disputeOf drafts =
    match combine prepared drafts with
    | Error [ DisputedTransitions([ dispute ], disagreements) ] -> dispute, disagreements
    | Error other -> failwithf "expected one disputed transition, got %A" other
    | Ok result -> failwithf "expected a refusal, got a plan with %A" (result.Disagreements |> List.map _.Label)

let private number drafts draft =
    1 + (drafts |> List.map digestOf |> List.sort |> List.findIndex ((=) (digestOf draft)))

[<Fact>]
let ``a transition one draft proposes and another calls undecided refuses the combined plan`` () =
    let proposes = adding [ leads "Reset" "Open" "Closed" [] ]
    let asks = adding [ undecided "Open" "Reset" "What does Reset do in Open?" ]
    let drafts = [ proposes; asks ]
    let dispute, disagreements = disputeOf drafts
    Assert.Equal(("Open", "Reset"), (dispute.State, dispute.Command))
    Assert.Equal<Set<int list * string>>(
        Set.ofList
            [ [ number drafts proposes ], "it leads to Closed"
              [ number drafts asks ], "it is undecided (\"What does Reset do in Open?\")" ],
        dispute.Positions |> List.map (fun p -> p.Drafts, p.Says) |> Set.ofList)
    // The full disagreement list still reaches the person.
    Assert.Equal<string list>([ "transition:Open/Reset"; "undecided:Open/Reset" ], disagreements |> List.map _.Label)
    let text = describe dispute
    for expected in [ "Reset in state Open"; "draft 1"; "draft 2"; "leads to Closed"; "combine again" ] do
        Assert.Contains(expected, text)

[<Fact>]
let ``two drafts that are undecided in different words refuse the combined plan`` () =
    let one = adding [ undecided "Open" "Reset" "What does Reset do in Open?" ]
    let two = adding [ undecided "Open" "Reset" "May an open gate be reset?" ]
    let dispute, _ = disputeOf [ one; two ]
    Assert.Equal(2, dispute.Positions.Length)
    Assert.All(dispute.Positions, fun p -> Assert.StartsWith("it is undecided", p.Says))

[<Fact>]
let ``every way to disagree about a pair is a dispute`` () =
    let base' = leads "Reset" "Open" "Closed" []
    for other in
        [ []
          [ refuses "Open" "Reset" ]
          [ leads "Reset" "Open" "Jammed" [] ]
          [ leads "Reset" "Open" "Closed" [ "path clear" ] ]
          [ DefineBranchingTransition { Pair = pair "Open" "Reset"; Targets = [ "Closed"; "Jammed" ]; Trace = trace }
            DeclareExtensionInventory { Extension = ExtensionRef.Selection("Open", "Reset"); DecisionPoints = []; Trace = trace } ] ] do
        let dispute, _ = disputeOf [ adding [ base' ]; adding other ]
        Assert.Equal(("Open", "Reset"), (dispute.State, dispute.Command))

[<Fact>]
let ``a third draft that agrees with one side is listed with it and settles nothing`` () =
    let proposes = adding [ leads "Reset" "Open" "Closed" [] ]
    let dispute, _ = disputeOf [ proposes; plan; proposes ]
    Assert.Equal<int list>([ 1; 2 ], dispute.Positions |> List.map _.Drafts.Length |> List.sort)
    Assert.Equal<int list>([ 1; 2; 3 ], dispute.Positions |> List.collect _.Drafts |> List.sort)

[<Fact>]
let ``every disputed pair is reported, and draft order does not matter`` () =
    let one = adding [ leads "Reset" "Open" "Closed" []; undecided "Closed" "Lower" "Lower a closed gate?" ]
    let forward = combine prepared [ one; plan ]
    match forward with
    | Error [ DisputedTransitions(disputes, _) ] ->
        Assert.Equal<(string * string) list>([ "Closed", "Lower"; "Open", "Reset" ], disputes |> List.map (fun d -> d.State, d.Command))
    | other -> failwithf "unexpected %A" other
    Assert.Equal(forward, combine prepared [ plan; one ])

[<Fact>]
let ``a disputed code never falls back to the code for unlisted pairs`` () =
    // Dropping the disputed assignment would have reported NotAccepted, which
    // the first draft did not say.
    let dispute, _ = disputeOf [ adding [ code "Closed" "Lower" "AlreadyOpen" ]; plan ]
    Assert.Equal(("Closed", "Lower"), (dispute.State, dispute.Command))
    Assert.Equal<Set<string>>(
        Set.ofList [ "it is refused with code AlreadyOpen"; "it is refused with code NotAccepted" ],
        dispute.Positions |> List.map _.Says |> Set.ofList)

[<Fact>]
let ``a pair every draft refuses, one explicitly and one by the rule, is not a dispute`` () =
    let explicit = adding [ refuses "Closed" "Lower"; code "Closed" "Lower" "NotAccepted" ]
    match combine prepared [ explicit; plan ] with
    | Ok result ->
        Assert.Equal<string list>([ "codeFor:pair/Closed/Lower"; "refusal:Closed/Lower" ], result.Disagreements |> List.map _.Label)
    | Error refusals -> failwithf "unexpected refusal %A" refusals

[<Fact>]
let ``once every draft says the same, the plan combines`` () =
    let settled = adding [ leads "Reset" "Open" "Closed" [] ]
    let asks = adding [ undecided "Open" "Reset" "What does Reset do in Open?" ]
    for drafts in [ [ settled; settled ]; [ asks; asks ] ] do
        Assert.Empty((combine prepared drafts |> ok "combine").Disagreements)

[<Fact>]
let ``under a rule that leaves unlisted pairs undecided, saying so explicitly is not a dispute`` () =
    let open' (draft: PlanDraft) =
        { draft with
            Operations =
                draft.Operations
                |> List.filter (function AssignRefusalCode { Target = CodeTarget.Unlisted } -> false | DefineRefusalCode { Code = "NotAccepted" } -> false | _ -> true)
                |> List.map (function DeclarePairRule r -> DeclarePairRule { r with Unlisted = UnlistedPairs.Undecided } | other -> other) }
    let asks question = open' (adding [ undecided "Open" "Reset" question ])
    let result = combine prepared [ open' plan; asks "What does Reset do in Open?" ] |> ok "combine"
    Assert.Equal<string list>([ "undecided:Open/Reset" ], result.Disagreements |> List.map _.Label)
    // Two different questions are still a dispute under that rule.
    disputeOf [ asks "What does Reset do in Open?"; asks "May an open gate be reset?" ] |> ignore

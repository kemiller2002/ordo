/// What independent drafts say one command does in one state, and whether
/// they agree (DF-SDE-2026-0032).
///
/// Consensus drops every operation the drafts did not all propose. For a
/// transition that is not neutral: an unlisted pair is refused, by the pair
/// rule or by omission. So a dispute about a pair would become a refusal in
/// generated code. `ConstructionPlanConsensus.combine` refuses such a plan
/// instead, and uses this module to say which pairs and which drafts.
module Ordo.Core.ConstructionPlanDispute

open Ordo.Core.ConstructionPlan

/// One answer to "what does this command do in this state?", and the drafts
/// that gave it, by their consensus number.
type TransitionPosition = { Says: string; Drafts: int list }

/// A (state, command) pair on which drafts gave different answers. Every
/// draft appears in exactly one position.
type DisputedTransition =
    { State: string
      Command: string
      Positions: TransitionPosition list }

/// The dispute as one instruction to a person: the pair, who says what, and
/// what to do.
let describe (dispute: DisputedTransition) : string =
    let drafts numbers =
        match numbers |> List.map string with
        | [ one ] -> "draft " + one
        | many -> "drafts " + String.concat ", " many

    let positions = dispute.Positions |> List.map (fun p -> sprintf "%s: %s" (drafts p.Drafts) p.Says) |> String.concat "; "

    sprintf
        "the drafts disagree about %s in state %s (%s). Decide what it does, make every draft say the same, and combine again"
        dispute.Command dispute.State positions

type private Meaning =
    /// The targets and guards, in canonical words.
    | Leads of string
    | Refuses of code: string option
    /// `None` when the pair rule leaves it undecided without a question.
    | Undecided of question: string option
    /// Vocabularies 1 and 2 have no pair rule; generated code refuses the
    /// pair by omission.
    | Unstated

let private says meaning =
    match meaning with
    | Leads where -> "it leads to " + where
    | Refuses None -> "it is refused"
    | Refuses(Some code) -> "it is refused with code " + code
    | Undecided None -> "it is undecided"
    | Undecided(Some question) -> sprintf "it is undecided (\"%s\")" question
    | Unstated -> "nothing is said, so generated code would refuse it"

let private meaning (w: Workflow) (state: string, command: string) =
    let is (s: SemanticName) (c: SemanticName) = s.Key = state && c.Key = command
    let keys (names: SemanticName list) = names |> List.map _.Key |> List.sort |> String.concat ", "

    let code explicitly =
        let assigned matches = w.CodeAssignments |> List.tryFind (fun a -> matches a.Target) |> Option.map _.Code.Key

        assigned (function CodeSubject.Pair(s, c) -> is s c | _ -> false)
        |> Option.orElseWith (fun () -> if explicitly then None else assigned ((=) CodeSubject.Unlisted))

    let explicitly =
        [ yield!
              w.Transitions
              |> List.filter (fun t -> is t.From t.Command)
              |> List.map (fun t -> Leads(t.To.Key + (if List.isEmpty t.Guards then "" else " guarded by " + keys (t.Guards |> List.map _.Name))))
          yield!
              w.BranchingTransitions
              |> List.filter (fun b -> is b.InState b.OnCommand)
              |> List.map (fun b -> Leads("one of " + keys b.Targets))
          if w.Refusals |> List.exists (fun r -> is r.InState r.OnCommand) then Refuses(code true)
          yield!
              w.UndecidedTransitions
              |> List.filter (fun u -> is u.InState u.OnCommand)
              |> List.map (fun u -> Undecided(Some u.Question)) ]

    let terminal = w.States |> List.exists (fun s -> s.Name.Key = state && s.Role = Terminal)

    match explicitly, w.PairRule with
    | stated :: _, _ -> stated
    | [], None -> Unstated
    | [], Some(UnlistedPairs.Undecided, _) when not terminal -> Undecided None
    | [], Some _ -> Refuses(code false)

/// Whether the drafts give one answer. A refusal is one answer whether it is
/// explicit or implied by the rule, and so is "undecided"; two different
/// questions are two answers.
let private agree (meanings: Meaning list) =
    let answers = meanings |> List.map (function Refuses _ -> Refuses None | other -> other) |> List.distinct

    match answers with
    | [ _ ] -> true
    | [ Undecided None; Undecided(Some _) ]
    | [ Undecided(Some _); Undecided None ] -> true
    | _ -> false

/// Whether the combined plan would report a refusal code that a refusing
/// draft did not give: the disputed code was dropped and the code for
/// unlisted pairs would take its place.
let private inventsCode combined (meanings: Meaning list) =
    match combined with
    | Refuses(Some _ as code) -> meanings |> List.exists (function Refuses other -> other <> code | _ -> false)
    | _ -> false

/// Every pair the numbered drafts dispute, in state and command order.
let internal find (combined: ValidatedPlan) (drafts: (int * ValidatedPlan) list) : DisputedTransition list =
    let workflow plan = (ConstructionPlan.view plan).Workflow
    let numbered = drafts |> List.map (fun (index, plan) -> index, workflow plan)
    let every select = numbered |> List.collect (snd >> select) |> List.map (fun (n: SemanticName) -> n.Key) |> List.distinct |> List.sort

    [ for state in every (_.States >> List.map _.Name) do
          for command in every _.Commands do
              let held = numbered |> List.map (fun (index, w) -> index, meaning w (state, command))
              let meanings = held |> List.map snd

              if not (agree meanings) || inventsCode (meaning (workflow combined) (state, command)) meanings then
                  { State = state
                    Command = command
                    Positions =
                      held
                      |> List.groupBy snd
                      |> List.map (fun (m, group) -> { Says = says m; Drafts = group |> List.map fst |> List.sort })
                      |> List.sortBy _.Drafts } ]

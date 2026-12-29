/// `ordo.execution-contract/1`: the governing contract a host such as Praxis
/// reads before it creates an execution (ORDO-CORE-PACKAGE).
module Ordo.Tests.ExecutionContractTests

open Xunit
open Ordo.Core.ExecutionRole
open Ordo.Core.Evaluator
open Ordo.Core.MutationBoundary
open Ordo.Core.Execution
open Ordo.Core.ExecutionContract

let private valid =
    """{
  "schema": "ordo.execution-contract/1",
  "role": "implementation",
  "boundary": {
    "scopes": ["feature:checkout"],
    "projections": [{ "scope": "feature:checkout", "patterns": ["src/checkout/**"] }],
    "evaluatorReferences": ["tests/acceptance/**"]
  },
  "evaluator": [
    { "kind": "gate-code", "reference": "scripts/gate.sh" },
    { "kind": "configuration", "reference": "gate.json" }
  ],
  "humanOnly": ["execution.complete"]
}"""

let private refused (text: string) =
    match ExecutionContract.parse text with
    | Ok contract -> failwithf "expected a refusal, got %A" contract
    | Error error -> error

[<Fact>]
let ``a valid contract supplies the role, boundary, evaluator closure and human-only transitions`` () =
    match ExecutionContract.parse valid with
    | Error error -> failwith (ContractError.describe error)
    | Ok contract ->
        Assert.Equal(Implementation, contract.Role)
        Assert.Equal<SemanticScope list>([ Feature "checkout" ], contract.Boundary.Scopes)
        Assert.Equal<string list>([ "execution.complete" ], contract.HumanOnly)
        Assert.Equal(2, contract.Evaluator.Length)
        // The evaluator closure is evaluation authority and never writable.
        Assert.Equal<string list>(
            [ "tests/acceptance/**"; "scripts/gate.sh"; "gate.json" ],
            contract.Boundary.EvaluatorReferences
        )
        Assert.Equal(EvaluatorAuthorityMutation, MutationBoundary.classify contract.Boundary "scripts/gate.sh")

[<Fact>]
let ``the contract's authority is Ordo's role matrix`` () =
    for role in [ Specification; Implementation; Verification; Review; Integration; Administration ] do
        let text = valid.Replace("\"implementation\"", $"\"{ExecutionRole.toWire role}\"")

        match ExecutionContract.parse text with
        | Error error -> failwith (ContractError.describe error)
        | Ok contract -> Assert.Equal(RoleAuthority.defaultFor role, ExecutionContract.authority contract)

[<Fact>]
let ``the evaluator identity is built from host-observed digests and refuses an unobserved input`` () =
    match ExecutionContract.parse valid with
    | Error error -> failwith (ContractError.describe error)
    | Ok contract ->
        let observed = Map [ "scripts/gate.sh", "sha256:aa"; "gate.json", "sha256:bb" ]

        match ExecutionContract.evaluatorIdentity (fun r -> Map.tryFind r observed) contract with
        | Error error -> failwithf "%A" error
        | Ok identity -> Assert.StartsWith("sha256:", EvaluatorIdentity.fingerprint identity)

        Assert.Equal(
            Error(InputWithoutDigest "gate.json"),
            ExecutionContract.evaluatorIdentity (fun r -> if r = "gate.json" then None else Some "sha256:aa") contract
            |> Result.map EvaluatorIdentity.fingerprint
        )

[<Fact>]
let ``semantic violations are typed refusals`` () =
    Assert.Equal(WrongSchema "ordo.execution/1", refused (valid.Replace("ordo.execution-contract/1", "ordo.execution/1")))
    Assert.Equal(UnknownRole "wizard", refused (valid.Replace("\"implementation\"", "\"wizard\"")))
    Assert.Equal(InvalidScope "checkout", refused (valid.Replace("[\"feature:checkout\"]", "[\"checkout\"]")))

    Assert.Equal(
        ProjectionOutsideScopes "feature:checkout",
        refused (valid.Replace("\"scopes\": [\"feature:checkout\"]", "\"scopes\": [\"feature:other\"]"))
    )

    Assert.Equal(UnknownEvaluatorKind "magic", refused (valid.Replace("\"configuration\"", "\"magic\"")))
    Assert.Equal(EvaluatorWithoutGateCode, refused (valid.Replace("\"gate-code\"", "\"fixture\"")))
    Assert.Equal(DuplicateEvaluatorReference "gate.json", refused (valid.Replace("scripts/gate.sh", "gate.json")))

    match refused "{ not json" with
    | InvalidDocument _ -> ()
    | other -> failwithf "expected InvalidDocument, got %A" other

let private withHumanOnly names =
    valid.Replace("[\"execution.complete\"]", "[" + String.concat "," (names |> List.map (sprintf "\"%s\"")) + "]")

let private hostNames = [ "execution.evaluate"; "execution.launch"; "execution.rebind"; "step.declare" ]

[<Fact>]
let ``every transition Ordo can offer is a known name`` () =
    let step = match Ordo.Core.Identifiers.StepId.create "s" with Ok s -> s | Error e -> failwithf "%A" e
    let kinds = Microsoft.FSharp.Reflection.FSharpType.GetUnionCases typeof<LegalActionKind>
    let actions =
        kinds
        |> Array.map (fun case ->
            let fields = case.GetFields() |> Array.map (fun f -> if f.PropertyType = typeof<string> then box "r" else box step)
            Microsoft.FSharp.Reflection.FSharpValue.MakeUnion(case, fields) |> nonNull |> unbox<LegalActionKind>)
    Assert.Equal<Set<string>>(actions |> Array.map LegalActionKind.transitionName |> Set.ofArray, Set.ofList LegalActionKind.transitionNames)

    match ExecutionContract.parse (withHumanOnly LegalActionKind.transitionNames) with
    | Ok contract -> Assert.Equal<string list>(LegalActionKind.transitionNames, contract.HumanOnly)
    | Error error -> failwith (ContractError.describe error)

[<Fact>]
let ``a contract that names an unknown transition is refused, naming it and the way out`` () =
    match refused (withHumanOnly [ "complete"; "scope.expand"; "execution.finish" ]) with
    | UnknownTransitions(names, known) as error ->
        Assert.Equal<string list>([ "complete"; "execution.finish" ], names)
        Assert.Equal<string list>(LegalActionKind.transitionNames, known)
        let text = ContractError.describe error
        Assert.Contains("'complete' (did you mean 'execution.complete'?)", text)
        Assert.Contains("'execution.finish'", text)
        Assert.Contains("scope.expand", text)
        Assert.Contains("parseWith", text)
    | other -> failwithf "expected UnknownTransitions, got %A" other

    for wrong in [ ""; " execution.complete"; "Execution.Complete" ] do
        match refused (withHumanOnly [ wrong ]) with
        | UnknownTransitions([ name ], _) -> Assert.Equal(wrong, name)
        | other -> failwithf "expected UnknownTransitions, got %A" other

[<Fact>]
let ``a host passes the names of its own transitions, and Ordo's stay known`` () =
    let text = withHumanOnly ("execution.complete" :: hostNames)

    match refused text with
    | UnknownTransitions(names, _) -> Assert.Equal<string list>(hostNames, names)
    | other -> failwithf "expected UnknownTransitions, got %A" other

    match ExecutionContract.parseWith hostNames text with
    | Ok contract -> Assert.Equal<string list>("execution.complete" :: hostNames, contract.HumanOnly)
    | Error error -> failwith (ContractError.describe error)

    // A host list never turns a wrong name into a right one.
    match ExecutionContract.parseWith hostNames (withHumanOnly [ "evaluate" ]) with
    | Error(UnknownTransitions([ "evaluate" ], known) as error) ->
        Assert.Equal<Set<string>>(Set.ofList (LegalActionKind.transitionNames @ hostNames), Set.ofList known)
        Assert.Contains("did you mean 'execution.evaluate'?", ContractError.describe error)
    | other -> failwithf "expected UnknownTransitions, got %A" other

    match Ordo.Core.Json.parse text |> Result.map (ExecutionContract.fromJsonWith hostNames) with
    | Ok(Ok _) -> ()
    | other -> failwithf "expected the document to be read, got %A" other

[<Fact>]
let ``a contract round-trips through its wire shape`` () =
    match ExecutionContract.parse valid with
    | Error error -> failwith (ContractError.describe error)
    | Ok contract ->
        let text = Ordo.Core.Json.render (ExecutionContract.toJson contract)
        Assert.Equal(Ok contract, ExecutionContract.parse text)

[<Fact>]
let ``Ordo.Core is packaged as EchelonFoundry.Ordo.Core`` () =
    let rec root (dir: System.IO.DirectoryInfo) =
        if System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "Directory.Build.props")) then dir.FullName
        else
            match dir.Parent with
            | null -> failwith "repository root not found"
            | parent -> root parent

    let project =
        System.IO.File.ReadAllText(
            System.IO.Path.Combine(root (System.IO.DirectoryInfo(System.AppContext.BaseDirectory)), "src", "Ordo.Core", "Ordo.Core.fsproj")
        )

    Assert.Contains("<IsPackable>true</IsPackable>", project)
    Assert.Contains("<PackageId>EchelonFoundry.Ordo.Core</PackageId>", project)

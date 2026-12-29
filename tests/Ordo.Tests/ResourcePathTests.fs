/// One normalisation for evaluator references, boundary patterns and observed
/// changes, so an evaluator is never writable under another spelling
/// (ORD-EXEC-126, DF-SDE-2026-0032).
module Ordo.Tests.ResourcePathTests

open System
open Xunit
open Ordo.Core
open Ordo.Core.Identifiers
open Ordo.Core.ExecutionRole
open Ordo.Core.Evaluator
open Ordo.Core.MutationBoundary
open Ordo.Core.Authorization
open Ordo.Core.Execution
open Ordo.Core.ExecutionContract

let private ok result = match result with Ok value -> value | Error error -> failwithf "unexpected error %A" error

/// Every spelling of `tests/gate.sh`.
let private spellings =
    [ "tests/gate.sh"; "./tests/gate.sh"; "tests/./gate.sh"; "tests//gate.sh"; "tests/x/../gate.sh"
      "tests/x/y/../../gate.sh"; "src/../tests/gate.sh"; "tests\\gate.sh"; ".\\tests\\x\\..\\gate.sh"; "/tests/gate.sh"; "tests/gate.sh/" ]

let private boundary references =
    { Scopes = [ Feature "x" ]
      Projections = [ { Scope = Feature "x"; Patterns = [ "src/**"; "./tests/**" ] } ]
      EvaluatorReferences = references }

[<Fact>]
let ``a path has one compared spelling`` () =
    for spelling in spellings do
        Assert.Equal("tests/gate.sh", ResourcePath.normalize spelling)
    Assert.Equal("../shared/gate.sh", ResourcePath.normalize "./../shared/./gate.sh")
    Assert.Equal("../../gate.sh", ResourcePath.normalize "a/../../../gate.sh")
    Assert.Equal("a/**/../b", ResourcePath.normalize "a/**/../b")
    Assert.Equal("", ResourcePath.normalize "a/..")

[<Fact>]
let ``no spelling of the evaluator, in the reference or in the change, is writable`` () =
    for reference in spellings do
        for change in spellings do
            Assert.Equal(EvaluatorAuthorityMutation, MutationBoundary.classify (boundary [ reference ]) change)
            Assert.Equal(1, (MutationBoundary.scopeEffects (boundary [ reference ]) [ change, None ]).Length)

[<Fact>]
let ``patterns and ordinary changes use the same spelling`` () =
    for change in [ "tests/other.sh"; "./tests/other.sh"; "src/../tests/other.sh"; "src\\a.fs"; "src/x/../a.fs" ] do
        Assert.Equal(WithinBoundary(Feature "x"), MutationBoundary.classify (boundary [ "tests/gate.sh" ]) change)
    // A change that only looks as if it were under src.
    Assert.Equal(OutsideBoundary, MutationBoundary.classify (boundary []) "src/../README.md")

[<Fact>]
let ``no wildcard reaches a path outside the root`` () =
    let everything = { boundary [] with Projections = [ { Scope = Feature "x"; Patterns = [ "**"; "*/secret.txt"; "**/secret.txt" ] } ] }
    Assert.Equal(WithinBoundary(Feature "x"), MutationBoundary.classify everything "secret.txt")
    Assert.Equal(OutsideBoundary, MutationBoundary.classify everything "../secret.txt")
    Assert.Equal(OutsideBoundary, MutationBoundary.classify everything "src/../../other/secret.txt")

[<Fact>]
let ``a wildcard evaluator reference protects files above the root too`` () =
    for reference, pattern, change in
        [ "**/gate.sh", "../shared/**", "../shared/gate.sh"
          "**", "../s/**", "../s/x"
          "*/tests/gate.sh", "../tests/*", "../tests/gate.sh"
          "**/gate.sh", "../../s/**", "../../s/a/gate.sh" ] do
        let outside = { boundary [ reference ] with Projections = [ { Scope = Feature "x"; Patterns = [ pattern ] } ] }
        Assert.Equal(EvaluatorAuthorityMutation, MutationBoundary.classify outside change)
        // Without the reference, the same change is admitted: the reference is what protects it.
        Assert.Equal(WithinBoundary(Feature "x"), MutationBoundary.classify { outside with EvaluatorReferences = [] } change)

[<Fact>]
let ``an envelope and an expansion refuse a boundary that admits the evaluator under another spelling`` () =
    let actor = { Id = ok (ActorId.create "a"); Kind = Agent; Provider = None; Model = None; Runtime = None }
    for reference in spellings do
        let evaluator = EvaluatorIdentity.create [ { EvaluatorInput.Kind = GateCode; Reference = reference; Digest = "sha256:1" } ] |> ok
        let created =
            ExecutionEnvelope.create
                (ok (ExecutionId.create "E")) (ok (WorkItemId.create "W")) actor (RoleAuthority.defaultFor Implementation)
                "abc" (boundary []) (Some evaluator) DateTimeOffset.UnixEpoch
        Assert.Equal(Error(BoundaryAdmitsEvaluator [ reference ]), created |> Result.map ignore)
        Assert.True(EvaluatorIdentity.contains "tests/gate.sh" evaluator)
        Assert.False(EvaluatorIdentity.contains "tests/other.sh" evaluator)
        let expansion =
            { ExpansionId = "EXP-1"; AddedScopes = []; AddedProjections = [ { Scope = Feature "x"; Patterns = [ "src/../tests/*.sh" ] } ]
              Justification = "more"; AuthorizedBy = "human:someone" }
        Assert.Equal(Error(ExpansionIntoEvaluatorAuthority [ reference ]), MutationBoundary.expand expansion { boundary [ reference ] with Projections = [] })

let private contract evaluatorReference boundaryReference =
    sprintf
        """{"schema":"ordo.execution-contract/1","role":"implementation",
          "boundary":{"scopes":["feature:x"],"projections":[{"scope":"feature:x","patterns":["tests/**"]}],"evaluatorReferences":["%s"]},
          "evaluator":[{"kind":"gate-code","reference":"%s"},{"kind":"fixture","reference":"tests/gate.sh"}]}"""
        boundaryReference evaluatorReference
    |> ExecutionContract.parse

[<Fact>]
let ``a contract keeps its references as written and protects every spelling`` () =
    let c = contract "./tests/run.sh" "tests/x/../data/**" |> ok
    Assert.Equal<string list>([ "tests/x/../data/**"; "./tests/run.sh"; "tests/gate.sh" ], c.Boundary.EvaluatorReferences)
    for change in [ "tests/run.sh"; "tests/data/a/b.json"; "./tests/gate.sh" ] do
        Assert.Equal(EvaluatorAuthorityMutation, MutationBoundary.classify c.Boundary change)

[<Fact>]
let ``a contract refuses one evaluator file listed under two spellings`` () =
    Assert.Equal(Error(DuplicateEvaluatorReference "tests/gate.sh"), contract "./tests/x/../gate.sh" "docs/a" |> Result.map ignore)

[<Fact>]
let ``a contract refuses an evaluator reference that names nothing definite, instead of not protecting it`` () =
    for reference in [ "."; "tests/.."; "tests/**/../gate.sh" ] do
        Assert.Equal(Error(IndefiniteReference("$.evaluator[0].reference", reference)), contract reference "docs/a" |> Result.map ignore)
        Assert.Equal(Error(IndefiniteReference("$.boundary.evaluatorReferences[0]", reference)), contract "tests/run.sh" reference |> Result.map ignore)
    Assert.Contains("tests/**/../gate.sh", ContractError.describe (IndefiniteReference("$.evaluator[0].reference", "tests/**/../gate.sh")))

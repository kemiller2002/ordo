/// Reconciling one save never loses the work of another (DF-SDE-2026-0032):
/// asking about a save that is not the pending one, or while the working copy
/// holds unsaved changes, reports what the store says and leaves the session
/// alone. The generated code is used exactly as checked in.
module Ordo.Construction.Tests.DocumentReconcileTests

open Xunit
open Generated.GateYard
open Generated.SessionYard
open Generated.OpenYard

/// An in-memory durable store. `LoseNext` drops the answer to the next
/// write, after landing it when `Lands` is true.
type private Yard() =
    let mutable stored: GateYardDocument option = None
    member val LoseNext = false with get, set
    member val Lands = false with get, set
    member _.Stored = stored
    member _.Land(operation, document: GateYardDocument) =
        let current = stored |> Option.defaultValue GateYardDocuments.empty
        let version = (current.Version |> Option.defaultValue 0L) + 1L
        stored <- Some { document with Version = Some version; Applied = Map.add operation version current.Applied }
        version

    interface IGateYardDocumentStore with
        member _.Read() =
            match stored with
            | Some document -> GateYardDocumentRead.Found document
            | None -> GateYardDocumentRead.Missing

        member this.Write(operation, expected, document) =
            if this.LoseNext then
                this.LoseNext <- false
                if this.Lands then this.Land(operation, document) |> ignore
                GateYardDocumentWrite.WriteFailed { Reason = "timeout"; ProvenNotApplied = false }
            elif (stored |> Option.bind _.Version) <> expected then
                GateYardDocumentWrite.VersionMismatch(stored |> Option.bind _.Version)
            else
                GateYardDocumentWrite.Written(this.Land(operation, document))

let private save1 = GateYardOperationId "save-1"
let private save2 = GateYardOperationId "save-2"

let private add id session =
    match GateYardDocuments.create session (GateYardId id) with
    | GateYardCreated.Created s -> s
    | other -> failwithf "%A" other

let private entries (document: GateYardDocument) = document.Entries |> Map.toList |> List.map (fun (GateYardId id, _) -> id)

/// `save-1` stored gate-1; the session it returned.
let private afterFirstSave (yard: Yard) =
    let start =
        match GateYardDocuments.load yard with
        | GateYardDocumentLoaded.DocumentMissing s -> s
        | other -> failwithf "%A" other
    match GateYardDocuments.save yard (add "gate-1" start) save1 with
    | GateYardSaveOutcome.Saved(_, 1L), session -> session
    | other -> failwithf "%A" other

[<Fact>]
let ``reconciling an earlier save keeps the work of a later save that is still unknown`` () =
    for lands in [ false; true ] do
        let yard = Yard()
        let session = afterFirstSave yard |> add "gate-2"
        yard.LoseNext <- true
        yard.Lands <- lands
        let _, pending = GateYardDocuments.save yard session save2
        Assert.Equal(Some save2, pending.Pending)
        let earlier, same = GateYardDocuments.reconcile yard pending save1
        Assert.Equal(GateYardReconciled.Applied 1L, earlier)
        Assert.Equal(pending, same)
        // The pending save is then settled on its own, and nothing is lost.
        let _, settled = GateYardDocuments.reconcile yard same save2
        Assert.Equal(None, settled.Pending)
        let retry, _ = GateYardDocuments.save yard settled save2
        Assert.Equal((if lands then GateYardSaveOutcome.AlreadySaved(save2, 2L) else GateYardSaveOutcome.Saved(save2, 2L)), retry)
        Assert.Equal<string list>([ "gate-1"; "gate-2" ], entries yard.Stored.Value)

[<Fact>]
let ``reconciling an earlier save keeps unsaved changes when nothing is pending`` () =
    let yard = Yard()
    let session = afterFirstSave yard |> add "gate-2"
    let result, same = GateYardDocuments.reconcile yard session save1
    Assert.Equal(GateYardReconciled.Applied 1L, result)
    Assert.Equal(session, same)
    Assert.Equal(GateYardSaveOutcome.Saved(save2, 2L), fst (GateYardDocuments.save yard same save2))
    Assert.Equal<string list>([ "gate-1"; "gate-2" ], entries yard.Stored.Value)

[<Fact>]
let ``unsaved changes are kept, not merged, when another writer moved the document`` () =
    let yard = Yard()
    let session = afterFirstSave yard |> add "gate-2"
    yard.Land(GateYardOperationId "someone-else", yard.Stored.Value) |> ignore
    let result, same = GateYardDocuments.reconcile yard session save1
    Assert.Equal(GateYardReconciled.Applied 1L, result)
    Assert.Equal(session, same)
    // The next save meets the version check, as any save from a stale session does.
    Assert.Equal(GateYardSaveOutcome.SaveConflict(Some 2L), fst (GateYardDocuments.save yard same save2))

[<Fact>]
let ``a session with nothing pending and nothing unsaved still adopts the stored document`` () =
    let yard = Yard()
    let session = afterFirstSave yard
    yard.Land(GateYardOperationId "someone-else", (add "gate-9" session).Working) |> ignore
    let result, adopted = GateYardDocuments.reconcile yard session save1
    Assert.Equal(GateYardReconciled.Applied 1L, result)
    Assert.Equal<string list>([ "gate-1"; "gate-9" ], entries adopted.Working)
    Assert.Equal(adopted.Stored, adopted.Working)

/// A store that confirms its first write and loses the answer to the next.
let private forgetful () =
    let mutable writes = 0
    { new ISessionYardDocumentStore with
        member _.Read() = SessionYardDocumentRead.Found { SessionYardDocument.Version = Some 1L; Entries = Map.empty }
        member _.Write(_, _, _) =
            writes <- writes + 1
            if writes = 1 then SessionYardDocumentWrite.Written 1L
            else SessionYardDocumentWrite.WriteFailed { Reason = "timeout"; ProvenNotApplied = false } }

[<Fact>]
let ``in session scope, asking about a confirmed save does not clear a later unknown one`` () =
    let store = forgetful ()
    let first, second = SessionYardOperationId "save-1", SessionYardOperationId "save-2"
    let _, confirmed = SessionYardDocuments.save store (SessionYardDocuments.start SessionYardDocuments.empty) first
    let changed =
        match SessionYardDocuments.create confirmed (SessionYardId "gate-1") with
        | SessionYardCreated.Created s -> s
        | other -> failwithf "%A" other
    let _, pending = SessionYardDocuments.save store changed second
    Assert.Equal(Some second, pending.Pending)
    let result, same = SessionYardDocuments.reconcile store pending first
    Assert.Equal(SessionYardReconciled.Applied 1L, result)
    Assert.Equal(pending, same)
    Assert.Equal(SessionYardSaveOutcome.Unreconciled second, fst (SessionYardDocuments.save store same (SessionYardOperationId "save-3")))

[<Fact>]
let ``in an unresolved scope, asking about another save changes nothing`` () =
    let document = { OpenYardDocument.Version = Some 1L; Entries = Map.empty }
    let store =
        { new IOpenYardDocumentStore with
            member _.Read() = OpenYardDocumentRead.Found document
            member _.Write(_, _, _) = OpenYardDocumentWrite.Written 2L }
    let pending = { OpenYardDocuments.start document with Pending = Some(OpenYardOperationId "save-2") }
    Assert.Equal((OpenYardReconciled.NotApplied, pending), OpenYardDocuments.reconcile store pending (OpenYardOperationId "save-1"))

module EventSourcing.EventWriter

open System
open Marten

/// One event queued for a stream: either the first event of a new stream, or an
/// addition to a stream that already exists (or was started earlier in the expression).
type PendingEvent =
    | Start of streamId: Guid * event: obj
    | Append of streamId: Guid * event: obj

/// What an `events { ... }` expression has collected so far. Nothing touches the
/// database until the expression runs.
type EventsState =
    {
        Store: IDocumentStore option
        TenantId: string option
        Pending: PendingEvent list
        Save: bool
    }

let private emptyState =
    {
        Store = None
        TenantId = None
        Pending = []
        Save = false
    }

let private commit (store: IDocumentStore) (tenantId: string) (pending: PendingEvent list) =
    task {
        use session = store.LightweightSession tenantId

        for item in pending do
            match item with
            | Start(streamId, event) -> session.Events.StartStream(streamId, [| event |]) |> ignore
            | Append(streamId, event) -> session.Events.Append(streamId, [| event |]) |> ignore

        do! session.SaveChangesAsync()
    }

let private run (state: EventsState) : Async<unit> =
    async {
        if state.Pending.IsEmpty then
            return ()
        else
            let store =
                match state.Store with
                | Some store -> store
                | None -> invalidOp "events: missing use_store"

            let tenantId =
                match state.TenantId with
                | Some tenantId -> tenantId
                | None -> invalidOp "events: missing use_tenant_id"

            if not state.Save then
                invalidOp "events: events were never saved, add a save"

            // Events were consed on, so restore the order they were written in.
            let pending = List.rev state.Pending
            let work = commit store tenantId pending
            return! Async.AwaitTask work
    }

/// Starts streams and appends events in Marten for one tenant in a single transaction:
///
///     events {
///         use_store store
///         use_tenant_id tenantId
///         start_stream streamId firstEvent
///         append streamId nextEvent
///         save
///     }
///
/// `start_stream` creates a new stream and fails on save if that id already exists;
/// `append` adds to an existing one.
/// The result is an `Async<unit>` that does nothing until run. An expression with no
/// events is a no-op; events without `save` (or without a store or tenant) fail
/// rather than silently dropping events.
type EventsBuilder() =
    member _.Yield(_: unit) : EventsState = emptyState

    member _.Run(state: EventsState) : Async<unit> = run state

    [<CustomOperation("use_store")>]
    member _.UseStore(state: EventsState, store: IDocumentStore) = { state with Store = Some store }

    [<CustomOperation("use_tenant_id")>]
    member _.UseTenantId(state: EventsState, tenantId: string) = { state with TenantId = Some tenantId }

    [<CustomOperation("start_stream")>]
    member _.StartStream(state: EventsState, streamId: Guid, event: obj) =
        let pending = Start(streamId, event)

        { state with
            Pending = pending :: state.Pending
        }

    [<CustomOperation("append")>]
    member _.Append(state: EventsState, streamId: Guid, event: obj) =
        let pending = Append(streamId, event)

        { state with
            Pending = pending :: state.Pending
        }

    [<CustomOperation("save")>]
    member _.Save(state: EventsState) = { state with Save = true }

let events = EventsBuilder()

module EventSourcing.AggregateReader

open System
open Marten

/// What an `aggregate { ... }` expression has collected so far. Nothing touches the
/// database until the expression runs.
type AggregateState =
    {
        Store: IDocumentStore option
        TenantId: string option
        StreamId: Guid option
    }

let private emptyState =
    {
        Store = None
        TenantId = None
        StreamId = None
    }

let private read (store: IDocumentStore) (tenantId: string) (streamId: Guid) : Async<'aggregate option> =
    let work =
        task {
            use session = store.LightweightSession tenantId
            let! found = session.Events.AggregateStreamAsync<'aggregate> streamId

            // Marten returns null when the stream does not exist.
            let isMissing = isNull (box found)
            return if isMissing then None else Some found
        }

    Async.AwaitTask work

/// Rebuilds an aggregate from one stream's events (live, nothing is stored):
///
///     aggregate<TodoHistory> {
///         use_store store
///         use_tenant_id tenantId
///         stream streamId
///     }
///
/// The result is an `Async<'aggregate option>` that does nothing until run: `None`
/// when the stream does not exist. A missing `use_store`, `use_tenant_id` or `stream`
/// fails when it runs.
type AggregateBuilder<'aggregate when 'aggregate: not struct>() =
    member _.Yield(_: unit) : AggregateState = emptyState

    member _.Run(state: AggregateState) : Async<'aggregate option> =
        async {
            let store =
                match state.Store with
                | Some store -> store
                | None -> invalidOp "aggregate: missing use_store"

            let tenantId =
                match state.TenantId with
                | Some tenantId -> tenantId
                | None -> invalidOp "aggregate: missing use_tenant_id"

            let streamId =
                match state.StreamId with
                | Some streamId -> streamId
                | None -> invalidOp "aggregate: missing stream"

            return! read store tenantId streamId
        }

    [<CustomOperation("use_store")>]
    member _.UseStore(state: AggregateState, store: IDocumentStore) = { state with Store = Some store }

    [<CustomOperation("use_tenant_id")>]
    member _.UseTenantId(state: AggregateState, tenantId: string) = { state with TenantId = Some tenantId }

    [<CustomOperation("stream")>]
    member _.Stream(state: AggregateState, streamId: Guid) = { state with StreamId = Some streamId }

let aggregate<'aggregate when 'aggregate: not struct> =
    AggregateBuilder<'aggregate>()

module Projections

open System
open System.Threading
open System.Threading.Tasks
open JasperFx.Events
open Marten
open Marten.Events.Aggregation
open Weasel.Postgresql.Tables
open Shared
open EventSourcing.VersionedProjection

let private buildTodoTable (tableName: string) =
    let table = Table tableName
    table.AddColumn<Guid>("id").AsPrimaryKey() |> ignore
    table.AddColumn<string>("tenant_id").NotNull() |> ignore
    table.AddColumn<string>("description").NotNull() |> ignore

    let defaultPriority = Priority.toString Medium

    table.AddColumn<string>("priority").NotNull().DefaultValueByString defaultPriority
    |> ignore

    table.AddColumn<DateTimeOffset>("created").NotNull() |> ignore
    table.AddColumn<DateTimeOffset>("completed") |> ignore
    table.AddColumn<DateTimeOffset>("deleted") |> ignore

    table.AddColumn<string>("status").NotNull().DefaultValueByString(TodoStatus.toString Current)
    |> ignore

    let index = IndexDefinition $"idx_{tableName}_tenant_status"
    index.Columns <- [| "tenant_id"; "status" |]
    table.Indexes.Add index
    table

/// Projects the todo events into a plain todo table (inline, so the row is written
/// in the same transaction as the event). The table name carries the projection's
/// fingerprint (see VersionedProjection); reads go through Dapper.FSharp using
/// `TableName` (see EventStorage). Bump the version when the SQL below changes
/// without the table changing.
type TodoProjection() =
    inherit VersionedProjection("todo", 1, buildTodoTable)

    override this.ApplyAsync(ops: IDocumentOperations, e: IEvent, _: CancellationToken) : ValueTask =
        let table = this.TableName
        let current = TodoStatus.toString Current
        let completed = TodoStatus.toString Completed
        let deleted = TodoStatus.toString Deleted

        match e.Data with
        | :? TodoEvent as event ->
            match event with
            | TodoCreatedV2 data ->
                let priority = Priority.toString data.Priority

                ops.QueueSqlCommand(
                    $"insert into {table} (id, tenant_id, description, priority, created, status) values (?, ?, ?, ?, ?, ?)",
                    data.Id,
                    e.TenantId,
                    data.Description,
                    priority,
                    e.Timestamp,
                    current
                )
            | TodoCompleted ->
                // Deleted wins: completing an already deleted todo leaves it deleted.
                ops.QueueSqlCommand(
                    $"update {table} set completed = ?, status = case when status = ? then status else ? end where id = ?",
                    e.Timestamp,
                    deleted,
                    completed,
                    e.StreamId
                )
            | TodoDeleted ->
                ops.QueueSqlCommand(
                    $"update {table} set deleted = ?, status = ? where id = ?",
                    e.Timestamp,
                    deleted,
                    e.StreamId
                )
        | _ -> ()

        ValueTask.CompletedTask

type TodoHistoryProjection() =
    inherit SingleStreamProjection<TodoHistory, Guid>()

    override _.Evolve(snapshot: TodoHistory, id: Guid, e: IEvent) : TodoHistory =
        let current =
            if isNull (box snapshot) then
                { Id = id; Items = [] }
            else
                snapshot

        match e.Data with
        | :? TodoEvent as event ->
            { current with
                Items = current.Items @ [ { At = e.Timestamp; Event = event } ]
            }
        | _ -> current

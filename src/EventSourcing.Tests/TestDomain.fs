module TestDomain

open System
open System.Threading
open System.Threading.Tasks
open JasperFx.Events
open Marten
open Marten.Events.Aggregation
open Weasel.Postgresql.Tables
open EventSourcing.EventTypes
open EventSourcing.VersionedProjection

/// A deliberately tiny domain, just enough to exercise the framework without
/// depending on any app: notes that are added and then edited. The cases cover each
/// payload shape: named fields, a single record, and no data at all.
type NoteMove = { Folder: string; Position: int }

type NoteEvent =
    | NoteAdded of body: string
    | NoteEdited of body: string
    | NoteMoved of NoteMove
    | NoteArchived

/// Note events take the default alias, the snake_case of the case name.
let noteEvents = eventUnion<NoteEvent> ()

/// A row of the note table; field names are the column names.
[<CLIMutable>]
type NoteRow =
    {
        id: Guid
        tenant_id: string
        body: string
        created: DateTime
    }

[<CLIMutable>]
type NoteHistory = { Id: Guid; Events: NoteEvent list }

let private buildNoteTable (tableName: string) =
    let table = Table tableName
    table.AddColumn<Guid>("id").AsPrimaryKey() |> ignore
    table.AddColumn<string>("tenant_id").NotNull() |> ignore
    table.AddColumn<string>("body").NotNull() |> ignore
    table.AddColumn<DateTimeOffset>("created").NotNull() |> ignore
    table

type NoteProjection() =
    inherit VersionedProjection("note", 1, buildNoteTable)

    override this.ApplyAsync(ops: IDocumentOperations, e: IEvent, _: CancellationToken) : ValueTask =
        let table = this.TableName

        match e.Data with
        | :? NoteEvent as event ->
            match event with
            | NoteAdded body ->
                ops.QueueSqlCommand(
                    $"insert into {table} (id, tenant_id, body, created) values (?, ?, ?, ?)",
                    e.StreamId,
                    e.TenantId,
                    body,
                    e.Timestamp
                )
            | NoteEdited body -> ops.QueueSqlCommand($"update {table} set body = ? where id = ?", body, e.StreamId)
            | NoteMoved _
            | NoteArchived -> ()
        | _ -> ()

        ValueTask.CompletedTask

type NoteHistoryProjection() =
    inherit SingleStreamProjection<NoteHistory, Guid>()

    override _.Evolve(snapshot: NoteHistory, id: Guid, e: IEvent) : NoteHistory =
        let current =
            if isNull (box snapshot) then
                { Id = id; Events = [] }
            else
                snapshot

        match e.Data with
        | :? NoteEvent as event ->
            { current with
                Events = current.Events @ [ event ]
            }
        | _ -> current

module EventStore

open Dapper.FSharp.PostgreSQL
open Marten
open Npgsql
open System
open Shared
open EventSourcing.EventWriter
open EventSourcing.QueryReader
open EventSourcing.AggregateReader

/// A row of the `todo` table; field names are the column names.
[<CLIMutable>]
type TodoRow =
    {
        id: Guid
        tenant_id: string
        description: string
        priority: string
        created: DateTime
        completed: DateTime option
        deleted: DateTime option
        status: string
    }

let private asOffset (dateTime: DateTime) =
    let utc = DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)
    DateTimeOffset utc

let private toTodo (row: TodoRow) : Todo =
    {
        Id = row.id
        Description = row.description
        Priority = row.priority
        Created = asOffset row.created
        Completed = Option.map asOffset row.completed
        Deleted = Option.map asOffset row.deleted
    }

/// `todoTableName` is the projection's fingerprinted table (TodoProjection.TableName).
type EventStorage(store: IDocumentStore, dataSource: NpgsqlDataSource, todoTableName: string) =
    let todoTable = table'<TodoRow> todoTableName

    member _.AddTodo(tenantId: string, data: CreatedData) =
        let event = TodoCreatedV2 data

        events {
            use_store store
            use_tenant_id tenantId
            start_stream data.Id event
            save
        }

    member _.CompleteTodo(tenantId: string, id: Guid) =
        let event = TodoCompleted

        events {
            use_store store
            use_tenant_id tenantId
            append id event
            save
        }

    member _.RemoveTodo(tenantId: string, id: Guid) =
        let event = TodoDeleted

        events {
            use_store store
            use_tenant_id tenantId
            append id event
            save
        }

    member _.GetTodo(tenantId: string, id: Guid) =
        let todoQuery =
            select {
                for todoRow in todoTable do
                    where (todoRow.tenant_id = tenantId && todoRow.id = id)
            }

        row {
            use_data_source dataSource
            query todoQuery
            map toTodo
        }

    member _.GetTodos(tenantId: string, status: TodoStatus) =
        let statusText = TodoStatus.toString status

        let todosQuery =
            select {
                for todoRow in todoTable do
                    where (todoRow.tenant_id = tenantId && todoRow.status = statusText)
                    orderBy todoRow.created
            }

        rows {
            use_data_source dataSource
            query todosQuery
            map toTodo
        }

    member _.GetHistory(tenantId: string, id: Guid) =
        aggregate<TodoHistory> {
            use_store store
            use_tenant_id tenantId
            stream id
        }

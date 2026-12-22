module EventUpcasters

open System
open Marten
open Shared

/// `TodoCreated` as first stored, before priorities existed: a record with no
/// `Priority`. Retired shapes stay here, frozen, because they are what the old rows
/// deserialize into before being upcast.
type CreatedDataV1 = { Id: Guid; Description: string }

/// The whole event union as it was at v1. The stored JSON is this union's encoding
/// (`{"Case":"TodoCreated","Fields":[...]}`), and `todo_created` is the type name
/// Marten derived from its `TodoCreated` case.
[<RequireQualifiedAccess>]
type TodoEventV1 =
    | TodoCreated of CreatedDataV1
    | TodoCompleted
    | TodoDeleted

let private upcastCreated (old: TodoEventV1) : TodoEvent =
    match old with
    | TodoEventV1.TodoCreated data ->
        let current: CreatedData =
            {
                Id = data.Id
                Description = data.Description
                Priority = Medium
            }

        TodoCreatedV2 current
    | _ -> failwith "Only todo_created events are stored under the todo_created type name."

/// Every retired event shape and how it becomes its current event on read, so old
/// events are never rewritten and projections can always be rebuilt from the full
/// history. Keep an upcaster, and a fixture of its shape in Server.Tests, for as long
/// as events of that shape can exist in a real database.
let register (options: StoreOptions) =
    options.Events.Upcast<TodoEventV1, TodoEvent>("todo_created", upcastCreated)
    |> ignore

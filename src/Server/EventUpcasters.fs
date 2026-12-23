module EventUpcasters

open System
open Marten
open Shared

/// `todo_created` as first stored, before priorities existed: a flat record with no
/// `priority`. Retired shapes stay here, frozen, because they are what the old rows
/// deserialize into before being upcast. Old events keep their old alias
/// (`todo_created`); the current event is stored as `todo_created_v2`.
type CreatedDataV1 = { Id: Guid; Description: string }

let private upcastCreated (old: CreatedDataV1) : TodoEvent =
    let current: CreatedData =
        {
            Id = old.Id
            Description = old.Description
            Priority = Medium
        }

    TodoCreatedV2 current

/// Every retired event shape and how it becomes its current event on read, so old
/// events are never rewritten and projections can always be rebuilt from the full
/// history. Keep an upcaster, and a fixture of its shape in Server.Tests, for as long
/// as events of that shape can exist in a real database.
let register (options: StoreOptions) =
    options.Events.Upcast<CreatedDataV1, TodoEvent>("todo_created", upcastCreated)
    |> ignore

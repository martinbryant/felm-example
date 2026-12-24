module StoreConfig

open EventSourcing.EventTypes
open JasperFx.Events.Projections
open Marten
open Projections
open Shared

/// Todo events are stored under the snake_case of their case name (`TodoCompleted` is
/// `todo_completed`), so a new event needs nothing here. Renaming a case would change
/// what is stored: UpcastingTests pins the names in use and fails if one changes.
let todoEvents = eventUnion<TodoEvent> ()

/// The todo app's own Marten options, on top of the shared defaults (StoreSetup).
let configure (todoProjection: TodoProjection) (options: StoreOptions) =
    options.Projections.Add(todoProjection, ProjectionLifecycle.Inline)
    options.Projections.Add(TodoHistoryProjection(), ProjectionLifecycle.Live)

    EventUpcasters.register options

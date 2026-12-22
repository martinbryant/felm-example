namespace Shared

open System

type Priority =
    | Low
    | Medium
    | High

module Priority =
    let toString priority =
        match priority with
        | Low -> "low"
        | Medium -> "medium"
        | High -> "high"

    let tryParse (value: string) =
        match value with
        | "low" -> Some Low
        | "medium" -> Some Medium
        | "high" -> Some High
        | _ -> None

type CreatedData =
    {
        Id: Guid
        Description: string
        Priority: Priority
    }

/// Events are versioned by case name: `TodoCreatedV2` added the priority. Events
/// stored before that are the old `TodoCreated` shape, which the server upcasts when
/// it reads them (see EventUpcasters in the server).
type TodoEvent =
    | TodoCreatedV2 of CreatedData
    | TodoCompleted
    | TodoDeleted

[<CLIMutable>]
type TodoHistoryItem =
    { At: DateTimeOffset; Event: TodoEvent }

[<CLIMutable>]
type TodoHistory =
    {
        Id: Guid
        Items: TodoHistoryItem list
    }

[<CLIMutable>]
type Todo =
    {
        Id: Guid
        Description: string
        /// Wire format: see `Priority.toString`.
        Priority: string
        Created: DateTimeOffset
        Completed: DateTimeOffset option
        Deleted: DateTimeOffset option
    }

type TodoStatus =
    | Current
    | Completed
    | Deleted

module TodoStatus =
    let toString status =
        match status with
        | Current -> "current"
        | Completed -> "completed"
        | Deleted -> "deleted"

    let tryParse (value: string) =
        match value with
        | "current" -> Some Current
        | "completed" -> Some Completed
        | "deleted" -> Some Deleted
        | _ -> None

module Todo =
    let isValid (description: string) =
        String.IsNullOrWhiteSpace description |> not

module TodoEvent =
    let toString event =
        match event with
        | TodoCreatedV2 _ -> "Created"
        | TodoCompleted -> "Completed"
        | TodoDeleted -> "Deleted"

module StoreConfig

open JasperFx.Events.Projections
open Marten
open Projections

/// The todo app's own Marten options, on top of the shared defaults (StoreSetup).
let configure (todoProjection: TodoProjection) (options: StoreOptions) =
    options.Projections.Add(todoProjection, ProjectionLifecycle.Inline)
    options.Projections.Add(TodoHistoryProjection(), ProjectionLifecycle.Live)

    EventUpcasters.register options

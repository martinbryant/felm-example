module StoreConfig

open System.Text.Json
open System.Text.Json.Serialization
open JasperFx
open JasperFx.Events.Projections
open JasperFx.MultiTenancy
open Marten
open Projections

/// Every event upcaster lives here, so the server and the tests configure the store
/// identically. An upcaster turns a retired stored event shape into its current one
/// when events are read, so old events are never rewritten and projections can always
/// be rebuilt from the full history. Register one per retired shape, keyed by the
/// type name stored in `mt_events`:
///
///     options.Events.Upcast<OldTodoCreated, TodoEvent>("todo_created_v1", fun old -> ...)
///
/// Once a shape is retired, keep its upcaster and its fixture in the rebuild test
/// (Server.Tests) for as long as events of that shape exist.
let registerUpcasters (options: StoreOptions) = ()

let configure (connectionString: string) (todoProjection: TodoProjection) (options: StoreOptions) =
    options.Connection connectionString
    options.AutoCreateSchemaObjects <- AutoCreate.CreateOrUpdate
    options.Events.TenancyStyle <- TenancyStyle.Conjoined

    options.Projections.Add(todoProjection, ProjectionLifecycle.Inline)
    options.Projections.Add(TodoHistoryProjection(), ProjectionLifecycle.Live)

    registerUpcasters options

    let configureJson (serializerOptions: JsonSerializerOptions) =
        let converter = JsonFSharpConverter()
        serializerOptions.Converters.Add converter

    options.UseSystemTextJsonForSerialization(configure = configureJson)

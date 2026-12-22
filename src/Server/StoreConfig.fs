module StoreConfig

open System.Text.Json
open System.Text.Json.Serialization
open JasperFx
open JasperFx.Events.Projections
open JasperFx.MultiTenancy
open Marten
open Projections

let configure (connectionString: string) (todoProjection: TodoProjection) (options: StoreOptions) =
    options.Connection connectionString
    options.AutoCreateSchemaObjects <- AutoCreate.CreateOrUpdate
    options.Events.TenancyStyle <- TenancyStyle.Conjoined

    options.Projections.Add(todoProjection, ProjectionLifecycle.Inline)
    options.Projections.Add(TodoHistoryProjection(), ProjectionLifecycle.Live)

    EventUpcasters.register options

    let configureJson (serializerOptions: JsonSerializerOptions) =
        let converter = JsonFSharpConverter()
        serializerOptions.Converters.Add converter

    options.UseSystemTextJsonForSerialization(configure = configureJson)

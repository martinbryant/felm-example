module EventSourcing.StoreSetup

open System.Text.Json
open System.Text.Json.Serialization
open Dapper.FSharp.PostgreSQL
open JasperFx
open JasperFx.MultiTenancy
open Marten
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Npgsql
open EventSourcing.EventTypes
open EventSourcing.Reconciler
open Weasel.Core
open EventSourcing.VersionedProjection

/// The Marten options every app on this framework shares: tenancy per event row, schema
/// objects created on demand, camelCase JSON, F# unions and options serialized with
/// FSharp.SystemTextJson, and each event union stored under its pinned aliases (EventTypes).
let configureDefaults (connectionString: string) (eventUnions: EventUnion list) (options: StoreOptions) =
    options.Connection connectionString
    options.AutoCreateSchemaObjects <- AutoCreate.CreateOrUpdate
    options.Events.TenancyStyle <- TenancyStyle.Conjoined

    // Event unions go first so their converters win over the general F# one.
    let configureJson (serializerOptions: JsonSerializerOptions) =
        for eventUnion in eventUnions do
            serializerOptions.Converters.Add eventUnion.Converter

        let converter = JsonFSharpConverter()
        serializerOptions.Converters.Add converter

    options.UseSystemTextJsonForSerialization(casing = Casing.CamelCase, configure = configureJson)

    for eventUnion in eventUnions do
        eventUnion.Register options

/// Registers everything an event-sourced app needs: the Postgres data source (from the
/// `Db` connection string), Marten with the shared defaults, each versioned projection,
/// and the reconciler that rebuilds changed projections before the host listens.
/// `eventUnions` pins the event type names (see `EventTypes.eventUnion`). `configure` adds the app's own Marten options (projections, upcasters).
let addEventSourcing
    (services: IServiceCollection)
    (projections: VersionedProjection list)
    (eventUnions: EventUnion list)
    (configure: StoreOptions -> unit)
    =
    // Dapper.FSharp reads projection tables; it needs F# options mapped to nullable columns.
    OptionTypes.register ()

    services.AddSingleton<NpgsqlDataSource>(fun provider ->
        let config = provider.GetService<IConfiguration>()
        let connectionString = config.GetConnectionString "Db"
        NpgsqlDataSource.Create connectionString)
    |> ignore

    for projection in projections do
        services.AddSingleton<VersionedProjection> projection |> ignore

    services
        .AddMarten(fun (options: StoreOptions) ->
            let config = services.BuildServiceProvider().GetService<IConfiguration>()
            let connectionString = config.GetConnectionString "Db"

            configureDefaults connectionString eventUnions options
            configure options)
    |> ignore

    services.AddHostedService<ProjectionReconciler>() |> ignore

    services

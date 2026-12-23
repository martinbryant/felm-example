module StoreSetup

open System.Text.Json
open System.Text.Json.Serialization
open Dapper.FSharp.PostgreSQL
open JasperFx
open JasperFx.MultiTenancy
open Marten
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Npgsql
open Reconciler
open VersionedProjection

/// The Marten options every app on this framework shares: tenancy per event row, schema
/// objects created on demand, and F# unions and options serialized with FSharp.SystemTextJson.
let configureDefaults (connectionString: string) (options: StoreOptions) =
    options.Connection connectionString
    options.AutoCreateSchemaObjects <- AutoCreate.CreateOrUpdate
    options.Events.TenancyStyle <- TenancyStyle.Conjoined

    let configureJson (serializerOptions: JsonSerializerOptions) =
        let converter = JsonFSharpConverter()
        serializerOptions.Converters.Add converter

    options.UseSystemTextJsonForSerialization(configure = configureJson)

/// Registers everything an event-sourced app needs: the Postgres data source (from the
/// `Db` connection string), Marten with the shared defaults, each versioned projection,
/// and the reconciler that rebuilds changed projections before the host listens.
/// `configure` adds the app's own Marten options (projections, upcasters).
let addEventSourcing
    (services: IServiceCollection)
    (projections: VersionedProjection list)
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

            configureDefaults connectionString options
            configure options)
    |> ignore

    services.AddHostedService<ProjectionReconciler>() |> ignore

    services

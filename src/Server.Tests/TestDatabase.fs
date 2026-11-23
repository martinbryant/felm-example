module TestDatabase

open System
open System.Threading.Tasks
open Dapper
open Marten
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Npgsql

/// Connection to the Postgres server the tests create their throwaway databases on.
/// Defaults to the local docker database; CI sets TEST_DB_ADMIN.
let private adminConnectionString =
    let value = Environment.GetEnvironmentVariable "TEST_DB_ADMIN"

    if String.IsNullOrWhiteSpace value then
        "host=localhost;port=5400;username=postgres;password=Monkey1234"
    else
        value

let private execute (connectionString: string) (sql: string) =
    task {
        use connection = new NpgsqlConnection(connectionString)
        let! _ = connection.ExecuteAsync sql
        return ()
    }

/// A database that exists only for one test, wired up exactly as the server wires it
/// (Server.marten): the same Marten options, projections and reconciler.
type TestApp(name: string, provider: ServiceProvider, connectionString: string) =
    member _.Services: IServiceProvider = provider

    member _.ConnectionString = connectionString

    member _.OpenConnection() =
        let connection = new NpgsqlConnection(connectionString)
        connection.Open()
        connection

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    do! provider.DisposeAsync().AsTask()
                    do! execute adminConnectionString $"drop database if exists {name} with (force)"
                }
            )

/// Creates the database and builds the app against it. `configure` can add to the
/// service collection after the production wiring, e.g. extra upcasters in a test.
let create (configure: IServiceCollection -> unit) =
    task {
        let id = Guid.NewGuid().ToString "N"
        let name = $"felm_test_{id}"
        do! execute adminConnectionString $"create database {name} template template0"

        let builder = NpgsqlConnectionStringBuilder adminConnectionString
        builder.Database <- name
        let connectionString = builder.ConnectionString

        let settings = dict [ "ConnectionStrings:Db", connectionString ]
        let config = ConfigurationBuilder().AddInMemoryCollection(settings).Build()

        let services = ServiceCollection()
        services.AddSingleton<IConfiguration> config |> ignore
        services.AddLogging() |> ignore
        Server.marten services |> ignore
        configure services

        let provider = services.BuildServiceProvider()
        return new TestApp(name, provider, connectionString)
    }

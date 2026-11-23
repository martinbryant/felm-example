module UpcastingTests

open System
open System.Threading
open Dapper
open Marten
open Marten.Events
open Microsoft.Extensions.DependencyInjection
open Npgsql
open Xunit
open Shared
open Projections

/// An event shape that no longer exists in the code: `Text` was later renamed
/// `Description`, so the upcaster below maps it to the current `TodoCreated`.
type LegacyCreated = { Id: Guid; Text: string }

let private legacyTypeName = "legacy_todo_created"

/// The CLR type old rows recorded in `mt_dotnet_type`; it no longer exists in the code.
let private legacyDotnetType = "Shared.LegacyTodoCreated, Shared"

let private withLegacyUpcaster (services: IServiceCollection) =
    let register (options: StoreOptions) =
        options.Events.Upcast<LegacyCreated, TodoEvent>(
            legacyTypeName,
            fun legacy ->
                TodoCreated
                    {
                        Id = legacy.Id
                        Description = legacy.Text
                    }
        )
        |> ignore

    services.ConfigureMarten register |> ignore

let private tenantA = "tenant-a"
let private tenantB = "tenant-b"

/// Writes an event the way older code would have: straight into the event tables, with
/// whatever type name and JSON shape was current then.
let private insertEvent
    (connection: NpgsqlConnection)
    (tenant: string)
    (streamId: Guid)
    (version: int64)
    (typeName: string)
    (dotnetType: string)
    (json: string)
    =
    task {
        let! _ =
            connection.ExecuteAsync(
                """
                insert into mt_streams (tenant_id, id, version) values (@tenant, @streamId, @version)
                on conflict (tenant_id, id) do update set version = excluded.version""",
                {|
                    tenant = tenant
                    streamId = streamId
                    version = version
                |}
            )

        let! _ =
            connection.ExecuteAsync(
                """
                insert into mt_events (seq_id, id, stream_id, version, data, type, mt_dotnet_type, timestamp, tenant_id)
                values (nextval('mt_events_sequence'), @id, @streamId, @version, @json::jsonb, @typeName, @dotnetType, now(), @tenant)""",
                {|
                    id = Guid.NewGuid()
                    streamId = streamId
                    version = version
                    json = json
                    typeName = typeName
                    dotnetType = dotnetType
                    tenant = tenant
                |}
            )

        return ()
    }

[<Fact>]
let ``a retired event shape is upcast to the current event when read`` () =
    task {
        use! app = TestDatabase.create withLegacyUpcaster
        let store = app.Services.GetRequiredService<IDocumentStore>()
        do! store.Storage.ApplyAllConfiguredChangesToDatabaseAsync()

        let streamId = Guid.NewGuid()
        use connection = app.OpenConnection()

        do!
            insertEvent
                connection
                tenantA
                streamId
                1L
                legacyTypeName
                legacyDotnetType
                $"""{{"Id":"{streamId}","Text":"old text"}}"""

        use session = store.LightweightSession tenantA
        let! events = session.Events.FetchStreamAsync streamId
        let current = events |> Seq.map _.Data |> List.ofSeq

        Assert.Equal<obj list>(
            [
                box (
                    TodoCreated
                        {
                            Id = streamId
                            Description = "old text"
                        }
                )
            ],
            current
        )
    }

/// The JSON each current event is stored as (FSharp.SystemTextJson's union encoding),
/// under the type names Marten derived from the F# case classes.
let private created (id: Guid) (description: string) =
    "todo_created",
    "Shared.TodoEvent+TodoCreated, Shared",
    $"""{{"Case":"TodoCreated","Fields":[{{"Id":"{id}","Description":"{description}"}}]}}"""

let private completed =
    "__todo_completed", "Shared.TodoEvent+_TodoCompleted, Shared", """{"Case":"TodoCompleted"}"""

let private deleted =
    "__todo_deleted", "Shared.TodoEvent+_TodoDeleted, Shared", """{"Case":"TodoDeleted"}"""

let private legacyCreated (id: Guid) (text: string) =
    legacyTypeName, legacyDotnetType, $"""{{"Id":"{id}","Text":"{text}"}}"""

[<CLIMutable>]
type private Row =
    {
        tenant_id: string
        description: string
        status: string
    }

/// The guard for the whole versioning approach: history written by every earlier
/// version of the code, in every shape it ever used, must still rebuild into the
/// current projection table. When an event shape is retired, add it here (never remove
/// it while events of that shape can exist in a real database).
[<Fact>]
let ``history in every event shape rebuilds into the current projection table`` () =
    task {
        use! app = TestDatabase.create withLegacyUpcaster
        let store = app.Services.GetRequiredService<IDocumentStore>()
        do! store.Storage.ApplyAllConfiguredChangesToDatabaseAsync()

        let completedLater = Guid.NewGuid()
        let legacyThenDeleted = Guid.NewGuid()
        let untouched = Guid.NewGuid()
        let deletedThenCompleted = Guid.NewGuid()
        let otherTenant = Guid.NewGuid()

        let history =
            [
                tenantA, completedLater, [ created completedLater "pay rent"; completed ]
                tenantA, legacyThenDeleted, [ legacyCreated legacyThenDeleted "old text"; deleted ]
                tenantA, untouched, [ created untouched "water plants" ]
                // Deleted wins over a later completion.
                tenantA, deletedThenCompleted, [ created deletedThenCompleted "call bank"; deleted; completed ]
                tenantB, otherTenant, [ legacyCreated otherTenant "other tenant" ]
            ]

        use connection = app.OpenConnection()

        for tenant, streamId, events in history do
            for index, (typeName, dotnetType, json) in List.indexed events do
                let version = int64 (index + 1)
                do! insertEvent connection tenant streamId version typeName dotnetType json

        do! Reconciler.reconcile app.Services CancellationToken.None

        let projection = app.Services.GetRequiredService<TodoProjection>()
        let table = projection.TableName

        let! rows =
            connection.QueryAsync<Row> $"select tenant_id, description, status from {table} order by description"

        let actual =
            rows
            |> Seq.map (fun row -> row.tenant_id, row.description, row.status)
            |> List.ofSeq

        let expected =
            [
                tenantA, "call bank", "deleted"
                tenantA, "old text", "deleted"
                tenantB, "other tenant", "current"
                tenantA, "pay rent", "completed"
                tenantA, "water plants", "current"
            ]

        Assert.Equal<(string * string * string) list>(expected, actual)

        let! recorded =
            connection.QuerySingleAsync<string> "select fingerprint from projection_fingerprint where name = 'todo'"

        Assert.Equal(projection.Fingerprint, recorded)
    }

module UpcastingTests

open System
open System.Text.Json.Nodes
open System.Threading
open Dapper
open Marten
open Microsoft.Extensions.DependencyInjection
open Npgsql
open EventSourcing
open Xunit
open Shared
open Projections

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
        // Burn a sequence value so the event table has gaps, as a real one does (rolled
        // back transactions leave them). Marten's high-water detection then has to wait
        // out the gaps, which is where an open transaction on another connection would
        // stall a rebuild.
        let! _ = connection.ExecuteAsync "select nextval('mt_events_sequence')"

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

// The events as they are stored, frozen. Each is a shape some version of the code
// wrote: a flat camelCase payload under the event type alias pinned in StoreConfig.
// Never edit these to match new code: when the code changes, add a new shape and keep
// the old one for as long as such events can exist.

/// v1: before priorities. Retired; read through the upcaster in EventUpcasters.
let private createdV1 (id: Guid) (description: string) =
    "todo_created",
    "EventUpcasters+CreatedDataV1, Server",
    $"""{{"id":"{id}","description":"{description}"}}"""

/// v2: with a priority. The current shape.
let private createdV2 (id: Guid) (description: string) (priority: string) =
    "todo_created_v2",
    "Shared.TodoEvent+TodoCreatedV2, Shared",
    $"""{{"id":"{id}","description":"{description}","priority":"{priority}"}}"""

let private completed =
    "todo_completed", "Shared.TodoEvent+_TodoCompleted, Shared", "{}"

let private deleted =
    "todo_deleted", "Shared.TodoEvent+_TodoDeleted, Shared", "{}"

/// Stored event type names can never change. Aliases are derived from case names, so this
/// is the guard against a rename: add a line when an event ships, and never edit one.
/// New events don't need a line to work, only to be protected.
[<Fact>]
let ``the aliases of shipped todo events have not changed`` () =
    let shipped =
        [
            "TodoCreatedV2", "todo_created_v2"
            "TodoCompleted", "todo_completed"
            "TodoDeleted", "todo_deleted"
        ]

    let current = StoreConfig.todoEvents.Aliases
    let missing = shipped |> List.filter (fun pair -> not (List.contains pair current))
    Assert.True(missing.IsEmpty, $"Shipped aliases changed or were removed: %A{missing}")

let private ignoreConfiguration (_: IServiceCollection) = ()

[<Fact>]
let ``a v1 TodoCreated is upcast to v2 with medium priority when read`` () =
    task {
        use! app = TestDatabase.create ignoreConfiguration
        let store = app.Services.GetRequiredService<IDocumentStore>()
        do! store.Storage.ApplyAllConfiguredChangesToDatabaseAsync()

        let streamId = Guid.NewGuid()
        let typeName, dotnetType, json = createdV1 streamId "old todo"
        use connection = app.OpenConnection()
        do! insertEvent connection tenantA streamId 1L typeName dotnetType json

        use session = store.LightweightSession tenantA
        let! events = session.Events.FetchStreamAsync streamId
        let current = events |> Seq.map _.Data |> List.ofSeq

        let expected: CreatedData =
            {
                Id = streamId
                Description = "old todo"
                Priority = Medium
            }

        Assert.Equal<obj list>([ box (TodoCreatedV2 expected) ], current)
    }

[<CLIMutable>]
type private StoredEvent = { event_type: string; json: string }

[<Fact>]
let ``a new todo is stored as TodoCreatedV2 and keeps its priority`` () =
    task {
        use! app = TestDatabase.create ignoreConfiguration
        do! Reconciler.reconcile app.Services CancellationToken.None

        let store = app.Services.GetRequiredService<IDocumentStore>()
        let dataSource = app.Services.GetRequiredService<NpgsqlDataSource>()
        let projection = app.Services.GetRequiredService<TodoProjection>()
        let storage = EventStore.EventStorage(store, dataSource, projection.TableName)

        let id = Guid.NewGuid()

        let data: CreatedData =
            {
                Id = id
                Description = "write tests"
                Priority = High
            }

        do! storage.AddTodo(tenantA, data)
        let! found = storage.GetTodo(tenantA, id)
        let todo = Option.get found

        Assert.Equal("high", todo.Priority)

        // The stored shape must match the frozen v2 fixture the rebuild test replays.
        // jsonb reorders object keys, so compare the JSON structurally.
        use connection = app.OpenConnection()

        let! stored =
            connection.QuerySingleAsync<StoredEvent>(
                "select type as event_type, data::text as json from mt_events where stream_id = @id",
                {| id = id |}
            )

        let expectedType, _, expectedJson = createdV2 id "write tests" "high"
        let expectedNode = JsonNode.Parse expectedJson
        let storedNode = JsonNode.Parse stored.json

        Assert.Equal(expectedType, stored.event_type)
        Assert.True(JsonNode.DeepEquals(expectedNode, storedNode), $"Stored JSON was {stored.json}")
    }

[<CLIMutable>]
type private Row =
    {
        tenant_id: string
        description: string
        priority: string
        status: string
    }

/// The guard for the whole versioning approach: history written by every earlier
/// version of the code, in every shape it ever used, must still rebuild into the
/// current projection table.
[<Fact(Timeout = 60000)>]
let ``history in every event shape rebuilds into the current projection table`` () =
    task {
        use! app = TestDatabase.create ignoreConfiguration
        let store = app.Services.GetRequiredService<IDocumentStore>()
        do! store.Storage.ApplyAllConfiguredChangesToDatabaseAsync()

        let completedLater = Guid.NewGuid()
        let v1ThenDeleted = Guid.NewGuid()
        let untouched = Guid.NewGuid()
        let deletedThenCompleted = Guid.NewGuid()
        let otherTenant = Guid.NewGuid()

        let history =
            [
                tenantA, completedLater, [ createdV2 completedLater "pay rent" "high"; completed ]
                tenantA, v1ThenDeleted, [ createdV1 v1ThenDeleted "old todo"; deleted ]
                tenantA, untouched, [ createdV2 untouched "water plants" "low" ]
                // Deleted wins over a later completion.
                tenantA,
                deletedThenCompleted,
                [ createdV2 deletedThenCompleted "call bank" "medium"; deleted; completed ]
                tenantB, otherTenant, [ createdV1 otherTenant "other tenant" ]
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
            connection.QueryAsync<Row>
                $"select tenant_id, description, priority, status from {table} order by description"

        let actual =
            rows
            |> Seq.map (fun row -> row.tenant_id, row.description, row.priority, row.status)
            |> List.ofSeq

        let expected =
            [
                tenantA, "call bank", "medium", "deleted"
                tenantA, "old todo", "medium", "deleted"
                tenantB, "other tenant", "medium", "current"
                tenantA, "pay rent", "high", "completed"
                tenantA, "water plants", "low", "current"
            ]

        Assert.Equal<(string * string * string * string) list>(expected, actual)

        let! recorded =
            connection.QuerySingleAsync<string> "select fingerprint from projection_fingerprint where name = 'todo'"

        Assert.Equal(projection.Fingerprint, recorded)
    }

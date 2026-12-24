module EventTypesTests

open System
open Dapper
open Marten
open Microsoft.Extensions.DependencyInjection
open Xunit
open EventSourcing.EventTypes
open EventSourcing.EventWriter
open TestDomain

[<CLIMutable>]
type private StoredEvent = { event_type: string; json: string }

let private tenant = "tenant-a"

let private ignoreConfiguration (_: IServiceCollection) = ()

let private append (written: NoteEvent list) =
    task {
        let! app = TestDatabase.create ignoreConfiguration
        let store = app.Services.GetRequiredService<IDocumentStore>()
        do! store.Storage.ApplyAllConfiguredChangesToDatabaseAsync()
        let streamId = Guid.NewGuid()

        for event in written do
            do!
                events {
                    use_store store
                    use_tenant_id tenant
                    append streamId event
                    save
                }
                |> Async.StartAsTask

        return app, store, streamId
    }

[<Fact>]
let ``every event shape is stored under its pinned alias as flat camelCase JSON`` () =
    task {
        let moved = NoteMoved { Folder = "inbox"; Position = 2 }

        let! app, _, streamId =
            append [ NoteAdded "milk"; NoteEdited "oat milk"; moved; NoteArchived ]

        use _ = app
        use connection = app.OpenConnection()

        let! stored =
            connection.QueryAsync<StoredEvent>(
                "select type as event_type, data::text as json from mt_events where stream_id = @streamId order by version",
                {| streamId = streamId |}
            )

        let actual = stored |> Seq.map (fun row -> row.event_type, row.json) |> List.ofSeq

        let expected =
            [
                "note_added", """{"body": "milk"}"""
                "note_edited", """{"body": "oat milk"}"""
                "note_moved", """{"folder": "inbox", "position": 2}"""
                "note_archived", "{}"
            ]

        Assert.Equal<(string * string) list>(expected, actual)
    }

[<Fact>]
let ``stored events read back as the same union values`` () =
    task {
        let moved = NoteMoved { Folder = "inbox"; Position = 2 }
        let written = [ NoteAdded "milk"; NoteEdited "oat milk"; moved; NoteArchived ]
        let! app, store, streamId = append written
        use _ = app

        use session = store.LightweightSession tenant
        let! stored = session.Events.FetchStreamAsync streamId
        let read = stored |> Seq.map (fun event -> event.Data :?> NoteEvent) |> List.ofSeq

        Assert.Equal<NoteEvent list>(written, read)
    }

[<Fact>]
let ``aliases default to the snake_case of the case name`` () =
    let expected =
        [
            "NoteAdded", "note_added"
            "NoteEdited", "note_edited"
            "NoteMoved", "note_moved"
            "NoteArchived", "note_archived"
        ]

    Assert.Equal<(string * string) list>(expected, noteEvents.Aliases)

[<Theory>]
[<InlineData("TodoCompleted", "todo_completed")>]
[<InlineData("TodoCreatedV2", "todo_created_v2")>]
[<InlineData("V2Created", "v2_created")>]
[<InlineData("HTTPRequestSent", "http_request_sent")>]
[<InlineData("Archived", "archived")>]
let ``snakeCase splits words, digits and acronyms`` (name: string, expected: string) =
    Assert.Equal(expected, snakeCase name)

type CollidingEvent =
    | FooBar
    | Foo_Bar

[<Fact>]
let ``two cases that derive the same alias are rejected at startup`` () =
    let error =
        Assert.Throws<InvalidOperationException>(fun () -> eventUnion<CollidingEvent>() |> ignore)

    Assert.Contains("alias used twice: foo_bar", error.Message)

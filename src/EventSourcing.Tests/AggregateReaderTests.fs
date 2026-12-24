module AggregateReaderTests

open System
open Marten
open Microsoft.Extensions.DependencyInjection
open Xunit
open TestDomain
open EventSourcing.EventWriter
open EventSourcing.AggregateReader

let private tenantA = "tenant-a"
let private tenantB = "tenant-b"

let private ignoreConfiguration (_: IServiceCollection) = ()

let private startStore () =
    task {
        let! app = TestDatabase.create ignoreConfiguration
        let store = app.Services.GetRequiredService<IDocumentStore>()
        do! store.Storage.ApplyAllConfiguredChangesToDatabaseAsync()
        return app, store
    }

let private added = NoteAdded "history"
let private edited = NoteEdited "edited"

let private writeNote (store: IDocumentStore) (tenantId: string) (streamId: Guid) =
    events {
        use_store store
        use_tenant_id tenantId
        start_stream streamId added
        append streamId edited
        save
    }
    |> Async.StartAsTask

let private expectInvalid (work: Async<'a>) =
    Assert.ThrowsAsync<InvalidOperationException>(fun () -> Async.StartAsTask work :> System.Threading.Tasks.Task)

[<Fact>]
let ``an existing stream is rebuilt into the aggregate`` () =
    task {
        let! app, store = startStore ()
        use _ = app
        let streamId = Guid.NewGuid()
        do! writeNote store tenantA streamId

        let! found =
            aggregate<NoteHistory> {
                use_store store
                use_tenant_id tenantA
                stream streamId
            }
            |> Async.StartAsTask

        let history = Option.get found
        Assert.Equal(streamId, history.Id)
        Assert.Equal<NoteEvent list>([ added; edited ], history.Events)
    }

[<Fact>]
let ``a missing stream is None`` () =
    task {
        let! app, store = startStore ()
        use _ = app

        let! found =
            aggregate<NoteHistory> {
                use_store store
                use_tenant_id tenantA
                stream (Guid.NewGuid())
            }
            |> Async.StartAsTask

        Assert.Equal(None, found)
    }

[<Fact>]
let ``a stream is invisible to another tenant`` () =
    task {
        let! app, store = startStore ()
        use _ = app
        let streamId = Guid.NewGuid()
        do! writeNote store tenantA streamId

        let! found =
            aggregate<NoteHistory> {
                use_store store
                use_tenant_id tenantB
                stream streamId
            }
            |> Async.StartAsTask

        Assert.Equal(None, found)
    }

[<Fact>]
let ``a missing store, tenant or stream fails with a clear message`` () =
    task {
        let! app, store = startStore ()
        use _ = app
        let streamId = Guid.NewGuid()

        let noStore =
            aggregate<NoteHistory> {
                use_tenant_id tenantA
                stream streamId
            }

        let noTenant =
            aggregate<NoteHistory> {
                use_store store
                stream streamId
            }

        let noStream =
            aggregate<NoteHistory> {
                use_store store
                use_tenant_id tenantA
            }

        let! storeError = expectInvalid noStore
        Assert.Contains("use_store", storeError.Message)
        let! tenantError = expectInvalid noTenant
        Assert.Contains("use_tenant_id", tenantError.Message)
        let! streamError = expectInvalid noStream
        Assert.Contains("stream", streamError.Message)
    }

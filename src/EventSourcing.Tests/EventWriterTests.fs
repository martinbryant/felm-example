module EventWriterTests

open System
open Marten
open Microsoft.Extensions.DependencyInjection
open Xunit
open TestDomain
open EventSourcing.EventWriter

let private ignoreConfiguration (_: IServiceCollection) = ()

let private firstEdit = NoteEdited "first edit"
let private secondEdit = NoteEdited "second edit"

let private tenantA = "tenant-a"
let private tenantB = "tenant-b"

let private startStore () =
    task {
        let! app = TestDatabase.create ignoreConfiguration
        let store = app.Services.GetRequiredService<IDocumentStore>()
        do! store.Storage.ApplyAllConfiguredChangesToDatabaseAsync()
        return app, store
    }

let private fetch (store: IDocumentStore) (tenantId: string) (streamId: Guid) =
    task {
        use session = store.LightweightSession tenantId
        let! stored = session.Events.FetchStreamAsync streamId
        return stored |> Seq.map _.Data |> List.ofSeq
    }

[<Fact>]
let ``a single append lands in the tenant's stream`` () =
    task {
        let! app, store = startStore ()
        use _ = app
        let streamId = Guid.NewGuid()

        do!
            events {
                use_store store
                use_tenant_id tenantA
                append streamId firstEdit
                save
            }
            |> Async.StartAsTask

        let! stored = fetch store tenantA streamId
        Assert.Equal<obj list>([ box firstEdit ], stored)
    }

[<Fact>]
let ``two appends in one expression are both stored in order`` () =
    task {
        let! app, store = startStore ()
        use _ = app
        let streamId = Guid.NewGuid()

        do!
            events {
                use_store store
                use_tenant_id tenantA
                append streamId firstEdit
                append streamId secondEdit
                save
            }
            |> Async.StartAsTask

        let! stored = fetch store tenantA streamId
        Assert.Equal<obj list>([ box firstEdit; box secondEdit ], stored)
    }

[<Fact>]
let ``an expression with no appends does nothing`` () =
    task {
        let! app, store = startStore ()
        use _ = app

        do!
            events {
                use_store store
                use_tenant_id tenantA
                save
            }
            |> Async.StartAsTask
    }

[<Fact>]
let ``events without a save fail`` () =
    task {
        let! app, store = startStore ()
        use _ = app
        let streamId = Guid.NewGuid()

        let work =
            events {
                use_store store
                use_tenant_id tenantA
                append streamId firstEdit
            }

        let! error =
            Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                Async.StartAsTask work :> System.Threading.Tasks.Task)

        Assert.Contains("save", error.Message)

        let! stored = fetch store tenantA streamId
        Assert.Empty stored
    }

[<Fact>]
let ``a missing store or tenant id fails`` () =
    task {
        let! app, store = startStore ()
        use _ = app
        let streamId = Guid.NewGuid()

        let noStore =
            events {
                use_tenant_id tenantA
                append streamId firstEdit
                save
            }

        let noTenant =
            events {
                use_store store
                append streamId firstEdit
                save
            }

        let! storeError =
            Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                Async.StartAsTask noStore :> System.Threading.Tasks.Task)

        Assert.Contains("use_store", storeError.Message)

        let! tenantError =
            Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                Async.StartAsTask noTenant :> System.Threading.Tasks.Task)

        Assert.Contains("use_tenant_id", tenantError.Message)
    }

[<Fact>]
let ``a stream is invisible to another tenant`` () =
    task {
        let! app, store = startStore ()
        use _ = app
        let streamId = Guid.NewGuid()

        do!
            events {
                use_store store
                use_tenant_id tenantA
                append streamId firstEdit
                save
            }
            |> Async.StartAsTask

        let! other = fetch store tenantB streamId
        Assert.Empty other
    }

[<Fact>]
let ``start_stream creates a stream and a later append in the same expression joins it`` () =
    task {
        let! app, store = startStore ()
        use _ = app
        let streamId = Guid.NewGuid()

        let added = NoteAdded "new"

        do!
            events {
                use_store store
                use_tenant_id tenantA
                start_stream streamId added
                append streamId firstEdit
                save
            }
            |> Async.StartAsTask

        let! stored = fetch store tenantA streamId
        Assert.Equal<obj list>([ box added; box firstEdit ], stored)
    }

[<Fact>]
let ``start_stream fails when the stream already exists`` () =
    task {
        let! app, store = startStore ()
        use _ = app
        let streamId = Guid.NewGuid()

        let start =
            events {
                use_store store
                use_tenant_id tenantA
                start_stream streamId firstEdit
                save
            }

        do! Async.StartAsTask start

        let! _ =
            Assert.ThrowsAnyAsync<exn>(fun () -> Async.StartAsTask start :> System.Threading.Tasks.Task)

        let! stored = fetch store tenantA streamId
        Assert.Equal<obj list>([ box firstEdit ], stored)
    }

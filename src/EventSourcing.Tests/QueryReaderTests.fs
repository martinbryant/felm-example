module QueryReaderTests

open System
open System.Threading
open Dapper.FSharp.PostgreSQL
open Microsoft.Extensions.DependencyInjection
open Npgsql
open EventSourcing
open Xunit
open TestDomain
open EventSourcing.EventWriter
open EventSourcing.QueryReader

let private tenantA = "tenant-a"
let private tenantB = "tenant-b"

let private ignoreConfiguration (_: IServiceCollection) = ()

let private createNote (app: TestDatabase.TestApp) (tenantId: string) (description: string) =
    task {
        let store = app.Services.GetRequiredService<Marten.IDocumentStore>()
        let id = Guid.NewGuid()

        do!
            events {
                use_store store
                use_tenant_id tenantId
                start_stream id (NoteAdded description)
                save
            }
            |> Async.StartAsTask

        return id
    }

let private start () =
    task {
        let! app = TestDatabase.create ignoreConfiguration
        do! Reconciler.reconcile app.Services CancellationToken.None
        let dataSource = app.Services.GetRequiredService<NpgsqlDataSource>()
        let projection = app.Services.GetRequiredService<NoteProjection>()
        let table = table'<NoteRow> projection.TableName
        return app, dataSource, table
    }

let private expectInvalid (work: Async<'a>) =
    Assert.ThrowsAsync<InvalidOperationException>(fun () -> Async.StartAsTask work :> System.Threading.Tasks.Task)

[<Fact>]
let ``rows returns the mapped rows for one tenant in order`` () =
    task {
        let! app, dataSource, table = start ()
        use _ = app
        let! _ = createNote app tenantA "first"
        let! _ = createNote app tenantA "second"
        let! _ = createNote app tenantB "other tenant"

        // Dapper.FSharp reads captured locals, not module-level values.
        let tenant = tenantA

        let everything =
            select {
                for noteRow in table do
                    where (noteRow.tenant_id = tenant)
                    orderBy noteRow.created
            }

        let! descriptions =
            rows {
                use_data_source dataSource
                query everything
                map (fun (noteRow: NoteRow) -> noteRow.body)
            }
            |> Async.StartAsTask

        Assert.Equal<string list>([ "first"; "second" ], descriptions)
    }

[<Fact>]
let ``row returns Some for a hit and None for a miss`` () =
    task {
        let! app, dataSource, table = start ()
        use _ = app
        let! id = createNote app tenantA "find me"

        let hitQuery =
            select {
                for noteRow in table do
                    where (noteRow.id = id)
            }

        let missingId = Guid.NewGuid()

        let missQuery =
            select {
                for noteRow in table do
                    where (noteRow.id = missingId)
            }

        let! hit =
            row {
                use_data_source dataSource
                query hitQuery
                map (fun (noteRow: NoteRow) -> noteRow.body)
            }
            |> Async.StartAsTask

        let! miss =
            row {
                use_data_source dataSource
                query missQuery
                map (fun (noteRow: NoteRow) -> noteRow.body)
            }
            |> Async.StartAsTask

        Assert.Equal(Some "find me", hit)
        Assert.Equal(None, miss)
    }

[<Fact>]
let ``a missing data source, query or map fails with a clear message`` () =
    task {
        let! app, dataSource, table = start ()
        use _ = app

        let tenant = tenantA

        let anyQuery =
            select {
                for noteRow in table do
                    where (noteRow.tenant_id = tenant)
            }

        let mapper (noteRow: NoteRow) = noteRow.body

        let noDataSource =
            rows {
                query anyQuery
                map mapper
            }

        let noQuery =
            rows {
                use_data_source dataSource
                map mapper
            }

        let noMap =
            rows {
                use_data_source dataSource
                query anyQuery
            }

        let! sourceError = expectInvalid noDataSource
        Assert.Contains("use_data_source", sourceError.Message)
        let! queryError = expectInvalid noQuery
        Assert.Contains("query", queryError.Message)
        let! mapError = expectInvalid noMap
        Assert.Contains("map", mapError.Message)
    }

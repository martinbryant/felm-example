module QueryReaderTests

open System
open System.Threading
open Dapper.FSharp.PostgreSQL
open Microsoft.Extensions.DependencyInjection
open Npgsql
open Xunit
open Shared
open Projections
open EventWriter
open QueryReader

let private tenantA = "tenant-a"
let private tenantB = "tenant-b"

[<CLIMutable>]
type private DescriptionRow = { description: string }

let private ignoreConfiguration (_: IServiceCollection) = ()

let private createTodo (app: TestDatabase.TestApp) (tenantId: string) (description: string) =
    task {
        let store = app.Services.GetRequiredService<Marten.IDocumentStore>()
        let id = Guid.NewGuid()

        let data: CreatedData =
            {
                Id = id
                Description = description
                Priority = Medium
            }

        do!
            events {
                use_store store
                use_tenant_id tenantId
                start_stream id (TodoCreatedV2 data)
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
        let projection = app.Services.GetRequiredService<TodoProjection>()
        let table = table'<EventStore.TodoRow> projection.TableName
        return app, dataSource, table
    }

let private expectInvalid (work: Async<'a>) =
    Assert.ThrowsAsync<InvalidOperationException>(fun () -> Async.StartAsTask work :> System.Threading.Tasks.Task)

[<Fact>]
let ``rows returns the mapped rows for one tenant in order`` () =
    task {
        let! app, dataSource, table = start ()
        use _ = app
        let! _ = createTodo app tenantA "first"
        let! _ = createTodo app tenantA "second"
        let! _ = createTodo app tenantB "other tenant"

        // Dapper.FSharp reads captured locals, not module-level values.
        let tenant = tenantA

        let everything =
            select {
                for todoRow in table do
                    where (todoRow.tenant_id = tenant)
                    orderBy todoRow.created
            }

        let! descriptions =
            rows {
                use_data_source dataSource
                query everything
                map (fun (todoRow: EventStore.TodoRow) -> todoRow.description)
            }
            |> Async.StartAsTask

        Assert.Equal<string list>([ "first"; "second" ], descriptions)
    }

[<Fact>]
let ``row returns Some for a hit and None for a miss`` () =
    task {
        let! app, dataSource, table = start ()
        use _ = app
        let! id = createTodo app tenantA "find me"

        let hitQuery =
            select {
                for todoRow in table do
                    where (todoRow.id = id)
            }

        let missingId = Guid.NewGuid()

        let missQuery =
            select {
                for todoRow in table do
                    where (todoRow.id = missingId)
            }

        let! hit =
            row {
                use_data_source dataSource
                query hitQuery
                map (fun (todoRow: EventStore.TodoRow) -> todoRow.description)
            }
            |> Async.StartAsTask

        let! miss =
            row {
                use_data_source dataSource
                query missQuery
                map (fun (todoRow: EventStore.TodoRow) -> todoRow.description)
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
                for todoRow in table do
                    where (todoRow.tenant_id = tenant)
            }

        let mapper (todoRow: EventStore.TodoRow) = todoRow.description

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

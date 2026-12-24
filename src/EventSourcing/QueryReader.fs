module EventSourcing.QueryReader

open Dapper.FSharp.PostgreSQL
open Npgsql

/// What a `rows { ... }` or `row { ... }` expression has collected so far. Nothing
/// touches the database until the expression runs.
type QueryState<'result> =
    {
        DataSource: NpgsqlDataSource option
        Query: SelectQuery option
        Read: (NpgsqlConnection -> SelectQuery -> Async<'result list>) option
    }

let private emptyState<'result> : QueryState<'result> =
    {
        DataSource = None
        Query = None
        Read = None
    }

let private run (state: QueryState<'result>) : Async<'result list> =
    async {
        let dataSource =
            match state.DataSource with
            | Some dataSource -> dataSource
            | None -> invalidOp "query: missing use_data_source"

        let query =
            match state.Query with
            | Some query -> query
            | None -> invalidOp "query: missing query"

        let read =
            match state.Read with
            | Some read -> read
            | None -> invalidOp "query: missing map"

        use! connection = Async.AwaitTask(dataSource.OpenConnectionAsync().AsTask())
        return! read connection query
    }

/// The operations shared by `rows` and `row`; they differ only in what `Run` returns.
type QueryBuilderBase() =
    member _.Yield(_: unit) : QueryState<'result> = emptyState

    [<CustomOperation("use_data_source")>]
    member _.UseDataSource(state: QueryState<'result>, dataSource: NpgsqlDataSource) =
        { state with
            DataSource = Some dataSource
        }

    /// The Dapper.FSharp `select { ... }` to run.
    [<CustomOperation("query")>]
    member _.Query(state: QueryState<'result>, query: SelectQuery) = { state with Query = Some query }

    /// Turns each row (`'row`, the type the query's table is declared with) into a result.
    [<CustomOperation("map")>]
    member _.Map(state: QueryState<'previous>, mapper: 'row -> 'result) : QueryState<'result> =
        let read (connection: NpgsqlConnection) (query: SelectQuery) =
            async {
                let! found = Async.AwaitTask(connection.SelectAsync<'row> query)
                return found |> Seq.map mapper |> List.ofSeq
            }

        {
            DataSource = state.DataSource
            Query = state.Query
            Read = Some read
        }

/// Runs a select and returns every mapped row:
///
///     rows {
///         use_data_source dataSource
///         query todosQuery
///         map toTodo
///     }
///
/// The result is an `Async<'result list>` that does nothing until run. A missing
/// `use_data_source`, `query` or `map` fails when it runs.
type RowsBuilder() =
    inherit QueryBuilderBase()

    member _.Run(state: QueryState<'result>) : Async<'result list> = run state

/// As `rows`, but returns the first mapped row, or `None` when the query finds nothing.
type RowBuilder() =
    inherit QueryBuilderBase()

    member _.Run(state: QueryState<'result>) : Async<'result option> =
        async {
            let! found = run state
            return List.tryHead found
        }

let rows = RowsBuilder()
let row = RowBuilder()

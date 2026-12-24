module EventSourcing.Reconciler

open System
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open JasperFx.Events.Projections
open Dapper
open Dapper.FSharp.PostgreSQL
open Marten
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Npgsql
open EventSourcing.VersionedProjection

/// Arbitrary constant: every instance takes this Postgres advisory lock while
/// reconciling, so only one of them rebuilds when several start together.
let private lockKey = 7_301_001L

let private markerDdl =
    """
    create table if not exists projection_fingerprint (
        name text primary key,
        fingerprint text not null,
        table_name text not null,
        last_sequence bigint not null,
        rebuilt_at timestamptz not null
    )"""

/// A row of `projection_fingerprint`; field names are the column names.
[<CLIMutable>]
type FingerprintRow =
    {
        name: string
        fingerprint: string
        table_name: string
        last_sequence: int64
        rebuilt_at: DateTime
    }

let private markerTable = table'<FingerprintRow> "projection_fingerprint"

let private storedFingerprint (connection: NpgsqlConnection) (key: string) =
    task {
        let! rows =
            select {
                for row in markerTable do
                    where (row.name = key)
            }
            |> connection.SelectAsync<FingerprintRow>

        return rows |> Seq.tryHead |> Option.map _.fingerprint
    }

let private currentSequence (connection: NpgsqlConnection) =
    connection.ExecuteScalarAsync<int64> "select coalesce(max(seq_id), 0) from mt_events"

/// Saves the marker: an update when one already exists, otherwise an insert. Safe
/// without an upsert because the caller holds the reconcile lock.
let private record
    (connection: NpgsqlConnection)
    (projection: VersionedProjection)
    (existing: string option)
    (sequence: int64)
    =
    task {
        let key = projection.Key

        let row =
            {
                name = key
                fingerprint = projection.Fingerprint
                table_name = projection.TableName
                last_sequence = sequence
                rebuilt_at = DateTime.UtcNow
            }

        match existing with
        | Some _ ->
            let! _ =
                update {
                    for marker in markerTable do
                        set row
                        where (marker.name = key)
                }
                |> connection.UpdateAsync

            return ()
        | None ->
            let! _ =
                insert {
                    into markerTable
                    value row
                }
                |> connection.InsertAsync

            return ()
    }

let private rebuild (store: IDocumentStore) (projection: VersionedProjection) (cancellation: CancellationToken) =
    task {
        use! daemon = store.BuildProjectionDaemonAsync()
        let baseProjection = projection :> ProjectionBase
        let projectionName = baseProjection.Name
        do! daemon.RebuildProjectionAsync(projectionName, cancellation)
    }

/// Runs `work` holding a session-level advisory lock, and always releases it, even if
/// `work` throws (the error is rethrown afterwards; if both `work` and the unlock fail,
/// `work`'s error wins). Cancellation only interrupts waiting for the lock, never the
/// unlock. The lock must not be taken inside a
/// transaction: Marten's rebuild waits for any open transaction in the database that
/// might still fill a gap in the event sequence, so a transaction held open across the
/// rebuild stalls it forever. Nor can we rely on the pool to drop the lock: Npgsql only
/// resets a session when the connection is next taken from the pool, so it would stay
/// held while idle. `task` can't await inside `finally`, hence the explicit capture.
let withAdvisoryLock
    (connection: NpgsqlConnection)
    (key: int64)
    (cancellation: CancellationToken)
    (work: unit -> Task)
    : Task =
    task {
        let lockCommand =
            CommandDefinition($"select pg_advisory_lock({key})", cancellationToken = cancellation)

        let! _ = connection.ExecuteAsync lockCommand

        let! failure =
            task {
                try
                    do! work ()
                    return None
                with error ->
                    return Some error
            }

        let unlockCommand = CommandDefinition $"select pg_advisory_unlock({key})"

        let! unlockFailure =
            task {
                try
                    let! _ = connection.ExecuteAsync unlockCommand
                    return None
                with error ->
                    return Some error
            }

        failure
        |> Option.orElse unlockFailure
        |> Option.iter (fun error -> ExceptionDispatchInfo.Capture(error).Throw())
    }

/// Brings every registered `VersionedProjection` up to date:
///  1. create any missing tables (Marten schema migration),
///  2. for each projection whose fingerprint differs from the stored one, replay all
///     events into its (new, empty) table and record the new fingerprint together with
///     the event sequence the rebuild started from.
/// Old versioned tables are left in place; retiring them belongs to deploy cutover.
/// Normally run through `ProjectionReconciler` so it happens before the host listens.
let reconcile (services: IServiceProvider) (cancellation: CancellationToken) : Task =
    task {
        let store = services.GetRequiredService<IDocumentStore>()
        let dataSource = services.GetRequiredService<NpgsqlDataSource>()
        let loggerFactory = services.GetRequiredService<ILoggerFactory>()
        let logger = loggerFactory.CreateLogger "Reconciler"
        let projections = services.GetServices<VersionedProjection>() |> List.ofSeq

        do! store.Storage.ApplyAllConfiguredChangesToDatabaseAsync()

        // The lock lives on its own connection so the rebuild's work on other connections
        // isn't affected by it.
        use! lockConnection = dataSource.OpenConnectionAsync cancellation
        use! connection = dataSource.OpenConnectionAsync cancellation
        let! _ = connection.ExecuteAsync markerDdl

        let reconcileProjection (projection: VersionedProjection) =
            task {
                let! stored = storedFingerprint connection projection.Key
                let isCurrent = stored = Some projection.Fingerprint

                if isCurrent then
                    logger.LogInformation(
                        "Projection {Name} is current ({Fingerprint})",
                        projection.Key,
                        projection.Fingerprint
                    )
                else
                    logger.LogInformation(
                        "Rebuilding projection {Name} into {Table} (was {Stored})",
                        projection.Key,
                        projection.TableName,
                        stored
                    )

                    let! sequence = currentSequence connection

                    // Normally the table is brand new, but an earlier rebuild may have been
                    // interrupted part way, and Marten doesn't clear a custom table itself.
                    let! _ = connection.ExecuteAsync $"truncate table {projection.TableName}"
                    do! rebuild store projection cancellation
                    do! record connection projection stored sequence
            }

        let reconcileAll () =
            task {
                for projection in projections do
                    do! reconcileProjection projection
            }
            :> Task

        do! withAdvisoryLock lockConnection lockKey cancellation reconcileAll
    }

/// Runs `reconcile` in `StartingAsync`. The host runs every service's StartingAsync
/// before any StartAsync, and the web server only starts listening in its StartAsync,
/// so nothing is served until the projection tables are ready.
/// Register with `services.AddHostedService<ProjectionReconciler>()`.
type ProjectionReconciler(services: IServiceProvider) =
    interface IHostedLifecycleService with
        member _.StartingAsync(cancellation: CancellationToken) = reconcile services cancellation
        member _.StartAsync(_: CancellationToken) = Task.CompletedTask
        member _.StartedAsync(_: CancellationToken) = Task.CompletedTask
        member _.StopAsync(_: CancellationToken) = Task.CompletedTask
        member _.StoppingAsync(_: CancellationToken) = Task.CompletedTask
        member _.StoppedAsync(_: CancellationToken) = Task.CompletedTask

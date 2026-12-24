module ReconcilerTests

open System
open System.Threading
open System.Threading.Tasks
open Dapper
open EventSourcing
open Xunit

let private heldAdvisoryLocks (app: TestDatabase.TestApp) (key: int64) =
    task {
        use connection = app.OpenConnection()

        return!
            connection.QuerySingleAsync<int>(
                "select count(*)::int from pg_locks where locktype = 'advisory' and objid = @key",
                {| key = key |}
            )
    }

[<Fact>]
let ``the advisory lock is held while the work runs and released afterwards`` () =
    task {
        use! app = TestDatabase.create ignore
        use lockConnection = app.OpenConnection()
        let mutable heldDuring = 0

        let work () =
            task {
                let! held = heldAdvisoryLocks app 7301002L
                heldDuring <- held
            }
            :> Task

        do! Reconciler.withAdvisoryLock lockConnection 7301002L CancellationToken.None work
        let! heldAfter = heldAdvisoryLocks app 7301002L

        Assert.Equal(1, heldDuring)
        Assert.Equal(0, heldAfter)
    }

/// Npgsql doesn't reset a pooled session until it is next used, so a lock left behind by
/// a failed reconcile would block other instances. The helper must unlock on failure.
[<Fact>]
let ``the advisory lock is released and the error rethrown when the work fails`` () =
    task {
        use! app = TestDatabase.create ignore
        use lockConnection = app.OpenConnection()

        let work () =
            task { failwith "rebuild failed" } :> Task

        let! error =
            Assert.ThrowsAsync<Exception>(fun () ->
                Reconciler.withAdvisoryLock lockConnection 7301003L CancellationToken.None work)

        let! heldAfter = heldAdvisoryLocks app 7301003L

        Assert.Equal("rebuild failed", error.Message)
        Assert.Equal(0, heldAfter)
    }

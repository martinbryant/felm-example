module EventSourcing.VersionedProjection

open System
open System.Security.Cryptography
open System.Text
open Marten.Events.Projections
open Weasel.Postgresql.Tables

/// A short, stable hash of a projection's table shape plus its logic version.
/// Any change to a column, an index or the version produces a different value.
let fingerprint (version: int) (table: Table) : string =
    let createSql = table.ToBasicCreateTableSql()
    let indexSql = table.Indexes |> Seq.map _.ToDDL(table) |> String.concat "\n"
    let text = $"{version}\n{createSql}\n{indexSql}"
    let bytes = Encoding.UTF8.GetBytes text
    let hash = SHA256.HashData bytes
    let hex = Convert.ToHexString hash
    hex.Substring(0, 8).ToLowerInvariant()

/// A projection that owns one table whose name carries its fingerprint, e.g.
/// `todo_3fa9c01b`. Change the table (or bump `version` when the handler SQL
/// changes) and the next startup builds a fresh table and replays the events into it.
///
/// `build` creates the table for a given name. Index names must be derived from that
/// name too: Postgres index names are unique per schema, so old and new tables can't
/// share one.
[<AbstractClass>]
type VersionedProjection(name: string, version: int, build: string -> Table) as this =
    inherit EventProjection()

    let sample = build name
    let fingerprintValue = fingerprint version sample
    let tableName = $"{name}_{fingerprintValue}"

    do
        let table = build tableName
        this.SchemaObjects.Add table

    /// Stable logical key, used as the key in the fingerprint marker table.
    member _.Key = name

    member _.Fingerprint = fingerprintValue

    /// The physical table for this version of the projection.
    member _.TableName = tableName

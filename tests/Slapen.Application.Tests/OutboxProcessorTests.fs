namespace Slapen.Application.Tests

open System
open System.Threading.Tasks
open FsUnit.Xunit
open Npgsql
open Slapen.Application
open Slapen.Data
open Xunit

[<Collection("postgres")>]
type OutboxProcessorTests(fixture: PostgresFixture) =
    let acmeTenantId = Guid.Parse "10000000-0000-0000-0000-000000000001"
    let acmeScope = TenantScope.create acmeTenantId

    let execute sql (parameters: (string * obj) list) =
        task {
            use! connection = fixture.DataSource.OpenConnectionAsync().AsTask()
            use command = new NpgsqlCommand(sql, connection)

            for name, value in parameters do
                command.Parameters.AddWithValue(name, value) |> ignore

            let! _ = command.ExecuteNonQueryAsync()
            return ()
        }

    let scalarInt sql (parameters: (string * obj) list) =
        task {
            use! connection = fixture.DataSource.OpenConnectionAsync().AsTask()
            use command = new NpgsqlCommand(sql, connection)

            for name, value in parameters do
                command.Parameters.AddWithValue(name, value) |> ignore

            let! value = command.ExecuteScalarAsync()
            return Convert.ToInt32 value
        }

    let scalarString sql (parameters: (string * obj) list) =
        task {
            use! connection = fixture.DataSource.OpenConnectionAsync().AsTask()
            use command = new NpgsqlCommand(sql, connection)

            for name, value in parameters do
                command.Parameters.AddWithValue(name, value) |> ignore

            let! value = command.ExecuteScalarAsync()
            return value :?> string
        }

    [<Fact>]
    member _.``outbox processor retries due failures and eventually marks done``() : Task =
        task {
            let outboxId = Guid.Parse "65000000-0000-0000-0000-000000000001"
            let mutable calls = 0

            let! _ =
                OutboxRepository.enqueue
                    fixture.DataSource
                    acmeScope
                    { Id = outboxId
                      Operation = "hub.emit"
                      PayloadJson = """{"event_type":"settlement.posted","event_id":"evt-1","payload":{}}"""
                      IdempotencyKey = Some "evt-1"
                      NextRunAt = DateTimeOffset.Parse "2026-05-05T09:00:00Z" }

            let handler _ =
                task {
                    calls <- calls + 1

                    if calls = 1 then
                        return Error "temporary outage"
                    else
                        return Ok()
                }

            let options =
                { BatchSize = 5
                  MaxAttempts = 3
                  LeaseSeconds = 30
                  RetryDelaySeconds = 1 }

            let! first =
                OutboxProcessor.processDue
                    fixture.DataSource
                    options
                    handler
                    (DateTimeOffset.Parse "2026-05-05T10:00:00Z")

            do!
                execute
                    "update outbox set next_run_at = @now where id = @id"
                    [ "id", outboxId :> obj
                      "now", DateTimeOffset.Parse "2026-05-05T10:00:01Z" :> obj ]

            let! second =
                OutboxProcessor.processDue
                    fixture.DataSource
                    options
                    handler
                    (DateTimeOffset.Parse "2026-05-05T10:00:01Z")

            let! status = scalarString "select status from outbox where id = @id" [ "id", outboxId :> obj ]
            let! attempts = scalarInt "select attempts from outbox where id = @id" [ "id", outboxId :> obj ]

            first.Failed |> should equal 1
            second.Done |> should equal 1
            calls |> should equal 2
            attempts |> should equal 2
            status |> should equal "done"
        }

    [<Fact>]
    member _.``outbox processor dead letters after max attempts``() : Task =
        task {
            let outboxId = Guid.Parse "65000000-0000-0000-0000-000000000002"

            let! _ =
                OutboxRepository.enqueue
                    fixture.DataSource
                    acmeScope
                    { Id = outboxId
                      Operation = "hub.emit"
                      PayloadJson = """{"event_type":"settlement.failed","event_id":"evt-2","payload":{}}"""
                      IdempotencyKey = Some "evt-2"
                      NextRunAt = DateTimeOffset.Parse "2026-05-05T09:00:00Z" }

            let handler _ =
                task { return Error "permanent failure" }

            let options =
                { BatchSize = 5
                  MaxAttempts = 1
                  LeaseSeconds = 30
                  RetryDelaySeconds = 1 }

            let! result =
                OutboxProcessor.processDue
                    fixture.DataSource
                    options
                    handler
                    (DateTimeOffset.Parse "2026-05-05T10:00:00Z")

            let! status = scalarString "select status from outbox where id = @id" [ "id", outboxId :> obj ]

            result.Dead |> should equal 1
            status |> should equal "dead"
        }

    [<Fact>]
    member _.``stale lease owner cannot markDone or markFailed after another owner reclaims an expired lease``() : Task =
        task {
            let outboxId = Guid.NewGuid()
            let t0 = DateTimeOffset.Parse "2026-05-05T11:00:00Z"

            let! _ =
                OutboxRepository.enqueue
                    fixture.DataSource
                    acmeScope
                    { Id = outboxId
                      Operation = "hub.emit"
                      PayloadJson = """{"event_type":"settlement.posted","event_id":"evt-fence-1","payload":{}}"""
                      IdempotencyKey = Some $"evt-fence-{outboxId:N}"
                      NextRunAt = t0.AddSeconds -10.0 }

            let ownerA = $"worker-a-{Guid.NewGuid():N}"
            let ownerB = $"worker-b-{Guid.NewGuid():N}"

            let! leasedByA =
                OutboxRepository.leaseDue fixture.DataSource 50 ownerA t0 (t0.AddSeconds 30.0)

            leasedByA |> List.exists (fun m -> m.Id = outboxId) |> should equal true

            // Lease expires and worker B reclaims the row
            let t1 = t0.AddSeconds 31.0

            let! leasedByB =
                OutboxRepository.leaseDue fixture.DataSource 50 ownerB t1 (t1.AddSeconds 90.0)

            let reclaimed = leasedByB |> List.find (fun m -> m.Id = outboxId)
            reclaimed.Attempts |> should equal 1

            // Stale worker A wakes up late and tries markDone and markFailed: both must be rejected
            let! staleDone = OutboxRepository.markDone fixture.DataSource outboxId ownerA t1
            staleDone |> should equal false

            let! staleFailed =
                OutboxRepository.markFailed
                    fixture.DataSource
                    outboxId
                    ownerA
                    1
                    "stale worker error"
                    (t1.AddSeconds 10.0)
                    t1

            staleFailed |> should equal None

            // Row must still be owned by worker B in_flight with attempts = 1
            let! statusAfterStale = scalarString "select status from outbox where id = @id" [ "id", outboxId :> obj ]
            let! lockedByAfterStale = scalarString "select locked_by from outbox where id = @id" [ "id", outboxId :> obj ]
            let! attemptsAfterStale = scalarInt "select attempts from outbox where id = @id" [ "id", outboxId :> obj ]

            statusAfterStale |> should equal "in_flight"
            lockedByAfterStale |> should equal ownerB
            attemptsAfterStale |> should equal 1

            // Current owner B can still markDone cleanly
            let! activeDone = OutboxRepository.markDone fixture.DataSource outboxId ownerB (t1.AddSeconds 1.0)
            activeDone |> should equal true

            let! finalStatus = scalarString "select status from outbox where id = @id" [ "id", outboxId :> obj ]
            let! finalAttempts = scalarInt "select attempts from outbox where id = @id" [ "id", outboxId :> obj ]

            finalStatus |> should equal "done"
            finalAttempts |> should equal 2
        }

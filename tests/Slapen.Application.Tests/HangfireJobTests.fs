namespace Slapen.Application.Tests

open System
open System.Threading.Tasks
open FsUnit.Xunit
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Primitives
open Slapen.Jobs
open Xunit

type private EmptyConfiguration() =
    interface IConfiguration with
        member _.Item
            with get _ = null
            and set _ _ = ()

        member _.GetChildren() = Seq.empty
        member _.GetReloadToken() = CancellationChangeToken(System.Threading.CancellationToken.None)
        member _.GetSection _ = failwith "not used"

type HangfireJobTests() =
    [<Fact>]
    member _.``registration metadata covers every phase two recurring job``() =
        let registrations = HangfireWiring.registrations 10
        let ids = registrations |> List.map _.JobId

        ids
        |> should
            equal
            [ "slapen-accrual"
              "slapen-settlement-builder"
              "slapen-outbox-processor"
              "slapen-stale-breach-reminder"
              "slapen-stale-ingestion-detector"
              "slapen-outbox-dead-letter-reaper"
              "slapen-contract-lifecycle-rest-backfill"
              "slapen-contract-lifecycle-nats-consumer" ]

    [<Fact>]
    member _.``thin job wrappers expose testable execute methods``() : Task =
        task {
            let now = DateTimeOffset.Parse "2026-05-05T10:00:00Z"
            let! stale = StaleIngestionDetectorJob.execute (fun _ -> Task.FromResult 3) now
            let! reaped = OutboxDeadLetterReaperJob.execute (fun _ -> Task.FromResult 2) now

            stale |> should equal 3
            reaped |> should equal 2
        }

    [<Fact>]
    member _.``jobs runtime options default outbox lease above ecosystem HTTP timeout``() =
        let options = JobsRuntimeOptions.fromConfiguration (EmptyConfiguration())
        options.OutboxLeaseSeconds |> should equal 90

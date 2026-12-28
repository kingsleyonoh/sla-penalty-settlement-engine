namespace Slapen.Application

open System
open System.Threading.Tasks
open Npgsql
open Slapen.Data

type OutboxProcessorOptions =
    { BatchSize: int
      MaxAttempts: int
      LeaseSeconds: int
      RetryDelaySeconds: int }

type OutboxProcessResult = { Done: int; Failed: int; Dead: int }

[<RequireQualifiedAccess>]
module OutboxProcessor =
    let private createLeaseOwner () =
        sprintf "in-process-%s-%s" Environment.MachineName (Guid.NewGuid().ToString("N"))

    let private retryDelaySeconds (options: OutboxProcessorOptions) (attempts: int) =
        let baseDelay = max 1 options.RetryDelaySeconds
        let exponent = min (max 0 attempts) 8
        let computed = float baseDelay * Math.Pow(2.0, float exponent)
        min 3600.0 computed

    let processDue
        (dataSource: NpgsqlDataSource)
        (options: OutboxProcessorOptions)
        (handler: OutboxMessage -> Task<Result<unit, string>>)
        (now: DateTimeOffset)
        : Task<OutboxProcessResult> =
        task {
            let leaseOwner = createLeaseOwner ()
            let lockedUntil = now.AddSeconds(float options.LeaseSeconds)
            let! leased = OutboxRepository.leaseDue dataSource options.BatchSize leaseOwner now lockedUntil
            let mutable doneCount = 0
            let mutable failedCount = 0
            let mutable deadCount = 0

            for message in leased do
                let! handled =
                    task {
                        try
                            return! handler message
                        with ex ->
                            return Error $"outbox_handler_exception: {ex.Message}"
                    }

                match handled with
                | Ok() ->
                    let! marked = OutboxRepository.markDone dataSource message.Id leaseOwner now

                    if marked then
                        doneCount <- doneCount + 1
                | Error error ->
                    let nextRunAt = now.AddSeconds(retryDelaySeconds options message.Attempts)

                    let! status =
                        OutboxRepository.markFailed
                            dataSource
                            message.Id
                            leaseOwner
                            options.MaxAttempts
                            error
                            nextRunAt
                            now

                    match status with
                    | Some "dead" -> deadCount <- deadCount + 1
                    | Some _ -> failedCount <- failedCount + 1
                    | None -> ()

            return
                { Done = doneCount
                  Failed = failedCount
                  Dead = deadCount }
        }

[<RequireQualifiedAccess>]
module HangfireOutboxBoundary =
    type RecurringJobRegistration =
        { JobId: string
          Cron: string
          Description: string }

    let registrations pollIntervalSeconds =
        [ { JobId = "slapen-outbox-processor"
            Cron = sprintf "*/%i * * * * *" pollIntervalSeconds
            Description = "Runs the in-process durable outbox processor." } ]

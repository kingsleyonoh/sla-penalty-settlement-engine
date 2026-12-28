namespace Slapen.Jobs

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Npgsql
open Slapen.Application
open Slapen.Ecosystem

type JobsRuntimeOptions =
    { WorkersEnabled: bool
      OutboxPollIntervalSeconds: int
      OutboxBatchSize: int
      MaxOutboxAttempts: int
      OutboxLeaseSeconds: int
      OutboxRetryDelaySeconds: int
      AutoAccrualEnabled: bool
      ContractLifecycleBackfillIntervalSeconds: int
      MaintenanceIntervalSeconds: int
      NatsBreachSubject: string }

[<RequireQualifiedAccess>]
module JobsRuntimeOptions =
    let private parseInt (config: IConfiguration) (key: string) (fallback: int) (minValue: int) =
        match Int32.TryParse(config[key]) with
        | true, value -> max minValue value
        | false, _ -> fallback

    let private parseBool (config: IConfiguration) (key: string) (fallback: bool) =
        let value = config[key]

        if String.IsNullOrWhiteSpace value then
            fallback
        else
            String.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase)

    let fromConfiguration (config: IConfiguration) : JobsRuntimeOptions =
        let subject =
            let raw = config["NATS_BREACH_SUBJECT"]
            if String.IsNullOrWhiteSpace raw then "contract.obligation.breached" else raw.Trim()

        { WorkersEnabled = parseBool config "SLAPEN_BACKGROUND_WORKERS_ENABLED" true
          OutboxPollIntervalSeconds = parseInt config "OUTBOX_POLL_INTERVAL_SECONDS" 10 1
          OutboxBatchSize = parseInt config "OUTBOX_BATCH_SIZE" 25 1
          MaxOutboxAttempts = parseInt config "MAX_OUTBOX_ATTEMPTS" 10 1
          OutboxLeaseSeconds = parseInt config "OUTBOX_LEASE_SECONDS" 90 5
          OutboxRetryDelaySeconds = parseInt config "SETTLEMENT_RETRY_INITIAL_DELAY_SECONDS" 30 1
          AutoAccrualEnabled = parseBool config "AUTO_ACCRUAL_ENABLED" false
          ContractLifecycleBackfillIntervalSeconds = parseInt config "CONTRACT_LIFECYCLE_BACKFILL_INTERVAL_SECONDS" 900 5
          MaintenanceIntervalSeconds = parseInt config "MAINTENANCE_INTERVAL_SECONDS" 300 5
          NatsBreachSubject = subject }

    let toOutboxOptions (options: JobsRuntimeOptions) : OutboxProcessorOptions =
        { BatchSize = options.OutboxBatchSize
          MaxAttempts = options.MaxOutboxAttempts
          LeaseSeconds = options.OutboxLeaseSeconds
          RetryDelaySeconds = options.OutboxRetryDelaySeconds }

type BackgroundWorkerHealth() =
    let mutable outboxRunning = false
    let mutable outboxLastError: string option = None
    let mutable lastOutboxTickUtc: DateTimeOffset option = None

    member _.MarkOutboxStarted() =
        outboxRunning <- true
        outboxLastError <- None

    member _.MarkOutboxTick(now: DateTimeOffset) =
        lastOutboxTickUtc <- Some now
        outboxLastError <- None

    member _.MarkOutboxError(error: string) = outboxLastError <- Some error

    member _.IsHealthy = outboxRunning && outboxLastError.IsNone
    member _.LastOutboxTickUtc = lastOutboxTickUtc
    member _.LastError = outboxLastError

type OutboxPollingHostedService
    (
        dataSource: NpgsqlDataSource,
        clients: EcosystemClients,
        options: JobsRuntimeOptions,
        health: BackgroundWorkerHealth,
        logger: ILogger<OutboxPollingHostedService>
    ) =
    inherit BackgroundService()

    override _.ExecuteAsync(stoppingToken: CancellationToken) : Task =
        task {
            health.MarkOutboxStarted()

            if not options.WorkersEnabled then
                logger.LogInformation("Slapen outbox background worker is disabled via configuration.")
            else
                let outboxOptions = JobsRuntimeOptions.toOutboxOptions options
                let interval = TimeSpan.FromSeconds(float options.OutboxPollIntervalSeconds)

                while not stoppingToken.IsCancellationRequested do
                    try
                        let now = DateTimeOffset.UtcNow
                        let! result = OutboxWorkerJob.executeWithEcosystem dataSource outboxOptions clients now
                        health.MarkOutboxTick now

                        if result.Done > 0 || result.Failed > 0 || result.Dead > 0 then
                            logger.LogInformation(
                                "Outbox batch processed: done={Done} failed={Failed} dead={Dead}",
                                result.Done,
                                result.Failed,
                                result.Dead
                            )
                    with
                    | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
                    | ex ->
                        health.MarkOutboxError ex.Message
                        logger.LogError(ex, "Outbox background polling tick failed.")

                    try
                        do! Task.Delay(interval, stoppingToken)
                    with :? OperationCanceledException ->
                        ()
        }

type MaintenanceJobsHostedService
    (
        dataSource: NpgsqlDataSource,
        clients: EcosystemClients,
        options: JobsRuntimeOptions,
        logger: ILogger<MaintenanceJobsHostedService>
    ) =
    inherit BackgroundService()

    override _.ExecuteAsync(stoppingToken: CancellationToken) : Task =
        task {
            if not options.WorkersEnabled then
                return ()
            else
                let interval = TimeSpan.FromSeconds(float options.MaintenanceIntervalSeconds)

                while not stoppingToken.IsCancellationRequested do
                    try
                        let now = DateTimeOffset.UtcNow
                        let! deadCount = OutboxDeadLetterReaperJob.executeReap dataSource now
                        let! staleAdapters = StaleIngestionDetectorJob.executeForAllTenants dataSource now

                        let hubEnabled = HubClient.isEnabled (clients.Hub())

                        let! staleBreaches =
                            StaleBreachReminderJob.executeForAllTenants
                                dataSource
                                (TimeSpan.FromHours 24.0)
                                hubEnabled
                                now

                        if options.AutoAccrualEnabled then
                            let! accrued = AccrualJob.executePendingForAllTenants dataSource 50 now

                            if accrued > 0 then
                                logger.LogInformation("Auto-accrual worker accrued {Count} pending breaches.", accrued)

                        if deadCount > 0 || staleAdapters > 0 || staleBreaches > 0 then
                            logger.LogWarning(
                                "Maintenance check: deadOutbox={Dead} staleAdapters={StaleAdapters} staleBreachTenants={StaleBreaches}",
                                deadCount,
                                staleAdapters,
                                staleBreaches
                            )
                    with
                    | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
                    | ex -> logger.LogError(ex, "Maintenance jobs tick failed.")

                    try
                        do! Task.Delay(interval, stoppingToken)
                    with :? OperationCanceledException ->
                        ()
        }

type ContractLifecycleBackfillHostedService
    (
        dataSource: NpgsqlDataSource,
        clients: EcosystemClients,
        options: JobsRuntimeOptions,
        logger: ILogger<ContractLifecycleBackfillHostedService>
    ) =
    inherit BackgroundService()

    override _.ExecuteAsync(stoppingToken: CancellationToken) : Task =
        task {
            let client = clients.ContractLifecycle()

            if not options.WorkersEnabled || not (ContractLifecycleClient.isEnabled client) then
                logger.LogInformation("Contract Lifecycle REST backfill worker disabled (standalone mode).")
            else
                let interval = TimeSpan.FromSeconds(float options.ContractLifecycleBackfillIntervalSeconds)

                while not stoppingToken.IsCancellationRequested do
                    try
                        let! stored =
                            ContractLifecycleRestBackfillJob.executeEnabledTenants
                                dataSource
                                (clients.ContractLifecycle())
                                DateTimeOffset.UtcNow

                        if stored > 0 then
                            logger.LogInformation("Contract Lifecycle REST backfill stored {Stored} breaches.", stored)
                    with
                    | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
                    | ex -> logger.LogError(ex, "Contract Lifecycle REST backfill tick failed.")

                    try
                        do! Task.Delay(interval, stoppingToken)
                    with :? OperationCanceledException ->
                        ()
        }

type ContractLifecycleNatsHostedService
    (
        dataSource: NpgsqlDataSource,
        nats: NatsConnection,
        options: JobsRuntimeOptions,
        logger: ILogger<ContractLifecycleNatsHostedService>
    ) =
    inherit BackgroundService()

    override _.ExecuteAsync(stoppingToken: CancellationToken) : Task =
        task {
            if not options.WorkersEnabled || not (NatsConnection.isEnabled nats) then
                logger.LogInformation("Contract Lifecycle NATS JetStream consumer disabled (standalone mode).")
            else
                while not stoppingToken.IsCancellationRequested do
                    try
                        do!
                            ContractLifecycleNatsConsumer.runDurableConsumer
                                nats
                                dataSource
                                options.NatsBreachSubject
                                (TimeSpan.FromSeconds 2.0)
                                stoppingToken
                    with
                    | :? OperationCanceledException when stoppingToken.IsCancellationRequested -> ()
                    | ex ->
                        logger.LogError(ex, "Contract Lifecycle NATS JetStream consumer error; retrying in 5s.")

                        try
                            do! Task.Delay(TimeSpan.FromSeconds 5.0, stoppingToken)
                        with :? OperationCanceledException ->
                            ()
        }

[<RequireQualifiedAccess>]
module SlapenJobsServiceRegistration =
    let addSlapenJobs (services: IServiceCollection) (_configuration: IConfiguration) =
        services.AddSingleton<JobsRuntimeOptions>(fun sp ->
            JobsRuntimeOptions.fromConfiguration (sp.GetRequiredService<IConfiguration>()))
        |> ignore

        services.AddSingleton<BackgroundWorkerHealth>() |> ignore
        services.AddHostedService<OutboxPollingHostedService>() |> ignore
        services.AddHostedService<MaintenanceJobsHostedService>() |> ignore
        services.AddHostedService<ContractLifecycleBackfillHostedService>() |> ignore
        services.AddHostedService<ContractLifecycleNatsHostedService>() |> ignore
        services

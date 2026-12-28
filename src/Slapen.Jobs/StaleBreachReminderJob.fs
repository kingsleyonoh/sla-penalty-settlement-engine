namespace Slapen.Jobs

open System
open System.Text.Json
open System.Threading.Tasks
open Npgsql
open Slapen.Data

[<RequireQualifiedAccess>]
module StaleBreachReminderJob =
    let execute (runner: DateTimeOffset -> Task<int>) (now: DateTimeOffset) : Task<int> = runner now

    let executeForAllTenants
        (dataSource: NpgsqlDataSource)
        (staleAfter: TimeSpan)
        (enqueueHubEvents: bool)
        (now: DateTimeOffset)
        : Task<int> =
        task {
            let! tenantIds = TenantsRepository.listActiveIds dataSource
            let cutoff = now - staleAfter
            let mutable staleTenants = 0

            for tenantId in tenantIds do
                let scope = TenantScope.create tenantId
                let! count = BreachEventsRepository.countStalePending dataSource scope cutoff

                if count > 0L then
                    staleTenants <- staleTenants + 1

                    if enqueueHubEvents then
                        let dayKey = now.UtcDateTime.ToString("yyyy-MM-dd")
                        let eventId = sprintf "breach-pending-digest-%O-%s" tenantId dayKey

                        let payload =
                            JsonSerializer.Serialize(
                                {| event_type = "breach.pending_attention"
                                   event_id = eventId
                                   payload =
                                    {| tenant_id = tenantId
                                       count = count
                                       as_of = now |} |}
                            )

                        let! _ =
                            OutboxRepository.enqueue
                                dataSource
                                scope
                                { Id = Guid.NewGuid()
                                  Operation = "hub.emit"
                                  PayloadJson = payload
                                  IdempotencyKey = Some eventId
                                  NextRunAt = now }

                        ()

            return staleTenants
        }

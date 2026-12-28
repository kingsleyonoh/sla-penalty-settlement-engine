namespace Slapen.Jobs

open System
open System.Threading.Tasks
open Npgsql
open Slapen.Application
open Slapen.Data

[<RequireQualifiedAccess>]
module AccrualJob =
    let execute dataSource scope breachEventId now =
        AccrualWorker.processBreach dataSource scope breachEventId now

    let executePending (runner: DateTimeOffset -> Task<int>) (now: DateTimeOffset) : Task<int> = runner now

    let executePendingForAllTenants
        (dataSource: NpgsqlDataSource)
        (batchPerTenant: int)
        (now: DateTimeOffset)
        : Task<int> =
        task {
            let! tenantIds = TenantsRepository.listActiveIds dataSource
            let mutable accruedCount = 0

            for tenantId in tenantIds do
                let scope = TenantScope.create tenantId
                let! pendingIds = BreachEventsRepository.listPendingIds dataSource scope batchPerTenant

                for breachId in pendingIds do
                    let! outcome = AccrualWorker.processBreach dataSource scope breachId now

                    match outcome with
                    | AccrualWorker.Outcome.Accrued _ -> accruedCount <- accruedCount + 1
                    | _ -> ()

            return accruedCount
        }

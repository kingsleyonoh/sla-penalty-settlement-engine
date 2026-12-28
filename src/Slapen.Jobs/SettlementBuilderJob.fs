namespace Slapen.Jobs

open System
open System.Threading.Tasks
open Npgsql
open Slapen.Application
open Slapen.Data
open Slapen.Domain

[<RequireQualifiedAccess>]
module SettlementBuilderJob =
    let execute dataSource scope periodStart periodEnd now =
        SettlementBuilder.buildPending dataSource scope periodStart periodEnd CreatedBy.System now

    let executeForAllTenants
        (dataSource: NpgsqlDataSource)
        (periodStart: DateOnly)
        (periodEnd: DateOnly)
        (now: DateTimeOffset)
        : Task<int> =
        task {
            let! tenantIds = TenantsRepository.listActiveIds dataSource
            let mutable builtCount = 0

            for tenantId in tenantIds do
                let scope = TenantScope.create tenantId
                let! outcome = execute dataSource scope periodStart periodEnd now

                match outcome with
                | SettlementBuilder.Outcome.Built items -> builtCount <- builtCount + items.Length
                | _ -> ()

            return builtCount
        }

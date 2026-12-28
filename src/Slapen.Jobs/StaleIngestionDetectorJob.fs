namespace Slapen.Jobs

open System
open System.Threading.Tasks
open Npgsql
open Slapen.Data

[<RequireQualifiedAccess>]
module StaleIngestionDetectorJob =
    let execute (runner: DateTimeOffset -> Task<int>) (now: DateTimeOffset) : Task<int> = runner now

    let executeForAllTenants (dataSource: NpgsqlDataSource) (now: DateTimeOffset) : Task<int> =
        task {
            let! tenantIds = TenantsRepository.listActiveIds dataSource
            let mutable staleCount = 0

            for tenantId in tenantIds do
                let scope = TenantScope.create tenantId
                let! settings = IngestionSettingsRepository.list dataSource scope

                for setting in settings do
                    if
                        setting.Enabled
                        && (setting.Adapter = "contract_lifecycle_rest"
                            || setting.Adapter = "contract_lifecycle_nats")
                    then
                        let threshold = now.AddSeconds(float (-2 * setting.PollIntervalSeconds))
                        let! lastRun = IngestionRepository.lastSucceededRunAt dataSource scope setting.Adapter

                        let lastHealthy =
                            match lastRun, setting.LastTestedAt with
                            | Some runAt, Some testedAt -> Some(max runAt testedAt)
                            | Some runAt, None -> Some runAt
                            | None, Some testedAt -> Some testedAt
                            | None, None -> None

                        let isStale =
                            match lastHealthy with
                            | Some timestamp -> timestamp < threshold
                            | None -> true

                        if isStale then
                            staleCount <- staleCount + 1

            return staleCount
        }

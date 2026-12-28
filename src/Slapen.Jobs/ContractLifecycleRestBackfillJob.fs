namespace Slapen.Jobs

open System
open System.Threading.Tasks
open Npgsql
open Slapen.Application
open Slapen.Data
open Slapen.Ecosystem

[<RequireQualifiedAccess>]
module ContractLifecycleRestBackfillJob =
    let private toInput (breach: ContractLifecycleBreach) : ExternalBreachInput =
        { SourceRef = breach.SourceRef
          ContractRef = breach.ContractRef
          ClauseRef = breach.ClauseRef
          MetricValue = breach.MetricValue
          UnitsMissed = breach.UnitsMissed
          ObservedAt = breach.ObservedAt
          ReportedAt = breach.ReportedAt
          RawPayloadJson = breach.RawPayloadJson }

    let execute
        (dataSource: NpgsqlDataSource)
        (scope: TenantScope)
        (fetchBreaches: DateTimeOffset -> Task<ContractLifecycleBreach list>)
        (since: DateTimeOffset)
        : Task<IngestionResult> =
        task {
            let! breaches = fetchBreaches since
            let inputs = breaches |> List.map toInput
            return! Ingestion.ingestExternal dataSource scope "contract_lifecycle_rest" inputs
        }

    let executeEnabledTenants
        (dataSource: NpgsqlDataSource)
        (client: ContractLifecycleClient)
        (now: DateTimeOffset)
        : Task<int> =
        task {
            if not (ContractLifecycleClient.isEnabled client) then
                return 0
            else
                let! tenantIds = TenantsRepository.listActiveIds dataSource
                let mutable storedTotal = 0

                for tenantId in tenantIds do
                    let scope = TenantScope.create tenantId
                    let! setting = IngestionSettingsRepository.find dataSource scope "contract_lifecycle_rest"

                    if setting |> Option.map _.Enabled |> Option.defaultValue false then
                        let! lastRun = IngestionRepository.lastSucceededRunAt dataSource scope "contract_lifecycle_rest"
                        let since = lastRun |> Option.defaultValue (now.AddHours -24.0)

                        try
                            let! result =
                                execute dataSource scope (ContractLifecycleClient.fetchBreaches client) since

                            storedTotal <- storedTotal + result.Stored

                            let! _ =
                                IngestionSettingsRepository.recordTest
                                    dataSource
                                    scope
                                    "contract_lifecycle_rest"
                                    "healthy"
                                    None
                                    now

                            ()
                        with ex ->
                            let! _ =
                                IngestionSettingsRepository.recordTest
                                    dataSource
                                    scope
                                    "contract_lifecycle_rest"
                                    "failed"
                                    (Some ex.Message)
                                    now

                            ()

                return storedTotal
        }

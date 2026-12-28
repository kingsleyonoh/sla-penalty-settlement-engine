namespace Slapen.Jobs

open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Npgsql
open Slapen.Application
open Slapen.Data
open Slapen.Ecosystem

[<RequireQualifiedAccess>]
module ContractLifecycleNatsConsumer =
    let private parse payload : ExternalBreachInput =
        let breach = ContractLifecycleClient.parseBreach payload

        { SourceRef = breach.SourceRef
          ContractRef = breach.ContractRef
          ClauseRef = breach.ClauseRef
          MetricValue = breach.MetricValue
          UnitsMissed = breach.UnitsMissed
          ObservedAt = breach.ObservedAt
          ReportedAt = breach.ReportedAt
          RawPayloadJson = payload }

    let private tryParseEnvelope (payload: string) : Result<Guid * ExternalBreachInput, string> =
        try
            use document = JsonDocument.Parse payload
            let root = document.RootElement
            let tenantId = root.GetProperty("tenant_id").GetGuid()
            let mutable inner = Unchecked.defaultof<JsonElement>

            let body =
                if root.TryGetProperty("payload", &inner) && inner.ValueKind = JsonValueKind.Object then
                    let eventId = root.GetProperty("event_id").GetString()

                    let units =
                        let mutable u = Unchecked.defaultof<JsonElement>

                        if inner.TryGetProperty("units_missed", &u) && u.ValueKind <> JsonValueKind.Null then
                            Some(u.GetDecimal())
                        else
                            None

                    ({ SourceRef = eventId
                       ContractRef = inner.GetProperty("contract_ref").GetString()
                       ClauseRef = inner.GetProperty("clause_ref").GetString()
                       MetricValue = inner.GetProperty("metric_value").GetDecimal()
                       UnitsMissed = units
                       ObservedAt = inner.GetProperty("observed_at").GetDateTimeOffset()
                       ReportedAt = inner.GetProperty("reported_at").GetDateTimeOffset()
                       RawPayloadJson = payload }
                    : ExternalBreachInput)
                else
                    parse payload

            Ok(tenantId, body)
        with ex ->
            Error ex.Message

    let handleMessage (dataSource: NpgsqlDataSource) (scope: TenantScope) (payload: string) : Task<IngestionResult> =
        task {
            let input = parse payload
            return! Ingestion.ingestExternal dataSource scope "contract_lifecycle_nats" [ input ]
        }

    let handleEnvelope (dataSource: NpgsqlDataSource) (payload: string) : Task<NatsAckDecision> =
        task {
            match tryParseEnvelope payload with
            | Error _ -> return Term
            | Ok(tenantId, input) ->
                try
                    let scope = TenantScope.create tenantId
                    let! tenant = TenantsRepository.findByScope dataSource scope

                    match tenant with
                    | None -> return Term
                    | Some _ ->
                        let! _ = Ingestion.ingestExternal dataSource scope "contract_lifecycle_nats" [ input ]
                        return Ack
                with _ ->
                    return Nak
        }

    let consumeOnce
        (connection: NatsConnection)
        (dataSource: NpgsqlDataSource)
        (scope: TenantScope)
        (subject: string)
        timeout
        : Task<IngestionResult option> =
        task {
            let mutable result: IngestionResult option = None

            let! _ =
                NatsConnection.consumeNextWithAck
                    connection
                    subject
                    timeout
                    (fun payload ->
                        task {
                            try
                                let! ingested = handleMessage dataSource scope payload
                                result <- Some ingested
                                return Ack
                            with
                            | :? JsonException
                            | :? System.Collections.Generic.KeyNotFoundException -> return Term
                            | _ -> return Nak
                        })
                    CancellationToken.None

            return result
        }

    let consumeNextEnvelope
        (connection: NatsConnection)
        (dataSource: NpgsqlDataSource)
        (subject: string)
        (timeout: TimeSpan)
        (ct: CancellationToken)
        : Task<bool> =
        NatsConnection.consumeNextWithAck connection subject timeout (handleEnvelope dataSource) ct

    let runDurableConsumer
        (connection: NatsConnection)
        (dataSource: NpgsqlDataSource)
        (subject: string)
        (pollTimeout: TimeSpan)
        (ct: CancellationToken)
        : Task =
        NatsConnection.runDurableLoop connection subject pollTimeout (handleEnvelope dataSource) ct

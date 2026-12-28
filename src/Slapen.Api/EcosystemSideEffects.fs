namespace Slapen.Api

open System
open System.Text.Json
open System.Threading.Tasks
open Npgsql
open Slapen.Data
open Slapen.Ecosystem

[<RequireQualifiedAccess>]
module EcosystemSideEffects =
    let onBreachAccrued
        (dataSource: NpgsqlDataSource)
        (scope: TenantScope)
        (settings: EcosystemSettings)
        (breachId: Guid)
        (ledgerEntryIds: Guid list)
        (now: DateTimeOffset)
        : Task =
        task {
            if EcosystemSettings.isHttpEnabled settings.NotificationHub then
                let eventId = sprintf "penalty-accrued-%O" breachId

                let payload =
                    JsonSerializer.Serialize(
                        {| event_type = "penalty.accrued"
                           event_id = eventId
                           payload =
                            {| breach_id = breachId
                               ledger_entry_ids = ledgerEntryIds
                               accrued_at = now |} |}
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

            if EcosystemSettings.isHttpEnabled settings.Vpi then
                let signalPayload =
                    JsonSerializer.Serialize(
                        {| signal_code = "supplier.penalty.accrued"
                           vendor_external_ref = string breachId
                           value_numeric = ledgerEntryIds.Length
                           observed_at = now
                           raw_context =
                            {| breach_id = breachId
                               ledger_entry_ids = ledgerEntryIds |} |}
                    )

                let! _ =
                    OutboxRepository.enqueue
                        dataSource
                        scope
                        { Id = Guid.NewGuid()
                          Operation = "vpi.emit_signal"
                          PayloadJson = signalPayload
                          IdempotencyKey = Some(sprintf "vpi-penalty-accrued-%O" breachId)
                          NextRunAt = now }

                ()
        }

    let onDisputeOpened
        (dataSource: NpgsqlDataSource)
        (scope: TenantScope)
        (settings: EcosystemSettings)
        (breachId: Guid)
        (reason: string)
        (now: DateTimeOffset)
        : Task =
        task {
            if EcosystemSettings.isHttpEnabled settings.NotificationHub then
                let eventId = sprintf "breach-disputed-%O" breachId

                let payload =
                    JsonSerializer.Serialize(
                        {| event_type = "breach.disputed_by_counterparty"
                           event_id = eventId
                           payload =
                            {| breach_id = breachId
                               reason = reason
                               disputed_at = now |} |}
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

            if EcosystemSettings.isHttpEnabled settings.WorkflowEngine then
                let workflowPayload =
                    JsonSerializer.Serialize(
                        {| breach_id = breachId
                           tenant_id = TenantScope.value scope
                           reason = reason
                           disputed_at = now |}
                    )

                let! _ =
                    OutboxRepository.enqueue
                        dataSource
                        scope
                        { Id = Guid.NewGuid()
                          Operation = "workflow.trigger"
                          PayloadJson = workflowPayload
                          IdempotencyKey = Some(sprintf "workflow-dispute-%O" breachId)
                          NextRunAt = now }

                ()
        }

    let onSettlementPostedLocal
        (dataSource: NpgsqlDataSource)
        (scope: TenantScope)
        (settings: EcosystemSettings)
        (settlementId: Guid)
        (pdfPath: string)
        (now: DateTimeOffset)
        : Task =
        task {
            if EcosystemSettings.isHttpEnabled settings.NotificationHub then
                let eventId = sprintf "settlement-posted-%O" settlementId

                let payload =
                    JsonSerializer.Serialize(
                        {| event_type = "settlement.posted"
                           event_id = eventId
                           payload =
                            {| settlement_id = settlementId
                               pdf_url = pdfPath
                               posted_at = now |} |}
                    )

                let! _ =
                    OutboxRepository.enqueue
                        dataSource
                        scope
                        { Id = Guid.NewGuid()
                          Operation = "hub.emit"
                          PayloadJson = payload
                          IdempotencyKey = Some(sprintf "hub-settlement-posted-%O" settlementId)
                          NextRunAt = now }

                ()
        }

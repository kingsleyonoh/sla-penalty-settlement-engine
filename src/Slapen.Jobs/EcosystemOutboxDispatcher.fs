namespace Slapen.Jobs

open System
open System.Text.Json
open System.Threading.Tasks
open Npgsql
open Slapen.Data
open Slapen.Ecosystem
open Slapen.Templates

[<RequireQualifiedAccess>]
module EcosystemOutboxDispatcher =
    let private idempotencyKey (message: OutboxMessage) =
        message.IdempotencyKey
        |> Option.defaultWith (fun () -> sprintf "outbox-%O" message.Id)

    let private tryParseSettlementId (payloadJson: string) : Result<Guid, string> =
        try
            use document = JsonDocument.Parse payloadJson
            let mutable property = Unchecked.defaultof<JsonElement>

            if document.RootElement.TryGetProperty("settlement_id", &property) then
                match Guid.TryParse(property.GetString()) with
                | true, value -> Ok value
                | false, _ -> Error "invalid_settlement_id"
            else
                Error "missing_settlement_id"
        with ex ->
            Error $"invalid_payload_json: {ex.Message}"

    let private tryParseHubEvent (payloadJson: string) : Result<HubEvent, string> =
        try
            use document = JsonDocument.Parse payloadJson
            let root = document.RootElement
            let eventType = root.GetProperty("event_type").GetString()
            let eventId = root.GetProperty("event_id").GetString()
            let payload = root.GetProperty("payload").GetRawText()

            if String.IsNullOrWhiteSpace eventType || String.IsNullOrWhiteSpace eventId then
                Error "invalid_hub_event_fields"
            else
                Ok
                    { EventType = eventType
                      EventId = eventId
                      PayloadJson = payload }
        with ex ->
            Error $"invalid_hub_payload_json: {ex.Message}"

    let private degradeSettlementToLocalPdf
        (dataSource: NpgsqlDataSource)
        (scope: TenantScope)
        (settlementId: Guid)
        (now: DateTimeOffset)
        : Task<Result<unit, string>> =
        task {
            let! settlement = SettlementsRepository.findById dataSource scope settlementId

            match settlement with
            | None -> return Ok()
            | Some row when row.Status = "posted" -> return Ok()
            | Some row ->
                match row.PdfSnapshotJson with
                | None -> return Ok()
                | Some snapshotJson ->
                    let snapshot = SettlementPdf.deserializeSnapshot snapshotJson
                    let _bytes = PdfRenderer.renderSettlement snapshot
                    let path = sprintf "local-pdf://settlement/%O.pdf" settlementId
                    let! _ = SettlementPostingRepository.markPostedLocal dataSource scope settlementId path now
                    return Ok()
        }

    let private enqueueSettlementPostedHubEvent
        (dataSource: NpgsqlDataSource)
        (scope: TenantScope)
        (settlementId: Guid)
        (externalRef: string)
        (now: DateTimeOffset)
        =
        task {
            let payload =
                JsonSerializer.Serialize(
                    {| event_type = "settlement.posted"
                       event_id = sprintf "settlement-posted-%O" settlementId
                       payload =
                        {| settlement_id = settlementId
                           invoice_recon_ref = externalRef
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

            return ()
        }

    let private dispatchInvoiceRecon
        (dataSource: NpgsqlDataSource)
        (invoiceRecon: InvoiceReconClient)
        (hub: HubClient)
        (isDebitMemo: bool)
        (message: OutboxMessage)
        (now: DateTimeOffset)
        : Task<Result<unit, string>> =
        task {
            let scope = TenantScope.create message.TenantId

            match tryParseSettlementId message.PayloadJson with
            | Error err -> return Error err
            | Ok settlementId ->
                if not (InvoiceReconClient.isEnabled invoiceRecon) then
                    return! degradeSettlementToLocalPdf dataSource scope settlementId now
                else
                    let key = idempotencyKey message

                    let! result =
                        if isDebitMemo then
                            InvoiceReconClient.postDebitMemo invoiceRecon key message.PayloadJson
                        else
                            InvoiceReconClient.postCreditNote invoiceRecon key message.PayloadJson

                    match result with
                    | Ok externalRef ->
                        let! _ =
                            SettlementPostingRepository.markPostedInvoiceRecon
                                dataSource
                                scope
                                settlementId
                                externalRef
                                now

                        if HubClient.isEnabled hub then
                            do! enqueueSettlementPostedHubEvent dataSource scope settlementId externalRef now

                        return Ok()
                    | Error err ->
                        let! _ =
                            SettlementPostingRepository.recordPostingFailure dataSource scope settlementId err false

                        return Error err
        }

    let private dispatchHub (hub: HubClient) (message: OutboxMessage) : Task<Result<unit, string>> =
        task {
            match tryParseHubEvent message.PayloadJson with
            | Error err -> return Error err
            | Ok event ->
                if not (HubClient.isEnabled hub) then
                    return Ok()
                else
                    return! HubClient.emit hub event
        }

    let private dispatchVpi (vpi: VpiClient) (message: OutboxMessage) : Task<Result<unit, string>> =
        task {
            if not (VpiClient.isEnabled vpi) then
                return Ok()
            else
                return! VpiClient.emitSignal vpi message.PayloadJson
        }

    let private dispatchWorkflow (workflow: WorkflowClient) (message: OutboxMessage) : Task<Result<unit, string>> =
        task {
            if not (WorkflowClient.isEnabled workflow) then
                return Ok()
            else
                return! WorkflowClient.triggerDisputeEscalation workflow (idempotencyKey message) message.PayloadJson
        }

    let createWithClients
        (dataSource: NpgsqlDataSource)
        (invoiceRecon: InvoiceReconClient)
        (hub: HubClient)
        (vpi: VpiClient)
        (workflow: WorkflowClient)
        (nowProvider: unit -> DateTimeOffset)
        : (OutboxMessage -> Task<Result<unit, string>>) =
        fun message ->
            let now = nowProvider ()

            match message.Operation with
            | "invoice_recon.post_credit_note" ->
                dispatchInvoiceRecon dataSource invoiceRecon hub false message now
            | "invoice_recon.post_debit_memo" ->
                dispatchInvoiceRecon dataSource invoiceRecon hub true message now
            | "hub.emit" -> dispatchHub hub message
            | "vpi.emit_signal" -> dispatchVpi vpi message
            | "workflow.trigger" -> dispatchWorkflow workflow message
            | other -> Task.FromResult(Error $"unsupported_outbox_operation:{other}")

    let create
        (dataSource: NpgsqlDataSource)
        (clients: EcosystemClients)
        (nowProvider: unit -> DateTimeOffset)
        : (OutboxMessage -> Task<Result<unit, string>>) =
        fun message ->
            let handler =
                createWithClients
                    dataSource
                    (clients.InvoiceRecon())
                    (clients.Hub())
                    (clients.Vpi())
                    (clients.Workflow())
                    nowProvider

            handler message

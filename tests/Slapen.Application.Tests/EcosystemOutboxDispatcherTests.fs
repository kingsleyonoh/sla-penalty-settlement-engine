namespace Slapen.Application.Tests

open System
open System.Collections.Concurrent
open System.Net
open System.Net.Http
open System.Text
open System.Threading.Tasks
open FsUnit.Xunit
open Npgsql
open Slapen.Application
open Slapen.Data
open Slapen.Domain
open Slapen.Ecosystem
open Slapen.Jobs
open Xunit

type private RecordingHttpHandler(responder: HttpRequestMessage -> string -> HttpStatusCode * string) =
    inherit HttpMessageHandler()

    let requests = ConcurrentQueue<string * string * string option>()

    member _.Requests = requests.ToArray() |> List.ofArray

    override _.SendAsync(message, _cancellationToken) =
        task {
            let! body =
                if isNull message.Content then
                    Task.FromResult ""
                else
                    message.Content.ReadAsStringAsync()

            let idempotency =
                match message.Headers.TryGetValues("Idempotency-Key") with
                | true, values -> values |> Seq.tryHead
                | false, _ -> None

            requests.Enqueue(message.RequestUri.AbsolutePath, body, idempotency)
            let status, responseBody = responder message body

            return
                new HttpResponseMessage(
                    status,
                    Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
                )
        }

[<Collection("postgres")>]
type EcosystemOutboxDispatcherTests(fixture: PostgresFixture) =
    let acmeTenantId = Guid.Parse "10000000-0000-0000-0000-000000000001"
    let acmeScope = TenantScope.create acmeTenantId

    let execute sql (parameters: (string * obj) list) =
        task {
            use! connection = fixture.DataSource.OpenConnectionAsync().AsTask()
            use command = new NpgsqlCommand(sql, connection)

            for name, value in parameters do
                command.Parameters.AddWithValue(name, value) |> ignore

            let! _ = command.ExecuteNonQueryAsync()
            return ()
        }

    let scalarString sql (parameters: (string * obj) list) =
        task {
            use! connection = fixture.DataSource.OpenConnectionAsync().AsTask()
            use command = new NpgsqlCommand(sql, connection)

            for name, value in parameters do
                command.Parameters.AddWithValue(name, value) |> ignore

            let! value = command.ExecuteScalarAsync()
            if isNull value || value = box DBNull.Value then return "" else return string value
        }

    let scalarInt sql (parameters: (string * obj) list) =
        task {
            use! connection = fixture.DataSource.OpenConnectionAsync().AsTask()
            use command = new NpgsqlCommand(sql, connection)

            for name, value in parameters do
                command.Parameters.AddWithValue(name, value) |> ignore

            let! value = command.ExecuteScalarAsync()
            return Convert.ToInt32 value
        }

    let seedReadySettlement () =
        task {
            let clauseId = Guid.NewGuid()
            let breachId = Guid.NewGuid()
            let sourceRef = $"dispatcher-test-{Guid.NewGuid():N}"

            do!
                execute
                    """
                    insert into sla_clauses (
                        id, tenant_id, contract_id, reference, metric, measurement_window,
                        target_value, penalty_type, penalty_config, accrual_start_from, active
                    )
                    values (
                        @clause_id, @tenant_id, '12000000-0000-0000-0000-000000000001',
                        @clause_ref, 'response_time_minutes', 'per_incident',
                        60.0, 'flat_per_breach', '{"amount_cents":50000,"currency":"EUR"}'::jsonb,
                        'breach_observed_at', true
                    )
                    """
                    [ "clause_id", clauseId :> obj
                      "tenant_id", acmeTenantId :> obj
                      "clause_ref", $"DispClause-{clauseId:N}" :> obj ]

            do!
                execute
                    """
                    insert into breach_events (
                        id, tenant_id, contract_id, sla_clause_id, source, source_ref,
                        metric_value, observed_at, reported_at, raw_payload, status
                    )
                    values (
                        @breach_id, @tenant_id, '12000000-0000-0000-0000-000000000001',
                        @clause_id, 'manual',
                        @source_ref, 85.0, '2026-07-05T09:00:00Z', '2026-07-05T09:05:00Z',
                        '{}'::jsonb, 'pending'
                    )
                    """
                    [ "breach_id", breachId :> obj
                      "tenant_id", acmeTenantId :> obj
                      "clause_id", clauseId :> obj
                      "source_ref", sourceRef :> obj ]

            let! _ =
                AccrualWorker.processBreach
                    fixture.DataSource
                    acmeScope
                    breachId
                    (DateTimeOffset.Parse "2026-07-05T10:00:00Z")

            let! built =
                SettlementBuilder.buildPending
                    fixture.DataSource
                    acmeScope
                    (DateOnly(2026, 7, 1))
                    (DateOnly(2026, 7, 31))
                    CreatedBy.System
                    (DateTimeOffset.Parse "2026-07-31T23:00:00Z")

            match built with
            | SettlementBuilder.Built (item :: _) -> return item.SettlementId
            | other -> return failwithf "Expected built settlement, got %A" other
        }

    [<Fact>]
    member _.``real outbox dispatcher delivers hub vpi workflow and debit memo operations when enabled``() : Task =
        task {
            let now = DateTimeOffset.Parse "2026-08-01T10:00:00Z"

            let handler =
                new RecordingHttpHandler(fun req _ ->
                    match req.RequestUri.AbsolutePath with
                    | "/api/debit-memos" -> HttpStatusCode.Created, """{"id":"dm-001"}"""
                    | _ -> HttpStatusCode.Accepted, """{"status":"ok"}""")

            use http = new HttpClient(handler, BaseAddress = Uri "https://ecosystem.local")

            let enabledCfg =
                { BaseUrl = Some "https://ecosystem.local"
                  ApiKey = Some "test_key"
                  Enabled = true }

            let dispatcher =
                EcosystemOutboxDispatcher.createWithClients
                    fixture.DataSource
                    (InvoiceReconClient.create http enabledCfg)
                    (HubClient.create http enabledCfg)
                    (VpiClient.create http enabledCfg)
                    (WorkflowClient.create http enabledCfg)
                    (fun () -> now)

            let! settlementId = seedReadySettlement ()

            let! _ =
                OutboxRepository.enqueue
                    fixture.DataSource
                    acmeScope
                    { Id = Guid.NewGuid()
                      Operation = "hub.emit"
                      PayloadJson = """{"event_type":"penalty.accrued","event_id":"evt-disp-1","payload":{"amount":100}}"""
                      IdempotencyKey = Some $"hub-disp-{Guid.NewGuid():N}"
                      NextRunAt = now.AddSeconds -5.0 }

            let! _ =
                OutboxRepository.enqueue
                    fixture.DataSource
                    acmeScope
                    { Id = Guid.NewGuid()
                      Operation = "vpi.emit_signal"
                      PayloadJson = """{"signal_code":"supplier.penalty.accrued","vendor_external_ref":"v-1","value_numeric":2,"observed_at":"2026-08-01T09:00:00Z","raw_context":{}}"""
                      IdempotencyKey = Some $"vpi-disp-{Guid.NewGuid():N}"
                      NextRunAt = now.AddSeconds -4.0 }

            let! _ =
                OutboxRepository.enqueue
                    fixture.DataSource
                    acmeScope
                    { Id = Guid.NewGuid()
                      Operation = "workflow.trigger"
                      PayloadJson = """{"breach_id":"10000000-0000-0000-0000-000000000099"}"""
                      IdempotencyKey = Some $"wf-disp-{Guid.NewGuid():N}"
                      NextRunAt = now.AddSeconds -3.0 }

            let! _ =
                OutboxRepository.enqueue
                    fixture.DataSource
                    acmeScope
                    { Id = Guid.NewGuid()
                      Operation = "invoice_recon.post_debit_memo"
                      PayloadJson = $"""{{"settlement_id":"{settlementId}"}}"""
                      IdempotencyKey = Some $"dm-disp-{Guid.NewGuid():N}"
                      NextRunAt = now.AddSeconds -2.0 }

            let! result =
                OutboxProcessor.processDue
                    fixture.DataSource
                    { BatchSize = 20
                      MaxAttempts = 3
                      LeaseSeconds = 30
                      RetryDelaySeconds = 1 }
                    dispatcher
                    now

            result.Done |> should be (greaterThanOrEqualTo 4)
            let paths = handler.Requests |> List.map (fun (p, _, _) -> p)
            paths |> List.contains "/api/events" |> should equal true
            paths |> List.contains "/api/signals" |> should equal true
            paths |> List.contains "/api/workflows/dispute-escalation/runs" |> should equal true
            paths |> List.contains "/api/debit-memos" |> should equal true

            let! refValue =
                scalarString
                    "select invoice_recon_ref from settlements where id = @id"
                    [ "id", settlementId :> obj ]

            refValue |> should equal "dm-001"
        }

    [<Fact>]
    member _.``disabled clients degrade gracefully to local PDF and zero outbound HTTP calls``() : Task =
        task {
            let now = DateTimeOffset.Parse "2026-08-02T10:00:00Z"
            let handler = new RecordingHttpHandler(fun _ _ -> HttpStatusCode.InternalServerError, "must not be called")
            use http = new HttpClient(handler, BaseAddress = Uri "https://disabled.local")

            let disabledCfg =
                { BaseUrl = None
                  ApiKey = None
                  Enabled = false }

            let dispatcher =
                EcosystemOutboxDispatcher.createWithClients
                    fixture.DataSource
                    (InvoiceReconClient.create http disabledCfg)
                    (HubClient.create http disabledCfg)
                    (VpiClient.create http disabledCfg)
                    (WorkflowClient.create http disabledCfg)
                    (fun () -> now)

            let! settlementId = seedReadySettlement ()

            let! _ =
                SettlementPoster.postReadySettlement
                    fixture.DataSource
                    acmeScope
                    { InvoiceReconEnabled = true
                      LocalPdfDirectory = None }
                    settlementId
                    now

            let! _ =
                OutboxRepository.enqueue
                    fixture.DataSource
                    acmeScope
                    { Id = Guid.NewGuid()
                      Operation = "vpi.emit_signal"
                      PayloadJson = """{"signal_code":"supplier.penalty.accrued","vendor_external_ref":"v-off","value_numeric":1,"observed_at":"2026-08-02T09:00:00Z","raw_context":{}}"""
                      IdempotencyKey = Some $"vpi-off-{Guid.NewGuid():N}"
                      NextRunAt = now }

            let! result =
                OutboxProcessor.processDue
                    fixture.DataSource
                    { BatchSize = 20
                      MaxAttempts = 3
                      LeaseSeconds = 30
                      RetryDelaySeconds = 1 }
                    dispatcher
                    now

            result.Done |> should be (greaterThanOrEqualTo 2)
            handler.Requests.Length |> should equal 0

            let! status = scalarString "select status from settlements where id = @id" [ "id", settlementId :> obj ]
            let! pdfUrl = scalarString "select pdf_url from settlements where id = @id" [ "id", settlementId :> obj ]
            status |> should equal "posted"
            pdfUrl |> should startWith "local-pdf://"
        }

    [<Fact>]
    member _.``outbox dead letter reaper marks failed settlement and lease reclamation recovers expired in_flight rows``() : Task =
        task {
            let now = DateTimeOffset.Parse "2026-08-03T10:00:00Z"
            let! settlementId = seedReadySettlement ()

            let! posted =
                SettlementPoster.postReadySettlement
                    fixture.DataSource
                    acmeScope
                    { InvoiceReconEnabled = true
                      LocalPdfDirectory = None }
                    settlementId
                    now

            let outboxId =
                match posted with
                | SettlementPoster.EnqueuedInvoiceRecon id -> id
                | other -> failwithf "Expected EnqueuedInvoiceRecon, got %A" other

            // Simulate a crashed worker leaving the row in_flight with an expired lease
            do!
                execute
                    "update outbox set status = 'in_flight', locked_by = 'crashed-worker', locked_until = @expired where id = @id"
                    [ "id", outboxId :> obj
                      "expired", now.AddMinutes -5.0 :> obj ]

            let failingHandler = new RecordingHttpHandler(fun _ _ -> HttpStatusCode.BadGateway, "upstream 502")
            use http = new HttpClient(failingHandler, BaseAddress = Uri "https://failing.local")

            let enabledCfg =
                { BaseUrl = Some "https://failing.local"
                  ApiKey = Some "test_key"
                  Enabled = true }

            let dispatcher =
                EcosystemOutboxDispatcher.createWithClients
                    fixture.DataSource
                    (InvoiceReconClient.create http enabledCfg)
                    (HubClient.create http enabledCfg)
                    (VpiClient.create http enabledCfg)
                    (WorkflowClient.create http enabledCfg)
                    (fun () -> now)

            // Reclaims expired lease and dead-letters immediately with MaxAttempts = 1
            let! result =
                OutboxProcessor.processDue
                    fixture.DataSource
                    { BatchSize = 20
                      MaxAttempts = 1
                      LeaseSeconds = 30
                      RetryDelaySeconds = 1 }
                    dispatcher
                    now

            result.Dead |> should be (greaterThanOrEqualTo 1)

            let! reaped = OutboxDeadLetterReaperJob.executeReap fixture.DataSource now
            reaped |> should be (greaterThanOrEqualTo 1)

            let! settlementStatus =
                scalarString "select status from settlements where id = @id" [ "id", settlementId :> obj ]

            settlementStatus |> should equal "failed"

            // Clean up dead row so other tests checking outbox dead count remain clean
            do! execute "update outbox set status = 'done' where id = @id" [ "id", outboxId :> obj ]
        }

    [<Fact>]
    member _.``running OutboxDeadLetterReaperJob twice does not increment retry_count on already failed settlement``() : Task =
        task {
            let now = DateTimeOffset.Parse "2026-08-03T12:00:00Z"
            let! settlementId = seedReadySettlement ()

            let! posted =
                SettlementPoster.postReadySettlement
                    fixture.DataSource
                    acmeScope
                    { InvoiceReconEnabled = true
                      LocalPdfDirectory = None }
                    settlementId
                    now

            let outboxId =
                match posted with
                | SettlementPoster.EnqueuedInvoiceRecon id -> id
                | other -> failwithf "Expected EnqueuedInvoiceRecon, got %A" other

            do!
                execute
                    "update outbox set status = 'dead', last_error = 'permanent upstream 500', updated_at = @now where id = @id"
                    [ "id", outboxId :> obj; "now", now :> obj ]

            let! firstReap = OutboxDeadLetterReaperJob.executeReap fixture.DataSource now
            firstReap |> should equal 1

            let! statusAfterFirst =
                scalarString "select status from settlements where id = @id" [ "id", settlementId :> obj ]

            let! retriesAfterFirst =
                scalarInt "select retry_count from settlements where id = @id" [ "id", settlementId :> obj ]

            statusAfterFirst |> should equal "failed"
            retriesAfterFirst |> should equal 1

            let! secondReap = OutboxDeadLetterReaperJob.executeReap fixture.DataSource (now.AddMinutes 5.0)
            secondReap |> should equal 0

            let! statusAfterSecond =
                scalarString "select status from settlements where id = @id" [ "id", settlementId :> obj ]

            let! retriesAfterSecond =
                scalarInt "select retry_count from settlements where id = @id" [ "id", settlementId :> obj ]

            statusAfterSecond |> should equal "failed"
            retriesAfterSecond |> should equal retriesAfterFirst

            // Clean up dead row so other tests checking outbox dead count remain clean
            do! execute "update outbox set status = 'done' where id = @id" [ "id", outboxId :> obj ]
        }

    [<Fact>]
    member _.``background job runners execute real tenant queries cleanly``() : Task =
        task {
            let now = DateTimeOffset.Parse "2026-08-04T10:00:00Z"
            let! staleAdapters = StaleIngestionDetectorJob.executeForAllTenants fixture.DataSource now
            staleAdapters |> should be (greaterThanOrEqualTo 0)

            let! staleTenants =
                StaleBreachReminderJob.executeForAllTenants fixture.DataSource (TimeSpan.FromHours 24.0) false now

            staleTenants |> should be (greaterThanOrEqualTo 0)

            let disabledHttp = new HttpClient(new RecordingHttpHandler(fun _ _ -> HttpStatusCode.OK, "[]"))

            let disabledClient =
                ContractLifecycleClient.create
                    disabledHttp
                    { BaseUrl = None
                      ApiKey = None
                      Enabled = false }

            let! backfillCount = ContractLifecycleRestBackfillJob.executeEnabledTenants fixture.DataSource disabledClient now
            backfillCount |> should equal 0
        }

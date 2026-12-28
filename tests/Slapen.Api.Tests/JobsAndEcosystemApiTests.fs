namespace Slapen.Api.Tests

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc.Testing
open Microsoft.Extensions.Configuration
open Npgsql
open Xunit

type private RecordedEcosystemCall =
    { Path: string
      ApiKey: string option
      IdempotencyKey: string option
      Body: string }

type private LoopbackEcosystemServer() =
    let calls = ConcurrentQueue<RecordedEcosystemCall>()
    let mutable invoiceFailuresRemaining = 0
    let mutable app: WebApplication option = None

    let port =
        use listener = new TcpListener(IPAddress.Loopback, 0)
        listener.Start()
        let value = (listener.LocalEndpoint :?> IPEndPoint).Port
        listener.Stop()
        value

    let baseUrl = $"http://127.0.0.1:{port}"

    member _.BaseUrl = baseUrl
    member _.Calls = calls.ToArray() |> List.ofArray
    member _.FailNextInvoicePosts(count: int) = invoiceFailuresRemaining <- count

    member _.StartAsync() : Task =
        task {
            let builder = WebApplication.CreateBuilder()
            builder.WebHost.UseUrls(baseUrl) |> ignore
            let server = builder.Build()

            let record (ctx: HttpContext) =
                task {
                    use reader = new StreamReader(ctx.Request.Body, Encoding.UTF8)
                    let! body = reader.ReadToEndAsync()

                    let header name =
                        match ctx.Request.Headers.TryGetValue(name) with
                        | true, values when values.Count > 0 -> Some(string values[0])
                        | _ -> None

                    calls.Enqueue(
                        { Path = ctx.Request.Path.Value
                          ApiKey = header "X-API-Key"
                          IdempotencyKey = header "Idempotency-Key"
                          Body = body }
                    )

                    return body
                }

            server.MapPost(
                "/api/invoices",
                Func<HttpContext, Task>(fun ctx ->
                    task {
                        let! _ = record ctx
                        let remaining = Interlocked.Decrement(&invoiceFailuresRemaining)

                        if remaining >= 0 then
                            ctx.Response.StatusCode <- StatusCodes.Status503ServiceUnavailable
                            do! ctx.Response.WriteAsync("""{"error":"temporary_unavailable"}""")
                        else
                            ctx.Response.StatusCode <- StatusCodes.Status201Created
                            ctx.Response.ContentType <- "application/json"
                            do! ctx.Response.WriteAsync("""{"id":"ir-live-credit-001"}""")
                    })
            )
            |> ignore

            server.MapPost(
                "/api/events",
                Func<HttpContext, Task>(fun ctx ->
                    task {
                        let! _ = record ctx
                        ctx.Response.StatusCode <- StatusCodes.Status202Accepted
                        do! ctx.Response.WriteAsync("""{"status":"queued"}""")
                    })
            )
            |> ignore

            server.MapPost(
                "/api/signals",
                Func<HttpContext, Task>(fun ctx ->
                    task {
                        let! _ = record ctx
                        ctx.Response.StatusCode <- StatusCodes.Status202Accepted
                        do! ctx.Response.WriteAsync("""{"status":"accepted"}""")
                    })
            )
            |> ignore

            server.MapPost(
                "/api/workflows/dispute-escalation/runs",
                Func<HttpContext, Task>(fun ctx ->
                    task {
                        let! _ = record ctx
                        ctx.Response.StatusCode <- StatusCodes.Status202Accepted
                        do! ctx.Response.WriteAsync("""{"run_id":"wf-run-001"}""")
                    })
            )
            |> ignore

            do! server.StartAsync()
            app <- Some server
        }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            ValueTask(
                task {
                    match app with
                    | Some server ->
                        do! server.StopAsync()
                        do! server.DisposeAsync()
                    | None -> ()
                }
            )

type private ChunkedJsonContent(jsonBody: string) =
    inherit HttpContent()

    let bytes = Encoding.UTF8.GetBytes(jsonBody)

    do base.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json")

    override _.SerializeToStreamAsync(stream: Stream, _context: TransportContext) =
        stream.WriteAsync(bytes, 0, bytes.Length)

    override _.TryComputeLength(length: byref<int64>) =
        length <- -1L
        false

type private EcosystemApiFactory(fixture: PostgresFixture, extraConfig: (string * string) list) =
    inherit WebApplicationFactory<Slapen.Api.AppMarker>()

    override _.ConfigureWebHost(builder: IWebHostBuilder) =
        builder
            .UseEnvironment("Testing")
            .ConfigureAppConfiguration(fun _ config ->
                let baseValues =
                    [ "DATABASE_URL", fixture.ConnectionString
                      "SLAPEN_RATE_LIMIT_PER_MINUTE", "1000"
                      "REDIS_URL", "redis://127.0.0.1:1/0"
                      "HUB_INGRESS_SECRET", "fake_hub_ingress_secret" ]

                let merged = dict (baseValues @ extraConfig)
                config.AddInMemoryCollection(merged) |> ignore)
        |> ignore

type JobsAndEcosystemApiTests(fixture: PostgresFixture) =
    let readJson (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            return JsonDocument.Parse(body)
        }

    let waitUntil (timeout: TimeSpan) (predicate: unit -> bool) =
        task {
            let deadline = DateTimeOffset.UtcNow.Add timeout

            while not (predicate ()) && DateTimeOffset.UtcNow < deadline do
                do! Task.Delay 150

            return predicate ()
        }

    [<Fact>]
    member _.``standalone startup disables all ecosystem flags and supports full API settlement PDF flow``() =
        task {
            use factory = new ApiFactory(fixture)
            let client = factory.CreateClient()
            client.DefaultRequestHeaders.Add("X-API-Key", TestKeys.tenantA)

            use! ready = client.GetAsync("/api/health/ready")
            use! readyJson = readJson ready
            let eco = readyJson.RootElement.GetProperty("ecosystem")
            Assert.True(readyJson.RootElement.GetProperty("jobs").GetBoolean())
            Assert.False(eco.GetProperty("notificationHub").GetBoolean())
            Assert.False(eco.GetProperty("workflowEngine").GetBoolean())
            Assert.False(eco.GetProperty("invoiceRecon").GetBoolean())
            Assert.False(eco.GetProperty("vpi").GetBoolean())
            Assert.False(eco.GetProperty("contractLifecycle").GetBoolean())
            Assert.False(eco.GetProperty("nats").GetBoolean())

            let now = DateTimeOffset.UtcNow
            let monthStart = DateOnly(now.Year, now.Month, 1)
            let monthEnd = monthStart.AddMonths(1).AddDays(-1)

            let breachPayload =
                {| contractId = Guid.Parse("12000000-0000-0000-0000-000000000001")
                   slaClauseId = Guid.Parse("13000000-0000-0000-0000-000000000001")
                   sourceRef = $"standalone-settlement-{Guid.NewGuid():N}"
                   metricValue = 84.0M
                   unitsMissed = Nullable<decimal>()
                   observedAt = now.AddMinutes -10.0
                   reportedAt = now.AddMinutes -5.0 |}

            use! created = client.PostAsJsonAsync("/api/breaches", breachPayload)
            Assert.Equal(HttpStatusCode.Created, created.StatusCode)
            use! createdJson = readJson created
            let breachId = createdJson.RootElement.GetProperty("id").GetGuid()

            use! listed = client.GetAsync("/api/breaches?limit=20")
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode)

            use! accrued = client.PostAsync($"/api/breaches/{breachId}/accrue", null)
            Assert.Equal(HttpStatusCode.OK, accrued.StatusCode)

            use! built =
                client.PostAsJsonAsync(
                    "/api/settlements",
                    {| periodStart = monthStart
                       periodEnd = monthEnd |}
                )

            Assert.Equal(HttpStatusCode.Created, built.StatusCode)
            use! builtJson = readJson built
            let items = builtJson.RootElement.GetProperty("items")
            let settlementId = items[0].GetProperty("settlementId").GetGuid()

            use! approved = client.PostAsync($"/api/settlements/{settlementId}/approve", null)
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode)

            use! posted = client.PostAsync($"/api/settlements/{settlementId}/post", null)
            Assert.Equal(HttpStatusCode.OK, posted.StatusCode)
            use! postedJson = readJson posted
            Assert.Equal("posted_local", postedJson.RootElement.GetProperty("status").GetString())

            use! pdfResponse = client.GetAsync($"/api/settlements/{settlementId}/pdf")
            Assert.Equal(HttpStatusCode.OK, pdfResponse.StatusCode)
            let! pdfBytes = pdfResponse.Content.ReadAsByteArrayAsync()
            Assert.Equal<byte array>([| byte '%'; byte 'P'; byte 'D'; byte 'F' |], pdfBytes[0..3])

            // Verify chunked JSON request without Content-Length parses period window cleanly
            let chunkedPayload =
                JsonSerializer.Serialize(
                    {| periodStart = DateOnly(2025, 1, 1)
                       periodEnd = DateOnly(2025, 1, 31) |}
                )

            use chunkedRequest = new HttpRequestMessage(HttpMethod.Post, "/api/settlements")
            chunkedRequest.Content <- new ChunkedJsonContent(chunkedPayload)
            use! chunkedResponse = client.SendAsync(chunkedRequest)
            Assert.Equal(HttpStatusCode.OK, chunkedResponse.StatusCode)
            use! chunkedJson = readJson chunkedResponse
            Assert.Equal("nothing_to_build", chunkedJson.RootElement.GetProperty("status").GetString())
        }

    [<Fact>]
    member _.``wired hosted outbox worker dispatches ecosystem HTTP calls and retries transient failures``() =
        task {
            let ecosystemServer = new LoopbackEcosystemServer()
            do! ecosystemServer.StartAsync()
            ecosystemServer.FailNextInvoicePosts(1)

            try
                use factory =
                    new EcosystemApiFactory(
                        fixture,
                        [ "OUTBOX_POLL_INTERVAL_SECONDS", "1"
                          "SETTLEMENT_RETRY_INITIAL_DELAY_SECONDS", "1"
                          "MAX_OUTBOX_ATTEMPTS", "5"
                          "INVOICE_RECON_ENABLED", "true"
                          "INVOICE_RECON_URL", ecosystemServer.BaseUrl
                          "INVOICE_RECON_API_KEY", "test_ir_key"
                          "NOTIFICATION_HUB_ENABLED", "true"
                          "NOTIFICATION_HUB_URL", ecosystemServer.BaseUrl
                          "NOTIFICATION_HUB_API_KEY", "test_hub_key"
                          "VPI_ENABLED", "true"
                          "VPI_URL", ecosystemServer.BaseUrl
                          "VPI_API_KEY", "test_vpi_key"
                          "WORKFLOW_ENGINE_ENABLED", "true"
                          "WORKFLOW_ENGINE_URL", ecosystemServer.BaseUrl
                          "WORKFLOW_ENGINE_API_KEY", "test_wf_key" ]
                    )

                let client = factory.CreateClient()
                client.DefaultRequestHeaders.Add("X-API-Key", TestKeys.tenantA)

                use! ready = client.GetAsync("/api/health/ready")
                use! readyJson = readJson ready
                let eco = readyJson.RootElement.GetProperty("ecosystem")
                Assert.True(eco.GetProperty("invoiceRecon").GetBoolean())
                Assert.True(eco.GetProperty("notificationHub").GetBoolean())
                Assert.True(eco.GetProperty("vpi").GetBoolean())
                Assert.True(eco.GetProperty("workflowEngine").GetBoolean())

                let now = DateTimeOffset.UtcNow
                let monthStart = DateOnly(now.Year, now.Month, 1)
                let monthEnd = monthStart.AddMonths(1).AddDays(-1)

                let breachPayload =
                    {| contractId = Guid.Parse("12000000-0000-0000-0000-000000000001")
                       slaClauseId = Guid.Parse("13000000-0000-0000-0000-000000000001")
                       sourceRef = $"wired-eco-{Guid.NewGuid():N}"
                       metricValue = 82.0M
                       unitsMissed = Nullable<decimal>()
                       observedAt = now.AddMinutes -10.0
                       reportedAt = now.AddMinutes -5.0 |}

                use! created = client.PostAsJsonAsync("/api/breaches/manual", breachPayload)
                Assert.Equal(HttpStatusCode.Created, created.StatusCode)
                use! createdJson = readJson created
                let breachId = createdJson.RootElement.GetProperty("id").GetGuid()

                use! accrued = client.PostAsync($"/api/breaches/{breachId}/accrue", null)
                Assert.Equal(HttpStatusCode.OK, accrued.StatusCode)

                use! built =
                    client.PostAsJsonAsync(
                        "/api/settlements",
                        {| periodStart = monthStart
                           periodEnd = monthEnd |}
                    )

                Assert.Equal(HttpStatusCode.Created, built.StatusCode)
                use! builtJson = readJson built
                let items = builtJson.RootElement.GetProperty("items")
                let settlementId = items[0].GetProperty("settlementId").GetGuid()

                use! posted = client.PostAsync($"/api/settlements/{settlementId}/post", null)
                Assert.Equal(HttpStatusCode.Accepted, posted.StatusCode)

                // Also open a dispute on a second breach to verify Workflow Engine + Hub dispute events
                let disputeBreachPayload =
                    {| contractId = Guid.Parse("12000000-0000-0000-0000-000000000001")
                       slaClauseId = Guid.Parse("13000000-0000-0000-0000-000000000001")
                       sourceRef = $"wired-dispute-{Guid.NewGuid():N}"
                       metricValue = 81.0M
                       unitsMissed = Nullable<decimal>()
                       observedAt = DateTimeOffset.Parse("2026-10-06T09:00:00Z")
                       reportedAt = DateTimeOffset.Parse("2026-10-06T10:00:00Z") |}

                use! created2 = client.PostAsJsonAsync("/api/breaches/manual", disputeBreachPayload)
                use! created2Json = readJson created2
                let disputeBreachId = created2Json.RootElement.GetProperty("id").GetGuid()

                use! accrued2 = client.PostAsync($"/api/breaches/{disputeBreachId}/accrue", null)
                Assert.Equal(HttpStatusCode.OK, accrued2.StatusCode)

                use! disputed =
                    client.PostAsJsonAsync(
                        $"/api/breaches/{disputeBreachId}/dispute",
                        {| reason = "Supplier challenged downtime window" |}
                    )

                Assert.Equal(HttpStatusCode.OK, disputed.StatusCode)

                // Wait for OutboxPollingHostedService to deliver all calls including retry on /api/invoices
                let! allDelivered =
                    waitUntil (TimeSpan.FromSeconds 15.0) (fun () ->
                        let recorded = ecosystemServer.Calls

                        let invoiceAttempts =
                            recorded |> List.filter (fun c -> c.Path = "/api/invoices") |> List.length

                        let hasSettlementPosted =
                            recorded
                            |> List.exists (fun c -> c.Path = "/api/events" && c.Body.Contains("settlement.posted"))

                        let hasPenaltyAccrued =
                            recorded
                            |> List.exists (fun c -> c.Path = "/api/events" && c.Body.Contains("penalty.accrued"))

                        let hasVpi = recorded |> List.exists (fun c -> c.Path = "/api/signals")

                        let hasWorkflow =
                            recorded
                            |> List.exists (fun c -> c.Path = "/api/workflows/dispute-escalation/runs")

                        invoiceAttempts >= 2 && hasSettlementPosted && hasPenaltyAccrued && hasVpi && hasWorkflow)

                let callsSummary =
                    ecosystemServer.Calls
                    |> List.map (fun c -> $"{c.Path}:{c.Body.Substring(0, min 80 c.Body.Length)}")
                    |> String.concat " | "

                Assert.True(allDelivered, $"Hosted outbox worker did not deliver all expected ecosystem calls within timeout. Calls=({ecosystemServer.Calls.Length}): {callsSummary}")

                use! detail = client.GetAsync($"/api/settlements/{settlementId}")
                use! detailJson = readJson detail
                Assert.Equal("posted", detailJson.RootElement.GetProperty("status").GetString())
            finally
                (ecosystemServer :> IAsyncDisposable).DisposeAsync().AsTask().GetAwaiter().GetResult()
        }

    interface IClassFixture<PostgresFixture>

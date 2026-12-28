namespace Slapen.Application.Tests

open System
open System.Threading
open System.Threading.Tasks
open DotNet.Testcontainers.Builders
open DotNet.Testcontainers.Containers
open FsUnit.Xunit
open NATS.Client.Core
open NATS.Client.JetStream
open NATS.Client.JetStream.Models
open Slapen.Ecosystem
open Xunit

type NatsIntegrationTests() =
    let container: IContainer =
        ContainerBuilder("nats:2.10-alpine")
            .WithImage("nats:2.10-alpine")
            .WithPortBinding(4222, true)
            .WithCommand("-js")
            .Build()

    interface IAsyncLifetime with
        member _.InitializeAsync() =
            ValueTask(
                task {
                    do! container.StartAsync()
                    do! Task.Delay 500
                }
            )

        member _.DisposeAsync() =
            ValueTask(container.DisposeAsync().AsTask())

    [<Fact>]
    member _.``JetStream NATS boundary consumes staged Contract Lifecycle events durably``() : Task =
        task {
            let url = $"nats://127.0.0.1:{container.GetMappedPublicPort(4222)}"

            let connection =
                NatsConnection.create
                    { Url = url
                      CredentialsPath = None
                      StreamName = "ECOSYSTEM_EVENTS"
                      DurableName = "slapen_obligation_consumer"
                      Enabled = true }

            let! status = NatsConnection.connect connection
            status |> should equal NatsConnection.Connected

            let payload =
                """{"event_id":"nats-it-001","contract_ref":"contract-acme-001","clause_ref":"Schedule B 2.3.1","metric_value":88,"observed_at":"2026-05-05T00:00:00Z","reported_at":"2026-05-05T00:00:01Z"}"""

            // Publish BEFORE consuming to prove real JetStream stream durability (not transient core pub/sub)
            do! NatsConnection.publish connection "contract.obligation.breached" payload
            let! message = NatsConnection.consumeOnce connection "contract.obligation.breached" (TimeSpan.FromSeconds 5.0)

            message |> should equal (Some payload)
        }

    [<Fact>]
    member _.``JetStream durable consumer redelivers message after Nak and stops after Ack``() : Task =
        task {
            let url = $"nats://127.0.0.1:{container.GetMappedPublicPort(4222)}"
            let subject = $"contract.obligation.naktest.{Guid.NewGuid():N}"
            let streamName = $"TEST_STREAM_{Guid.NewGuid():N}".Substring(0, 20)

            let connection =
                NatsConnection.create
                    { Url = url
                      CredentialsPath = None
                      StreamName = streamName
                      DurableName = "slapen_nak_consumer"
                      Enabled = true }

            let payload = """{"event_id":"nats-nak-001"}"""
            do! NatsConnection.publish connection subject payload

            let mutable attempts = 0

            // First delivery NAKs (simulating transient persistence failure)
            let! firstDelivered =
                NatsConnection.consumeNextWithAck
                    connection
                    subject
                    (TimeSpan.FromSeconds 5.0)
                    (fun body ->
                        attempts <- attempts + 1
                        body |> should equal payload
                        Task.FromResult Nak)
                    CancellationToken.None

            firstDelivered |> should equal true

            // Second delivery receives the redelivered message and ACKs it
            let! secondDelivered =
                NatsConnection.consumeNextWithAck
                    connection
                    subject
                    (TimeSpan.FromSeconds 5.0)
                    (fun body ->
                        attempts <- attempts + 1
                        body |> should equal payload
                        Task.FromResult Ack)
                    CancellationToken.None

            secondDelivered |> should equal true
            attempts |> should equal 2

            // Third poll finds no message remaining
            let! thirdDelivered =
                NatsConnection.consumeNextWithAck
                    connection
                    subject
                    (TimeSpan.FromSeconds 1.5)
                    (fun _ -> Task.FromResult Ack)
                    CancellationToken.None

            thirdDelivered |> should equal false
        }

    [<Fact>]
    member _.``disabled NATS connection returns Disabled and performs no network calls``() : Task =
        task {
            let connection =
                NatsConnection.create
                    { Url = "nats://127.0.0.1:1"
                      CredentialsPath = None
                      StreamName = "ECOSYSTEM_EVENTS"
                      DurableName = "slapen_disabled"
                      Enabled = false }

            let! status = NatsConnection.connect connection
            let! msg = NatsConnection.consumeOnce connection "contract.obligation.breached" (TimeSpan.FromSeconds 1.0)

            status |> should equal NatsConnection.Disabled
            msg |> should equal None
        }

    [<Fact>]
    member _.``JetStream ensureStream preserves pre-existing subjects on a shared stream when adding a new subject``() : Task =
        task {
            let url = $"nats://127.0.0.1:{container.GetMappedPublicPort(4222)}"
            let streamName = $"SHARED_ECO_{Guid.NewGuid():N}".Substring(0, 22)
            let existingSubjectA = "invoice.recon.>"
            let existingSubjectB = "vendor.signal.emitted"
            let slapenSubject = "contract.obligation.breached"

            // Pre-create a shared stream owned alongside other ecosystem services
            use rawClient = new NATS.Client.Core.NatsConnection(NatsOpts(Url = url))
            do! rawClient.ConnectAsync()
            let js = NatsJSContext(rawClient)
            let! _created = js.CreateStreamAsync(StreamConfig(streamName, [| existingSubjectA; existingSubjectB |]))

            let connection =
                NatsConnection.create
                    { Url = url
                      CredentialsPath = None
                      StreamName = streamName
                      DurableName = "slapen_shared_stream_consumer"
                      Enabled = true }

            let payload = """{"event_id":"nats-shared-001"}"""
            do! NatsConnection.publish connection slapenSubject payload
            let! received = NatsConnection.consumeOnce connection slapenSubject (TimeSpan.FromSeconds 5.0)
            received |> should equal (Some payload)

            // Verify pre-existing subjects were preserved AND Slapen's subject was merged
            let! streamAfterAdd = js.GetStreamAsync(streamName)
            let subjectsAfterAdd = streamAfterAdd.Info.Config.Subjects |> Seq.toList
            subjectsAfterAdd |> List.contains existingSubjectA |> should equal true
            subjectsAfterAdd |> List.contains existingSubjectB |> should equal true
            subjectsAfterAdd |> List.contains slapenSubject |> should equal true
            subjectsAfterAdd.Length |> should equal 3

            // Publishing to a subject already covered by existing wildcard must leave stream subjects untouched
            do! NatsConnection.publish connection "invoice.recon.credit_note.posted" """{"id":"cn-1"}"""
            let! streamAfterCovered = js.GetStreamAsync(streamName)
            let subjectsAfterCovered = streamAfterCovered.Info.Config.Subjects |> Seq.toList
            subjectsAfterCovered |> should equal subjectsAfterAdd
        }

namespace Slapen.Ecosystem

open System.IO
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading.Tasks

type HubEvent =
    { EventType: string
      EventId: string
      PayloadJson: string }

type HubClient = private { Http: EcosystemHttpClient }

[<RequireQualifiedAccess>]
module HubClient =
    let create httpClient config =
        { Http = EcosystemHttpClient.create httpClient config }

    let isEnabled client =
        EcosystemHttpClient.isEnabled client.Http

    let private eventJson event =
        use stream = new MemoryStream()
        use writer = new Utf8JsonWriter(stream)
        writer.WriteStartObject()
        writer.WriteString("event_type", event.EventType)
        writer.WriteString("event_id", event.EventId)
        writer.WritePropertyName("payload")

        if System.String.IsNullOrWhiteSpace event.PayloadJson then
            writer.WriteRawValue("{}")
        else
            writer.WriteRawValue(event.PayloadJson)

        writer.WriteEndObject()
        writer.Flush()
        Encoding.UTF8.GetString(stream.ToArray())

    let emit client event : Task<Result<unit, string>> =
        task {
            let! result = EcosystemHttpClient.sendJson client.Http HttpMethod.Post "/api/events" None (eventJson event)

            return Result.map ignore result
        }

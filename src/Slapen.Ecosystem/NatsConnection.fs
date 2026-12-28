namespace Slapen.Ecosystem

open System
open System.Threading
open System.Threading.Tasks
open NATS.Client.Core
open NATS.Client.JetStream
open NATS.Client.JetStream.Models

type NatsConnectionConfig =
    { Url: string
      CredentialsPath: string option
      StreamName: string
      DurableName: string
      Enabled: bool }

type NatsAckDecision =
    | Ack
    | Nak
    | Term

type NatsConnection =
    private { Config: NatsConnectionConfig }

[<RequireQualifiedAccess>]
module NatsConnection =
    type ConnectionResult =
        | Disabled
        | Connected

    let create config = { Config = config }

    let isEnabled (connection: NatsConnection) =
        connection.Config.Enabled
        && not (String.IsNullOrWhiteSpace connection.Config.Url)
        && not (String.IsNullOrWhiteSpace connection.Config.StreamName)

    let config (connection: NatsConnection) = connection.Config

    let private buildOptions (cfg: NatsConnectionConfig) =
        let authOpts =
            match cfg.CredentialsPath with
            | Some path when not (String.IsNullOrWhiteSpace path) ->
                NatsAuthOpts(CredsFile = path)
            | _ -> NatsAuthOpts.Default

        NatsOpts(
            Url = cfg.Url,
            AuthOpts = authOpts,
            ConnectTimeout = TimeSpan.FromSeconds 5.0,
            RequestTimeout = TimeSpan.FromSeconds 5.0
        )

    let private openClient (connection: NatsConnection) (ct: CancellationToken) =
        task {
            let client = new NATS.Client.Core.NatsConnection(buildOptions connection.Config)
            do! client.ConnectAsync().AsTask().WaitAsync(ct)
            return client
        }

    let private ensureStream (js: INatsJSContext) (streamName: string) (subject: string) (ct: CancellationToken) =
        task {
            let streamConfig = StreamConfig(streamName, [| subject |])
            let! _stream = js.CreateOrUpdateStreamAsync(streamConfig, ct)
            return ()
        }

    let private ensureDurableConsumer
        (js: INatsJSContext)
        (streamName: string)
        (durableName: string)
        (subject: string)
        (ct: CancellationToken)
        =
        task {
            let consumerConfig =
                ConsumerConfig(
                    Name = durableName,
                    DurableName = durableName,
                    AckPolicy = ConsumerConfigAckPolicy.Explicit,
                    FilterSubject = subject,
                    AckWait = TimeSpan.FromSeconds 30.0
                )

            return! js.CreateOrUpdateConsumerAsync(streamName, consumerConfig, ct)
        }

    let connect (connection: NatsConnection) : Task<ConnectionResult> =
        task {
            if not (isEnabled connection) then
                return Disabled
            else
                use! client = openClient connection CancellationToken.None
                let! _rtt = client.PingAsync()
                let js = NatsJSContext(client)
                let! _account = js.GetAccountInfoAsync()
                return Connected
        }

    let publish (connection: NatsConnection) (subject: string) (payload: string) : Task =
        task {
            if isEnabled connection then
                use! client = openClient connection CancellationToken.None
                let js = NatsJSContext(client)
                do! ensureStream js connection.Config.StreamName subject CancellationToken.None
                let! ack = js.PublishAsync<string>(subject, payload)
                ack.EnsureSuccess()
            else
                ()
        }

    let private nextOptsWithMinTimeout (timeout: TimeSpan) =
        let minExpires = TimeSpan.FromMilliseconds 1100.0
        let effective = if timeout > minExpires then timeout else minExpires
        NatsJSNextOpts(Expires = effective)

    let consumeNextWithAck
        (connection: NatsConnection)
        (subject: string)
        (timeout: TimeSpan)
        (handler: string -> Task<NatsAckDecision>)
        (ct: CancellationToken)
        : Task<bool> =
        task {
            if not (isEnabled connection) then
                return false
            else
                use! client = openClient connection ct
                let js = NatsJSContext(client)
                do! ensureStream js connection.Config.StreamName subject ct
                let! consumer = ensureDurableConsumer js connection.Config.StreamName connection.Config.DurableName subject ct
                let nextOpts = nextOptsWithMinTimeout timeout
                let! maybeMsg = consumer.NextAsync<string>(opts = nextOpts, cancellationToken = ct)

                if maybeMsg.HasValue then
                    let msg = maybeMsg.Value
                    let payload = if isNull msg.Data then "" else msg.Data

                    let! decision =
                        task {
                            try
                                return! handler payload
                            with _ ->
                                return Nak
                        }

                    match decision with
                    | Ack -> do! msg.AckAsync(cancellationToken = ct)
                    | Nak -> do! msg.NakAsync(cancellationToken = ct)
                    | Term -> do! msg.AckTerminateAsync(cancellationToken = ct)

                    return true
                else
                    return false
        }

    let consumeOnce (connection: NatsConnection) (subject: string) (timeout: TimeSpan) : Task<string option> =
        task {
            let mutable received: string option = None

            let! _ =
                consumeNextWithAck
                    connection
                    subject
                    timeout
                    (fun payload ->
                        received <- Some payload
                        Task.FromResult Ack)
                    CancellationToken.None

            return received
        }

    let runDurableLoop
        (connection: NatsConnection)
        (subject: string)
        (pollTimeout: TimeSpan)
        (handler: string -> Task<NatsAckDecision>)
        (ct: CancellationToken)
        : Task =
        task {
            if not (isEnabled connection) then
                return ()
            else
                use! client = openClient connection ct
                let js = NatsJSContext(client)
                do! ensureStream js connection.Config.StreamName subject ct
                let! consumer = ensureDurableConsumer js connection.Config.StreamName connection.Config.DurableName subject ct
                let nextOpts = nextOptsWithMinTimeout pollTimeout

                while not ct.IsCancellationRequested do
                    let! maybeMsg = consumer.NextAsync<string>(opts = nextOpts, cancellationToken = ct)

                    if maybeMsg.HasValue then
                        let msg = maybeMsg.Value
                        let payload = if isNull msg.Data then "" else msg.Data

                        let! decision =
                            task {
                                try
                                    return! handler payload
                                with _ ->
                                    return Nak
                            }

                        match decision with
                        | Ack -> do! msg.AckAsync(cancellationToken = ct)
                        | Nak -> do! msg.NakAsync(cancellationToken = ct)
                        | Term -> do! msg.AckTerminateAsync(cancellationToken = ct)
        }

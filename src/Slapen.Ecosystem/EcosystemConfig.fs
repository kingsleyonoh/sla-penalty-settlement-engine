namespace Slapen.Ecosystem

open System
open Microsoft.Extensions.Configuration

type EcosystemSettings =
    { NotificationHub: EcosystemHttpClientConfig
      WorkflowEngine: EcosystemHttpClientConfig
      InvoiceRecon: EcosystemHttpClientConfig
      Vpi: EcosystemHttpClientConfig
      ContractLifecycle: EcosystemHttpClientConfig
      Nats: NatsConnectionConfig }

[<RequireQualifiedAccess>]
module EcosystemSettings =
    let private optionalString (config: IConfiguration) (key: string) =
        let value = config[key]
        if String.IsNullOrWhiteSpace value then None else Some(value.Trim())

    let private boolFlag (config: IConfiguration) (key: string) =
        match optionalString config key with
        | Some value -> String.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
        | None -> false

    let private httpConfig (config: IConfiguration) enabledKey urlKey apiKeyKey : EcosystemHttpClientConfig =
        let baseUrl = optionalString config urlKey
        let apiKey = optionalString config apiKeyKey
        let enabled = boolFlag config enabledKey && baseUrl.IsSome && apiKey.IsSome

        { BaseUrl = baseUrl
          ApiKey = apiKey
          Enabled = enabled }

    let fromConfiguration (config: IConfiguration) : EcosystemSettings =
        let natsUrl = optionalString config "NATS_URL" |> Option.defaultValue ""
        let natsEnabled = boolFlag config "NATS_ENABLED" && not (String.IsNullOrWhiteSpace natsUrl)

        let streamName =
            optionalString config "NATS_STREAM_NAME"
            |> Option.defaultValue "ECOSYSTEM_EVENTS"

        let durableName =
            optionalString config "NATS_DURABLE_NAME"
            |> Option.defaultValue "slapen_obligation_consumer"

        { NotificationHub =
            httpConfig config "NOTIFICATION_HUB_ENABLED" "NOTIFICATION_HUB_URL" "NOTIFICATION_HUB_API_KEY"
          WorkflowEngine =
            httpConfig config "WORKFLOW_ENGINE_ENABLED" "WORKFLOW_ENGINE_URL" "WORKFLOW_ENGINE_API_KEY"
          InvoiceRecon =
            httpConfig config "INVOICE_RECON_ENABLED" "INVOICE_RECON_URL" "INVOICE_RECON_API_KEY"
          Vpi = httpConfig config "VPI_ENABLED" "VPI_URL" "VPI_API_KEY"
          ContractLifecycle =
            httpConfig config "CONTRACT_LIFECYCLE_ENABLED" "CONTRACT_LIFECYCLE_URL" "CONTRACT_LIFECYCLE_API_KEY"
          Nats =
            { Url = natsUrl
              CredentialsPath = optionalString config "NATS_CREDS_PATH"
              StreamName = streamName
              DurableName = durableName
              Enabled = natsEnabled } }

    let disabled : EcosystemSettings =
        let off =
            { BaseUrl = None
              ApiKey = None
              Enabled = false }

        { NotificationHub = off
          WorkflowEngine = off
          InvoiceRecon = off
          Vpi = off
          ContractLifecycle = off
          Nats =
            { Url = ""
              CredentialsPath = None
              StreamName = "ECOSYSTEM_EVENTS"
              DurableName = "slapen_obligation_consumer"
              Enabled = false } }

    let isHttpEnabled (cfg: EcosystemHttpClientConfig) =
        cfg.Enabled
        && Option.exists (String.IsNullOrWhiteSpace >> not) cfg.BaseUrl
        && Option.exists (String.IsNullOrWhiteSpace >> not) cfg.ApiKey

    let isNatsEnabled (cfg: NatsConnectionConfig) =
        cfg.Enabled && not (String.IsNullOrWhiteSpace cfg.Url)

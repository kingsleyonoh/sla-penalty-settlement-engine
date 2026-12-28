namespace Slapen.Ecosystem

open System
open System.Net.Http
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection

type EcosystemClientFactory(httpClientFactory: IHttpClientFactory) =
    member _.Hub(config) =
        HubClient.create (httpClientFactory.CreateClient "slapen.notification-hub") config

    member _.Workflow(config) =
        WorkflowClient.create (httpClientFactory.CreateClient "slapen.workflow-engine") config

    member _.InvoiceRecon(config) =
        InvoiceReconClient.create (httpClientFactory.CreateClient "slapen.invoice-recon") config

    member _.Vpi(config) =
        VpiClient.create (httpClientFactory.CreateClient "slapen.vpi") config

    member _.ContractLifecycle(config) =
        ContractLifecycleClient.create (httpClientFactory.CreateClient "slapen.contract-lifecycle") config

type EcosystemClients(factory: EcosystemClientFactory, settings: EcosystemSettings) =
    member _.Settings = settings
    member _.Hub() = factory.Hub settings.NotificationHub
    member _.Workflow() = factory.Workflow settings.WorkflowEngine
    member _.InvoiceRecon() = factory.InvoiceRecon settings.InvoiceRecon
    member _.Vpi() = factory.Vpi settings.Vpi
    member _.ContractLifecycle() = factory.ContractLifecycle settings.ContractLifecycle
    member _.Nats() = NatsConnection.create settings.Nats

[<RequireQualifiedAccess>]
module EcosystemServiceRegistration =
    let private configureClient (client: HttpClient) =
        client.Timeout <- TimeSpan.FromSeconds 30.0

    let addSlapenEcosystem (services: IServiceCollection) (_configuration: IConfiguration) =
        services.AddSingleton<EcosystemSettings>(fun sp ->
            EcosystemSettings.fromConfiguration (sp.GetRequiredService<IConfiguration>()))
        |> ignore

        for name in
            [ "slapen.notification-hub"
              "slapen.workflow-engine"
              "slapen.invoice-recon"
              "slapen.vpi"
              "slapen.contract-lifecycle" ] do
            services.AddHttpClient(name, Action<HttpClient> configureClient) |> ignore

        services.AddSingleton<EcosystemClientFactory>() |> ignore
        services.AddSingleton<EcosystemClients>() |> ignore

        services.AddSingleton<NatsConnection>(fun sp ->
            let settings = sp.GetRequiredService<EcosystemSettings>()
            NatsConnection.create settings.Nats)
        |> ignore

        services

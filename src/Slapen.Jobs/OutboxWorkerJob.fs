namespace Slapen.Jobs

open System
open System.Threading.Tasks
open Npgsql
open Slapen.Application
open Slapen.Data
open Slapen.Ecosystem

[<RequireQualifiedAccess>]
module OutboxWorkerJob =
    let execute dataSource options handler now =
        OutboxProcessor.processDue dataSource options handler now

    let executeWithEcosystem
        (dataSource: NpgsqlDataSource)
        (options: OutboxProcessorOptions)
        (clients: EcosystemClients)
        (now: DateTimeOffset)
        : Task<OutboxProcessResult> =
        let dispatcher = EcosystemOutboxDispatcher.create dataSource clients (fun () -> now)
        OutboxProcessor.processDue dataSource options dispatcher now

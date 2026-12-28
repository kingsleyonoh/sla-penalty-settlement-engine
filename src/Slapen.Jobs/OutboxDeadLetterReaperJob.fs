namespace Slapen.Jobs

open System
open System.Text.Json
open System.Threading.Tasks
open Npgsql
open Slapen.Data

[<RequireQualifiedAccess>]
module OutboxDeadLetterReaperJob =
    let execute (runner: DateTimeOffset -> Task<int>) (now: DateTimeOffset) : Task<int> = runner now

    let private trySettlementId (payloadJson: string) =
        try
            use doc = JsonDocument.Parse payloadJson
            let mutable prop = Unchecked.defaultof<JsonElement>

            if doc.RootElement.TryGetProperty("settlement_id", &prop) then
                match Guid.TryParse(prop.GetString()) with
                | true, id -> Some id
                | false, _ -> None
            else
                None
        with _ ->
            None

    let executeReap (dataSource: NpgsqlDataSource) (_now: DateTimeOffset) : Task<int> =
        task {
            let! deadMessages = OutboxRepository.listDead dataSource 100
            let mutable transitioned = 0

            for message in deadMessages do
                if
                    message.Operation = "invoice_recon.post_credit_note"
                    || message.Operation = "invoice_recon.post_debit_memo"
                then
                    match trySettlementId message.PayloadJson with
                    | Some settlementId ->
                        let scope = TenantScope.create message.TenantId
                        let err = message.LastError |> Option.defaultValue "outbox_dead_lettered"

                        let! updated =
                            SettlementPostingRepository.markDeadLetterFailed dataSource scope settlementId err

                        if updated then
                            transitioned <- transitioned + 1
                    | None -> ()

            return transitioned
        }

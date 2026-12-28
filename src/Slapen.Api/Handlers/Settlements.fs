namespace Slapen.Api.Handlers

open System
open Giraffe
open Microsoft.AspNetCore.Http
open Npgsql
open Slapen.Api
open Slapen.Api.Middleware
open Slapen.Application
open Slapen.Audit
open Slapen.Data
open Slapen.Domain
open Slapen.Ecosystem
open Slapen.Templates

[<CLIMutable>]
type BuildSettlementsRequest =
    { PeriodStart: Nullable<DateOnly>
      PeriodEnd: Nullable<DateOnly> }

[<RequireQualifiedAccess>]
module Settlements =
    let private listDto (row: SettlementListItem) =
        {| id = row.Id
           counterpartyName = row.CounterpartyName
           contractReference = row.ContractReference
           amountCents = row.AmountCents
           currency = row.Currency
           status = row.Status
           createdAt = row.CreatedAt |}

    let private detailDto (row: SettlementRecord) =
        {| id = row.Id
           counterpartyId = row.CounterpartyId
           contractId = row.ContractId
           currency = row.Currency
           amountCents = row.AmountCents
           status = row.Status
           pdfUrl = row.PdfUrl |}

    let list: HttpHandler =
        fun next ctx ->
            task {
                let dataSource = ctx.GetService<NpgsqlDataSource>()
                let scope = TenantAuth.requireScope ctx

                let limit =
                    match ctx.TryGetQueryStringValue "limit" with
                    | Some value ->
                        match Int32.TryParse value with
                        | true, parsed -> Response.clampLimit parsed
                        | _ -> 50
                    | None -> 50

                let! rows = SettlementUiRepository.list dataSource scope limit
                return! json {| items = rows |> List.map listDto |} next ctx
            }

    let detail settlementId : HttpHandler =
        fun next ctx ->
            task {
                let dataSource = ctx.GetService<NpgsqlDataSource>()
                let scope = TenantAuth.requireScope ctx
                let! row = SettlementsRepository.findById dataSource scope settlementId

                match row with
                | None -> return! Response.notFound next ctx
                | Some settlement -> return! json (detailDto settlement) next ctx
            }

    let build: HttpHandler =
        fun next ctx ->
            task {
                let dataSource = ctx.GetService<NpgsqlDataSource>()
                let scope = TenantAuth.requireScope ctx
                let now = DateTimeOffset.UtcNow

                let! request =
                    task {
                        let hasExplicitEmptyLength =
                            ctx.Request.ContentLength.HasValue && ctx.Request.ContentLength.Value = 0L

                        if hasExplicitEmptyLength then
                            return None
                        elif ctx.Request.ContentLength.HasValue && ctx.Request.ContentLength.Value > 0L then
                            let! parsed = ctx.BindJsonAsync<BuildSettlementsRequest>()
                            return Some parsed
                        else
                            let! rawBody = ctx.ReadBodyFromRequestAsync()

                            if String.IsNullOrWhiteSpace rawBody then
                                return None
                            else
                                let serializer = ctx.GetJsonSerializer()
                                return Some(serializer.Deserialize<BuildSettlementsRequest>(rawBody))
                    }

                let defaultStart = DateOnly(now.Year, now.Month, 1)
                let defaultEnd = defaultStart.AddMonths(1).AddDays(-1)

                let periodStart =
                    request
                    |> Option.bind (fun r -> if r.PeriodStart.HasValue then Some r.PeriodStart.Value else None)
                    |> Option.defaultValue defaultStart

                let periodEnd =
                    request
                    |> Option.bind (fun r -> if r.PeriodEnd.HasValue then Some r.PeriodEnd.Value else None)
                    |> Option.defaultValue defaultEnd

                let! outcome = SettlementBuilder.buildPending dataSource scope periodStart periodEnd CreatedBy.System now

                match outcome with
                | SettlementBuilder.TenantNotFound -> return! Response.notFound next ctx
                | SettlementBuilder.NothingToBuild ->
                    return! json {| status = "nothing_to_build"; items = [||] |} next ctx
                | SettlementBuilder.Built items ->
                    for item in items do
                        let! _ =
                            AuditRecorder.record
                                dataSource
                                scope
                                { Actor = AuditActor.System "api"
                                  Action = "settlement.built"
                                  EntityKind = "settlement"
                                  EntityId = item.SettlementId
                                  BeforeStateJson = None
                                  AfterStateJson = None }

                        ()

                    let dtos =
                        items
                        |> List.map (fun item ->
                            {| settlementId = item.SettlementId
                               settlementNumber = item.Snapshot.SettlementNumber
                               amountCents = item.AmountCents
                               currency = item.Snapshot.Currency |})

                    return!
                        Response.created
                            "/api/settlements"
                            {| status = "built"
                               items = dtos |}
                            next
                            ctx
            }

    let approve settlementId : HttpHandler =
        fun next ctx ->
            task {
                let dataSource = ctx.GetService<NpgsqlDataSource>()
                let scope = TenantAuth.requireScope ctx
                let! approved = SettlementUiRepository.approve dataSource scope settlementId DateTimeOffset.UtcNow

                if approved then
                    let! _ =
                        AuditRecorder.record
                            dataSource
                            scope
                            { Actor = AuditActor.System "api"
                              Action = "settlement.approved"
                              EntityKind = "settlement"
                              EntityId = settlementId
                              BeforeStateJson = None
                              AfterStateJson = None }

                    return! json {| status = "ready"; id = settlementId |} next ctx
                else
                    let! existing = SettlementsRepository.findById dataSource scope settlementId

                    match existing with
                    | None -> return! Response.notFound next ctx
                    | Some row -> return! Response.conflict $"Settlement cannot be approved from status '{row.Status}'." next ctx
            }

    let post settlementId : HttpHandler =
        fun next ctx ->
            task {
                let dataSource = ctx.GetService<NpgsqlDataSource>()
                let settings = ctx.GetService<EcosystemSettings>()
                let scope = TenantAuth.requireScope ctx
                let now = DateTimeOffset.UtcNow

                let! outcome =
                    SettlementPoster.postReadySettlement
                        dataSource
                        scope
                        { InvoiceReconEnabled = EcosystemSettings.isHttpEnabled settings.InvoiceRecon
                          LocalPdfDirectory = None }
                        settlementId
                        now

                match outcome with
                | SettlementPoster.NotFound -> return! Response.notFound next ctx
                | SettlementPoster.SnapshotMissing ->
                    return! Response.conflict "Settlement PDF snapshot is missing." next ctx
                | SettlementPoster.InvalidStatus status ->
                    return! Response.conflict $"Settlement cannot be posted from status '{status}'." next ctx
                | SettlementPoster.AlreadyPosted path ->
                    return! json {| status = "already_posted"; pdfUrl = path |} next ctx
                | SettlementPoster.PostedLocalPdf path ->
                    do! EcosystemSideEffects.onSettlementPostedLocal dataSource scope settings settlementId path now

                    let! _ =
                        AuditRecorder.record
                            dataSource
                            scope
                            { Actor = AuditActor.System "api"
                              Action = "settlement.posted_local"
                              EntityKind = "settlement"
                              EntityId = settlementId
                              BeforeStateJson = None
                              AfterStateJson = None }

                    return! json {| status = "posted_local"; pdfUrl = path |} next ctx
                | SettlementPoster.EnqueuedInvoiceRecon outboxId ->
                    let! _ =
                        AuditRecorder.record
                            dataSource
                            scope
                            { Actor = AuditActor.System "api"
                              Action = "settlement.posting_enqueued"
                              EntityKind = "settlement"
                              EntityId = settlementId
                              BeforeStateJson = None
                              AfterStateJson = None }

                    return!
                        (setStatusCode StatusCodes.Status202Accepted
                         >=> json
                                 {| status = "posting_enqueued"
                                    settlementId = settlementId
                                    outboxId = outboxId |})
                            next
                            ctx
            }

    let pdf settlementId : HttpHandler =
        fun next ctx ->
            task {
                let dataSource = ctx.GetService<NpgsqlDataSource>()
                let scope = TenantAuth.requireScope ctx
                let! settlement = SettlementsRepository.findById dataSource scope settlementId

                match settlement |> Option.bind _.PdfSnapshotJson with
                | None -> return! Response.notFound next ctx
                | Some snapshotJson ->
                    let bytes =
                        snapshotJson
                        |> SettlementPdf.deserializeSnapshot
                        |> PdfRenderer.renderSettlement

                    ctx.Response.ContentType <- "application/pdf"
                    ctx.Response.Headers.ContentDisposition <- $"attachment; filename=\"settlement-{settlementId}.pdf\""
                    return! ctx.WriteBytesAsync bytes
            }

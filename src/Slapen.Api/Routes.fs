namespace Slapen.Api

open System
open Giraffe
open Slapen.Api.Handlers
open Slapen.Api.Ui

[<RequireQualifiedAccess>]
module Routes =
    let app: HttpHandler =
        choose
            [ GET
              >=> choose
                      [ route "/login" >=> UiAuth.login
                        route "/" >=> UiDashboard.dashboard
                        route "/breaches" >=> UiBreachLedger.breaches
                        routef "/breaches/%O" UiBreachLedger.breachDetail
                        route "/contracts" >=> UiDirectories.contracts
                        routef "/contracts/%O" UiContracts.contractDetail
                        route "/counterparties" >=> UiDirectories.counterparties
                        route "/ledger" >=> UiBreachLedger.ledger
                        route "/settlements" >=> UiSettlements.list
                        routef "/settlements/%O" UiSettlements.detail
                        routef "/settlements/%O/preview" UiSettlements.preview
                        routef "/settlements/%O/download" UiSettlements.download
                        route "/settings/tenant" >=> UiDashboard.settings
                        route "/settings/ingestion" >=> UiIngestionSettings.page ]
              POST
              >=> choose
                      [ route "/login" >=> UiAuth.loginPost
                        route "/logout" >=> UiAuth.logout
                        route "/breaches" >=> UiBreachLedger.createBreach
                        route "/breaches/csv" >=> UiBreachLedger.uploadCsv
                        routef "/breaches/%O/accrue" UiBreachLedger.accrue
                        routef "/breaches/%O/reverse" UiBreachLedger.reverse
                        routef "/breaches/%O/dispute" UiBreachLedger.dispute
                        routef "/breaches/%O/resolve-our-favor" UiBreachLedger.resolveOurFavor
                        routef "/breaches/%O/resolve-against-us" UiBreachLedger.resolveAgainstUs
                        route "/settlements/build" >=> UiSettlements.build
                        routef "/settlements/%O/approve" UiSettlements.approve
                        routef "/settlements/%O/post" UiSettlements.post
                        routef "/settings/ingestion/%s/%s" (fun (adapter, actionName) ->
                            UiIngestionSettings.action adapter actionName)
                        route "/contracts" >=> UiDirectories.createContract
                        routef "/contracts/%O/clauses" UiContracts.createClause
                        route "/counterparties" >=> UiDirectories.createCounterparty ]
              subRoute
                  "/api"
                  (choose
                      [ GET
                        >=> choose
                                [ route "/health" >=> Health.live
                                  route "/health/db" >=> Health.db
                                  route "/health/ready" >=> Health.ready
                                  route "/tenants/me" >=> Tenants.me
                                  route "/contracts" >=> Contracts.list
                                  routef "/contracts/%O" Contracts.detail
                                  routef "/contracts/%O/clauses" SlaClauses.list
                                  route "/breaches" >=> Breaches.list
                                  routef "/ledger/breaches/%O" Ledger.listByBreach
                                  route "/settlements" >=> Settlements.list
                                  routef "/settlements/%O" Settlements.detail
                                  routef "/settlements/%O/pdf" Settlements.pdf
                                  route "/counterparties" >=> Counterparties.list
                                  route "/audit" >=> Audit.list ]
                        POST
                        >=> choose
                                [ route "/contracts" >=> Contracts.create
                                  routef "/contracts/%O/clauses" SlaClauses.create
                                  route "/breaches/from-hub" >=> HubIngress.ingest
                                  route "/breaches" >=> Breaches.createManual
                                  route "/breaches/manual" >=> Breaches.createManual
                                  routef "/breaches/%O/accrue" Breaches.accrue
                                  routef "/breaches/%O/reverse" Breaches.reverse
                                  routef "/breaches/%O/dispute" Breaches.dispute
                                  route "/settlements" >=> Settlements.build
                                  routef "/settlements/%O/approve" Settlements.approve
                                  routef "/settlements/%O/post" Settlements.post
                                  route "/counterparties" >=> Counterparties.create ] ])
              RequestErrors.NOT_FOUND "Not Found" ]

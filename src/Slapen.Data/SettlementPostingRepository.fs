namespace Slapen.Data

open System
open System.Threading.Tasks
open Npgsql

[<RequireQualifiedAccess>]
module SettlementPostingRepository =
    let markPosting (connection: NpgsqlConnection) (transaction: NpgsqlTransaction) (scope: TenantScope) settlementId =
        task {
            use command =
                new NpgsqlCommand(
                    """
                    update settlements
                    set status = 'posting', posted_at = null, last_error = null
                    where tenant_id = @tenant_id and id = @id and status in ('ready', 'failed')
                    """,
                    connection,
                    transaction
                )

            Sql.addParameter command "tenant_id" (TenantScope.value scope)
            Sql.addParameter command "id" settlementId
            let! rows = command.ExecuteNonQueryAsync()
            return rows = 1
        }

    let markPostedLocal (dataSource: NpgsqlDataSource) scope settlementId pdfUrl (postedAt: DateTimeOffset) =
        task {
            use! connection = dataSource.OpenConnectionAsync().AsTask()

            use command =
                new NpgsqlCommand(
                    """
                    update settlements
                    set status = 'posted', pdf_url = @pdf_url, posted_at = @posted_at, last_error = null
                    where tenant_id = @tenant_id
                      and id = @id
                      and status in ('ready', 'posting', 'posted')
                    """,
                    connection
                )

            Sql.addParameter command "tenant_id" (TenantScope.value scope)
            Sql.addParameter command "id" settlementId
            Sql.addParameter command "pdf_url" pdfUrl
            Sql.addParameter command "posted_at" postedAt
            let! rows = command.ExecuteNonQueryAsync()
            return rows = 1
        }

    let markPostedInvoiceRecon
        (dataSource: NpgsqlDataSource)
        (scope: TenantScope)
        (settlementId: Guid)
        (invoiceReconRef: string)
        (postedAt: DateTimeOffset)
        =
        task {
            use! connection = dataSource.OpenConnectionAsync().AsTask()

            use command =
                new NpgsqlCommand(
                    """
                    update settlements
                    set status = 'posted',
                        invoice_recon_ref = @invoice_recon_ref,
                        posted_at = @posted_at,
                        last_error = null
                    where tenant_id = @tenant_id
                      and id = @id
                      and status in ('ready', 'posting', 'posted')
                    """,
                    connection
                )

            Sql.addParameter command "tenant_id" (TenantScope.value scope)
            Sql.addParameter command "id" settlementId
            Sql.addParameter command "invoice_recon_ref" invoiceReconRef
            Sql.addParameter command "posted_at" postedAt
            let! rows = command.ExecuteNonQueryAsync()
            return rows = 1
        }

    let recordPostingFailure
        (dataSource: NpgsqlDataSource)
        (scope: TenantScope)
        (settlementId: Guid)
        (error: string)
        (markFailedStatus: bool)
        =
        task {
            use! connection = dataSource.OpenConnectionAsync().AsTask()

            use command =
                new NpgsqlCommand(
                    """
                    update settlements
                    set status = case when @mark_failed then 'failed' else status end,
                        last_error = @last_error,
                        retry_count = retry_count + 1
                    where tenant_id = @tenant_id
                      and id = @id
                      and status in ('posting', 'failed')
                    """,
                    connection
                )

            Sql.addParameter command "tenant_id" (TenantScope.value scope)
            Sql.addParameter command "id" settlementId
            Sql.addParameter command "mark_failed" markFailedStatus
            Sql.addParameter command "last_error" error
            let! rows = command.ExecuteNonQueryAsync()
            return rows = 1
        }

    let markDeadLetterFailed
        (dataSource: NpgsqlDataSource)
        (scope: TenantScope)
        (settlementId: Guid)
        (error: string)
        =
        task {
            use! connection = dataSource.OpenConnectionAsync().AsTask()

            use command =
                new NpgsqlCommand(
                    """
                    update settlements
                    set status = 'failed',
                        last_error = @last_error,
                        retry_count = retry_count + 1
                    where tenant_id = @tenant_id
                      and id = @id
                      and status = 'posting'
                    """,
                    connection
                )

            Sql.addParameter command "tenant_id" (TenantScope.value scope)
            Sql.addParameter command "id" settlementId
            Sql.addParameter command "last_error" error
            let! rows = command.ExecuteNonQueryAsync()
            return rows = 1
        }

namespace B2B.GraphQL.Gateway.Endpoints;

using B2B.BuildingBlocks.Cqrs;
using B2B.BuildingBlocks.Security;
using Invoicing.Service;
using Invoicing.Service.GraphQL;
using Invoicing.Service.Services;
using Microsoft.AspNetCore.Mvc;

public static class InvoicingEndpoints
{
    public static void MapInvoicingEndpoints(this WebApplication app)
    {
        app.MapGet("/api/invoicing/invoices", async (
            [FromQuery] string? status,
            [FromQuery] bool? overdueOnly,
            [FromQuery] string? search,
            ISender sender,
            CancellationToken ct) =>
        {
            var invoices = await sender.SendQueryAsync<GetInvoicesQuery, IReadOnlyList<B2BInvoiceDto>>(
                new GetInvoicesQuery(status, overdueOnly, search), ct);
            return Results.Ok(invoices);
        })
        .RequireAuthorization(B2BPolicies.InvoicingRead)
        .WithName("GetInvoices")
        .WithOpenApi();

        app.MapGet("/api/invoicing/invoices/{id:guid}", async (Guid id, ISender sender, CancellationToken ct) =>
        {
            var invoice = await sender.SendQueryAsync<GetInvoiceByIdQuery, B2BInvoiceDto?>(
                new GetInvoiceByIdQuery(id), ct);
            return invoice is null
                ? Results.NotFound(new { errorCode = "INVOICE_NOT_FOUND", message = $"Invoice {id} was not found." })
                : Results.Ok(invoice);
        })
        .RequireAuthorization(B2BPolicies.InvoicingRead)
        .WithName("GetInvoiceById")
        .WithOpenApi();

        app.MapGet("/api/invoicing/summary", async (ISender sender, CancellationToken ct) =>
        {
            var summary = await sender.SendQueryAsync<GetInvoicingSummaryQuery, InvoicingSummaryDto>(
                new GetInvoicingSummaryQuery(), ct);
            return Results.Ok(summary);
        })
        .RequireAuthorization(B2BPolicies.InvoicingRead)
        .WithName("GetInvoicingSummary")
        .WithOpenApi();

        app.MapGet("/api/invoicing/credit-notes", async ([FromQuery] Guid? invoiceId, ISender sender, CancellationToken ct) =>
        {
            var creditNotes = await sender.SendQueryAsync<GetCreditNotesQuery, IReadOnlyList<CreditNoteDto>>(
                new GetCreditNotesQuery(invoiceId), ct);
            return Results.Ok(creditNotes);
        })
        .RequireAuthorization(B2BPolicies.InvoicingRead)
        .WithName("GetCreditNotes")
        .WithOpenApi();

        app.MapGet("/api/invoicing/compliance-profiles", () =>
            Results.Ok(InvoiceComplianceProfileRegistry.GetAll()))
        .RequireAuthorization(B2BPolicies.InvoicingRead)
        .WithName("GetInvoiceComplianceProfiles")
        .WithOpenApi();

        app.MapGet("/api/invoicing/invoices/{id:guid}/document", async (
            Guid id,
            [FromQuery] string? format,
            [FromQuery] string? country,
            ISender sender,
            CancellationToken ct) =>
        {
            try
            {
                var document = await sender.SendQueryAsync<ExportInvoiceDocumentQuery, InvoiceDocumentResult?>(
                    new ExportInvoiceDocumentQuery(id, format ?? "pdf", country ?? "FR"), ct);

                return document is null
                    ? Results.NotFound(new { errorCode = "INVOICE_NOT_FOUND", message = $"Invoice {id} was not found." })
                    : Results.File(document.Content, document.ContentType, document.FileName);
            }
            catch (InvoicingDomainException ex)
            {
                return Results.BadRequest(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .RequireAuthorization(B2BPolicies.InvoicingRead)
        .WithName("ExportInvoiceDocument")
        .WithOpenApi();

        app.MapPatch("/api/invoicing/invoices/{id:guid}/pay", async (Guid id, ISender sender, CancellationToken ct) =>
        {
            try
            {
                var updated = await sender.SendCommandAsync<MarkInvoicePaidCommand, B2BInvoiceDto?>(
                    new MarkInvoicePaidCommand(id), ct);
                return updated is null
                    ? Results.NotFound(new { errorCode = "INVOICE_NOT_FOUND", message = $"Invoice {id} was not found." })
                    : Results.Ok(updated);
            }
            catch (InvoicingDomainException ex)
            {
                return Results.Conflict(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .RequireAuthorization(B2BPolicies.InvoicingWrite)
        .WithName("MarkInvoicePaid")
        .WithOpenApi();

        app.MapPost("/api/invoicing/invoices/{id:guid}/payments", async (
            Guid id,
            [FromBody] RecordInvoicePaymentCommand command,
            ISender sender,
            CancellationToken ct) =>
        {
            try
            {
                var updated = await sender.SendCommandAsync<RecordInvoicePaymentCommand, B2BInvoiceDto>(
                    command with { InvoiceId = id }, ct);
                return Results.Ok(updated);
            }
            catch (InvoicingDomainException ex) when (ex.ErrorCode == "INVOICE_NOT_FOUND")
            {
                return Results.NotFound(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (InvoicingDomainException ex) when (ex.ErrorCode is "INVOICE_ALREADY_SETTLED" or "INVOICE_CANCELLED_OR_CREDITED" or "PAYMENT_EXCEEDS_BALANCE")
            {
                return Results.Conflict(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (InvoicingDomainException ex)
            {
                return Results.BadRequest(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .RequireAuthorization(B2BPolicies.InvoicingWrite)
        .WithName("RecordInvoicePayment")
        .WithOpenApi();

        app.MapPost("/api/invoicing/invoices/{id:guid}/credit-notes", async (
            Guid id,
            [FromBody] IssueCreditNoteCommand command,
            ISender sender,
            CancellationToken ct) =>
        {
            try
            {
                var creditNote = await sender.SendCommandAsync<IssueCreditNoteCommand, CreditNoteDto>(
                    command with { InvoiceId = id }, ct);
                return Results.Created($"/api/invoicing/credit-notes?invoiceId={id}", creditNote);
            }
            catch (InvoicingDomainException ex) when (ex.ErrorCode == "INVOICE_NOT_FOUND")
            {
                return Results.NotFound(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (InvoicingDomainException ex) when (ex.ErrorCode == "CREDIT_NOTE_EXCEEDS_INVOICE")
            {
                return Results.Conflict(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
            catch (InvoicingDomainException ex)
            {
                return Results.BadRequest(new { errorCode = ex.ErrorCode, message = ex.Message });
            }
        })
        .RequireAuthorization(B2BPolicies.InvoicingWrite)
        .WithName("IssueCreditNote")
        .WithOpenApi();

        app.MapPost("/api/invoicing/invoices/refresh-overdue", async (
            [FromQuery] DateTime? asOfUtc,
            ISender sender,
            CancellationToken ct) =>
        {
            var result = await sender.SendCommandAsync<RefreshOverdueInvoicesCommand, OverdueRefreshResultDto>(
                new RefreshOverdueInvoicesCommand(asOfUtc), ct);
            return Results.Ok(result);
        })
        .RequireAuthorization(B2BPolicies.InvoicingWrite)
        .WithName("RefreshOverdueInvoices")
        .WithOpenApi();

        app.MapPost("/api/invoicing/graphql", async (
            [FromBody] InvoicingGraphQLRequest request,
            InvoicingGraphQLResolver resolver,
            CancellationToken ct) =>
        {
            var response = await resolver.ExecuteAsync(request, ct);
            return Results.Ok(response);
        })
        .RequireAuthorization(B2BPolicies.InvoicingRead)
        .WithName("ExecuteInvoicingSubgraphGraphQL")
        .WithOpenApi();
    }
}

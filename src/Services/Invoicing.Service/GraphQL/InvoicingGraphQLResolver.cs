namespace Invoicing.Service.GraphQL;

using System.Text.Json;
using System.Text.RegularExpressions;
using B2B.BuildingBlocks.Cqrs;
using B2B.BuildingBlocks.Security;

public sealed record InvoicingGraphQLRequest(
    string Query,
    string? OperationName = null,
    Dictionary<string, JsonElement>? Variables = null);

public sealed record InvoicingGraphQLError(string Message);

public sealed record InvoicingGraphQLResponse(
    Dictionary<string, object?>? Data,
    IReadOnlyList<InvoicingGraphQLError>? Errors = null);

public sealed class InvoicingGraphQLResolver(
    ISender sender,
    ITenantContext? tenantContext = null)
{
    private readonly ITenantContext _tenantContext = tenantContext ?? new AsyncLocalTenantContext();

    public async Task<InvoicingGraphQLResponse> ExecuteAsync(
        InvoicingGraphQLRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request?.Query))
        {
            return new InvoicingGraphQLResponse(null, [new InvoicingGraphQLError("GraphQL query cannot be empty.")]);
        }

        var q = request.Query.Trim();
        var vars = request.Variables ?? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

        try
        {
            return q.StartsWith("mutation", StringComparison.OrdinalIgnoreCase)
                ? await ExecuteMutationAsync(q, vars, ct)
                : await ExecuteQueryAsync(q, vars, ct);
        }
        catch (TenantAccessDeniedException ex)
        {
            return new InvoicingGraphQLResponse(null, [new InvoicingGraphQLError($"{ex.ErrorCode}: {ex.Message}")]);
        }
        catch (Exception ex)
        {
            return new InvoicingGraphQLResponse(null, [new InvoicingGraphQLError(ex.Message)]);
        }
    }

    private async Task<InvoicingGraphQLResponse> ExecuteQueryAsync(
        string queryText,
        Dictionary<string, JsonElement> vars,
        CancellationToken ct)
    {
        var data = new Dictionary<string, object?>();

        if (ContainsField(queryText, "invoices"))
        {
            var status = TryGetString(vars, "status");
            var search = TryGetString(vars, "search");
            bool? overdueOnly = vars.TryGetValue("overdueOnly", out var ov) && (ov.ValueKind == JsonValueKind.True || ov.ValueKind == JsonValueKind.False)
                ? ov.GetBoolean()
                : null;
            data["invoices"] = await sender.SendQueryAsync<GetInvoicesQuery, IReadOnlyList<B2BInvoiceDto>>(
                new GetInvoicesQuery(status, overdueOnly, search), ct);
        }

        if (ContainsField(queryText, "invoiceById"))
        {
            var idStr = TryGetString(vars, "id") ?? TryGetString(vars, "invoiceId");
            data["invoiceById"] = Guid.TryParse(idStr, out var iid)
                ? await sender.SendQueryAsync<GetInvoiceByIdQuery, B2BInvoiceDto?>(new GetInvoiceByIdQuery(iid), ct)
                : null;
        }

        if (ContainsField(queryText, "creditNotes"))
        {
            var invStr = TryGetString(vars, "invoiceId");
            Guid? invId = Guid.TryParse(invStr, out var parsed) ? parsed : null;
            data["creditNotes"] = await sender.SendQueryAsync<GetCreditNotesQuery, IReadOnlyList<CreditNoteDto>>(
                new GetCreditNotesQuery(invId), ct);
        }

        if (ContainsField(queryText, "invoicingSummary"))
        {
            data["invoicingSummary"] = await sender.SendQueryAsync<GetInvoicingSummaryQuery, InvoicingSummaryDto>(
                new GetInvoicingSummaryQuery(), ct);
        }

        if (data.Count == 0)
        {
            return new InvoicingGraphQLResponse(null, [new InvoicingGraphQLError("Unknown Invoicing GraphQL query field.")]);
        }

        return new InvoicingGraphQLResponse(data);
    }

    private async Task<InvoicingGraphQLResponse> ExecuteMutationAsync(
        string mutationText,
        Dictionary<string, JsonElement> vars,
        CancellationToken ct)
    {
        var data = new Dictionary<string, object?>();

        if (ContainsField(mutationText, "recordInvoicePayment"))
        {
            EnsureWriteRole("recordInvoicePayment");
            var invId = RequireGuid(vars, "invoiceId", "recordInvoicePayment");
            var amountTtc = TryGetDecimal(vars, "amountTtc");
            var method = TryGetString(vars, "paymentMethod") ?? "BankTransfer";
            var reference = TryGetString(vars, "reference");
            data["recordInvoicePayment"] = await sender.SendCommandAsync<RecordInvoicePaymentCommand, B2BInvoiceDto>(
                new RecordInvoicePaymentCommand(invId, amountTtc, method, reference), ct);
        }

        if (ContainsField(mutationText, "markInvoicePaid"))
        {
            EnsureWriteRole("markInvoicePaid");
            var invId = RequireGuid(vars, "invoiceId", "markInvoicePaid");
            var method = TryGetString(vars, "paymentMethod") ?? "BankTransfer";
            var reference = TryGetString(vars, "reference");
            data["markInvoicePaid"] = await sender.SendCommandAsync<MarkInvoicePaidCommand, B2BInvoiceDto?>(
                new MarkInvoicePaidCommand(invId, method, reference), ct);
        }

        if (ContainsField(mutationText, "issueCreditNote"))
        {
            EnsureWriteRole("issueCreditNote");
            var invId = RequireGuid(vars, "invoiceId", "issueCreditNote");
            var amountHt = TryGetDecimal(vars, "amountHt");
            var reason = TryGetString(vars, "reason") ?? string.Empty;
            data["issueCreditNote"] = await sender.SendCommandAsync<IssueCreditNoteCommand, CreditNoteDto>(
                new IssueCreditNoteCommand(invId, amountHt, reason), ct);
        }

        if (data.Count == 0)
        {
            return new InvoicingGraphQLResponse(null, [new InvoicingGraphQLError("Unknown Invoicing GraphQL mutation field.")]);
        }

        return new InvoicingGraphQLResponse(data);
    }

    private void EnsureWriteRole(string opName)
    {
        if (!_tenantContext.IsAuthenticated)
        {
            return;
        }

        if (!_tenantContext.IsInRole(B2BRoles.SuperAdmin, B2BRoles.GroupAdmin, B2BRoles.Admin))
        {
            throw new UnauthorizedAccessException(
                $"FORBIDDEN: Role '{_tenantContext.Role ?? "Unknown"}' is not permitted to execute '{opName}'.");
        }
    }

    private static bool ContainsField(string query, string fieldName) =>
        Regex.IsMatch(query, $@"\b{Regex.Escape(fieldName)}\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string? TryGetString(Dictionary<string, JsonElement> vars, string key) =>
        vars.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static decimal TryGetDecimal(Dictionary<string, JsonElement> vars, string key) =>
        vars.TryGetValue(key, out var el) && el.TryGetDecimal(out var val) ? val : 0m;

    private static Guid RequireGuid(Dictionary<string, JsonElement> vars, string key, string op)
    {
        var raw = TryGetString(vars, key);
        if (!Guid.TryParse(raw, out var id))
        {
            throw new ArgumentException($"Valid {key} variable is required for {op}.");
        }
        return id;
    }
}

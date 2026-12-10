namespace B2B.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using B2B.BuildingBlocks.Security;
using Invoicing.Service;
using Invoicing.Service.GraphQL;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Ordering.Service;

public class InvoicingV1Tests
{
    [Fact]
    public async Task Invoice_PartialAndFullPayments_Should_TrackBalances_RejectOverpayment_And_SyncToOrdering()
    {
        await using var factory = CreateDevFactory();
        using var admin = factory.CreateClient();
        await admin.AuthenticateAsDefaultAdminAsync();

        // 1. Place confirmed order -> automatically issues EF Core Invoice with line snapshots
        var orderRes = await admin.PostAsJsonAsync("/api/ordering/orders", new CreatePurchaseOrderCommand(
            BuyerCompanyName: "Lyon Finance Test SAS",
            BuyerVatNumber: "FR44556677889",
            PaymentTermsDays: 30,
            ShippingDestination: "10 Rue Bellecour, 69002 Lyon",
            Items: [new OrderLineRequest("FW-EDGE-40G", 2)],
            AutoConfirm: true));
        Assert.Equal(HttpStatusCode.Created, orderRes.StatusCode);
        var order = await orderRes.Content.ReadFromJsonAsync<PurchaseOrderDto>();
        Assert.NotNull(order);

        var invoices = await admin.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices");
        var invoice = Assert.Single(invoices!, i => i.OrderId == order.Id);
        Assert.Equal("Issued", invoice.Status);
        Assert.Equal(invoice.TotalTtc, invoice.BalanceDueTtc);
        Assert.NotNull(invoice.Lines);
        Assert.Single(invoice.Lines);
        Assert.Equal("FW-EDGE-40G", invoice.Lines[0].Sku);

        // 2. Record partial payment (50% TTC) -> PartiallyPaid + synced to Ordering.Service
        var firstInstallmentTtc = Math.Round(invoice.TotalTtc / 2m, 2);
        var partialPayRes = await admin.PostAsJsonAsync(
            $"/api/invoicing/invoices/{invoice.Id}/payments",
            new RecordInvoicePaymentCommand(invoice.Id, firstInstallmentTtc, "BankTransfer", "WIRE-PART-1"));
        Assert.Equal(HttpStatusCode.OK, partialPayRes.StatusCode);
        var partiallyPaid = await partialPayRes.Content.ReadFromJsonAsync<B2BInvoiceDto>();
        Assert.NotNull(partiallyPaid);
        Assert.Equal("PartiallyPaid", partiallyPaid.Status);
        Assert.Equal(firstInstallmentTtc, partiallyPaid.PaidAmountTtc);
        Assert.Equal(Math.Round(invoice.TotalTtc - firstInstallmentTtc, 2), partiallyPaid.BalanceDueTtc);
        Assert.Single(partiallyPaid.Payments!);
        Assert.Equal("admin@b-lightful.io", partiallyPaid.Payments![0].RecordedByEmail);

        // Verify Ordering.Service synchronized payment status -> order can no longer be cancelled without a credit note!
        var syncedOrder = await admin.GetFromJsonAsync<PurchaseOrderDto>($"/api/ordering/orders/{order.Id}");
        Assert.Equal("PartiallyPaid", syncedOrder?.PaymentStatus);
        Assert.True(syncedOrder!.PaidAmountHt > 0m);

        var cancelPaidOrderRes = await admin.DeleteAsync($"/api/ordering/orders/{order.Id}");
        Assert.Equal(HttpStatusCode.Conflict, cancelPaidOrderRes.StatusCode);
        Assert.Contains("ORDER_PARTIALLY_PAID", await cancelPaidOrderRes.Content.ReadAsStringAsync());

        // 3. Overpayment is rejected with 409 Conflict
        var overpayRes = await admin.PostAsJsonAsync(
            $"/api/invoicing/invoices/{invoice.Id}/payments",
            new RecordInvoicePaymentCommand(invoice.Id, partiallyPaid.BalanceDueTtc + 50m, "SepaDirectDebit", "WIRE-OVER"));
        Assert.Equal(HttpStatusCode.Conflict, overpayRes.StatusCode);
        Assert.Contains("PAYMENT_EXCEEDS_BALANCE", await overpayRes.Content.ReadAsStringAsync());

        // 4. Record remaining balance -> invoice becomes Paid and order becomes Paid
        var finalPayRes = await admin.PostAsJsonAsync(
            $"/api/invoicing/invoices/{invoice.Id}/payments",
            new RecordInvoicePaymentCommand(invoice.Id, partiallyPaid.BalanceDueTtc, "SepaDirectDebit", "WIRE-PART-2"));
        Assert.Equal(HttpStatusCode.OK, finalPayRes.StatusCode);
        var fullyPaid = await finalPayRes.Content.ReadFromJsonAsync<B2BInvoiceDto>();
        Assert.Equal("Paid", fullyPaid?.Status);
        Assert.Equal(0m, fullyPaid?.BalanceDueTtc);
        Assert.NotNull(fullyPaid?.PaidAtUtc);
        Assert.Equal(2, fullyPaid?.Payments?.Count);

        var fullyPaidOrder = await admin.GetFromJsonAsync<PurchaseOrderDto>($"/api/ordering/orders/{order.Id}");
        Assert.Equal("Paid", fullyPaidOrder?.PaymentStatus);

        // 5. Additional payment on already settled invoice is rejected
        var extraPayRes = await admin.PostAsJsonAsync(
            $"/api/invoicing/invoices/{invoice.Id}/payments",
            new RecordInvoicePaymentCommand(invoice.Id, 10m));
        Assert.Equal(HttpStatusCode.Conflict, extraPayRes.StatusCode);
        Assert.Contains("INVOICE_ALREADY_SETTLED", await extraPayRes.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OrderAndLineCancellation_Should_AutomaticallyIssuePartialAndFullCreditNotes()
    {
        await using var factory = CreateDevFactory();
        using var admin = factory.CreateClient();
        await admin.AuthenticateAsDefaultAdminAsync();

        // 1. Create confirmed 2-line order
        var orderRes = await admin.PostAsJsonAsync("/api/ordering/orders", new CreatePurchaseOrderCommand(
            BuyerCompanyName: "Marseille CreditNote Corp",
            BuyerVatNumber: "FR11223344556",
            PaymentTermsDays: 30,
            ShippingDestination: "Marseille Port",
            Items:
            [
                new OrderLineRequest("SRV-RACK-42U", 1),
                new OrderLineRequest("SW-FIBER-100G", 1)
            ],
            AutoConfirm: true));
        Assert.Equal(HttpStatusCode.Created, orderRes.StatusCode);
        var order = await orderRes.Content.ReadFromJsonAsync<PurchaseOrderDto>();
        Assert.NotNull(order);

        var invoices = await admin.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices");
        var invoice = Assert.Single(invoices!, i => i.OrderId == order.Id);
        var originalTtc = invoice.TotalTtc;

        // 2. Cancel 1 order line -> automatic partial Credit Note issued for that exact line
        var lineToCancel = order.Lines.First(l => l.Sku == "SRV-RACK-42U");
        var cancelLineRes = await admin.DeleteAsync($"/api/ordering/orders/{order.Id}/lines/{lineToCancel.Id}?reason=Line%20removed");
        Assert.Equal(HttpStatusCode.OK, cancelLineRes.StatusCode);

        var afterLineCancel = await admin.GetFromJsonAsync<B2BInvoiceDto>($"/api/invoicing/invoices/{invoice.Id}");
        Assert.NotNull(afterLineCancel);
        Assert.Single(afterLineCancel.CreditNotes!);
        Assert.Equal(lineToCancel.Id, afterLineCancel.CreditNotes![0].OrderLineId);
        Assert.Equal(lineToCancel.LineTotalHt, afterLineCancel.CreditNotes[0].SubtotalHt);
        Assert.Equal(Math.Round(originalTtc - afterLineCancel.CreditNotes[0].TotalTtc, 2), afterLineCancel.BalanceDueTtc);

        // 3. Cancel remaining order -> automatic Credit Note zeroes out remaining balance & sets invoice status Cancelled
        var cancelOrderRes = await admin.DeleteAsync($"/api/ordering/orders/{order.Id}?reason=Full%20cancel");
        Assert.Equal(HttpStatusCode.OK, cancelOrderRes.StatusCode);

        var afterFullCancel = await admin.GetFromJsonAsync<B2BInvoiceDto>($"/api/invoicing/invoices/{invoice.Id}");
        Assert.NotNull(afterFullCancel);
        Assert.Equal(2, afterFullCancel.CreditNotes!.Count);
        Assert.Equal(originalTtc, afterFullCancel.CreditedAmountTtc);
        Assert.Equal(0m, afterFullCancel.BalanceDueTtc);
        Assert.Equal("Cancelled", afterFullCancel.Status);
    }

    [Fact]
    public async Task ManualCreditNotes_OverdueRefresh_Summary_PdfAndHtmlExport_And_GraphQLSubgraph_Should_Work()
    {
        await using var factory = CreateDevFactory();
        using var admin = factory.CreateClient();
        await admin.AuthenticateAsDefaultAdminAsync();

        var invoices = await admin.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices");
        Assert.NotEmpty(invoices!);
        var target = invoices![0];

        // 1. Issue manual goodwill credit note
        var cnRes = await admin.PostAsJsonAsync(
            $"/api/invoicing/invoices/{target.Id}/credit-notes",
            new IssueCreditNoteCommand(target.Id, 250m, "Commercial SLA discount"));
        Assert.Equal(HttpStatusCode.Created, cnRes.StatusCode);
        var creditNote = await cnRes.Content.ReadFromJsonAsync<CreditNoteDto>();
        Assert.NotNull(creditNote);
        Assert.StartsWith("CN-2026-", creditNote.CreditNoteNumber);
        Assert.Equal(300m, creditNote.TotalTtc); // 250 HT + 20% VAT

        // Exceeding remaining creditable amount returns 409 Conflict
        var excessCnRes = await admin.PostAsJsonAsync(
            $"/api/invoicing/invoices/{target.Id}/credit-notes",
            new IssueCreditNoteCommand(target.Id, target.SubtotalHt + 500m, "Excess credit"));
        Assert.Equal(HttpStatusCode.Conflict, excessCnRes.StatusCode);
        Assert.Contains("CREDIT_NOTE_EXCEEDS_INVOICE", await excessCnRes.Content.ReadAsStringAsync());

        // 2. Refresh overdue invoices as of 90 days in the future -> marks unpaid invoices Overdue
        var futureDate = Uri.EscapeDataString(DateTime.UtcNow.AddDays(90).ToString("O"));
        var overdueRes = await admin.PostAsync($"/api/invoicing/invoices/refresh-overdue?asOfUtc={futureDate}", null);
        Assert.Equal(HttpStatusCode.OK, overdueRes.StatusCode);
        var overdueResult = await overdueRes.Content.ReadFromJsonAsync<OverdueRefreshResultDto>();
        Assert.NotNull(overdueResult);
        Assert.True(overdueResult.MarkedOverdueCount >= 1);

        var overdueList = await admin.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices?overdueOnly=true");
        Assert.NotEmpty(overdueList!);

        // 3. Summary endpoint returns aggregated KPIs
        var summary = await admin.GetFromJsonAsync<InvoicingSummaryDto>("/api/invoicing/summary");
        Assert.NotNull(summary);
        Assert.Equal(TenantDefaults.DefaultTenantId, summary.TenantId);
        Assert.True(summary.TotalInvoices >= 2);
        Assert.True(summary.TotalCreditNotes >= 1);
        Assert.True(summary.TotalCreditedTtc >= 300m);

        // 4. Pluggable Country Compliance Profiles & Document Export (PDF attachment & HTML)
        var profiles = await admin.GetFromJsonAsync<List<InvoiceComplianceProfileDto>>("/api/invoicing/compliance-profiles");
        Assert.NotNull(profiles);
        Assert.Contains(profiles, p => p.CountryCode == "FR");
        Assert.Contains(profiles, p => p.CountryCode == "EU");
        Assert.Contains(profiles, p => p.CountryCode == "US");

        var pdfRes = await admin.GetAsync($"/api/invoicing/invoices/{target.Id}/document?format=pdf&country=FR");
        Assert.Equal(HttpStatusCode.OK, pdfRes.StatusCode);
        Assert.Equal("application/pdf", pdfRes.Content.Headers.ContentType?.MediaType);
        Assert.Contains($"{target.InvoiceNumber}-FR.pdf", pdfRes.Content.Headers.ContentDisposition?.FileName ?? string.Empty);
        var pdfBytes = await pdfRes.Content.ReadAsByteArrayAsync();
        var pdfText = Encoding.ASCII.GetString(pdfBytes);
        Assert.StartsWith("%PDF-1.4", pdfText);
        Assert.Contains(target.InvoiceNumber, pdfText);
        Assert.Contains("40.00 EUR", pdfText); // French B2B Art. D441-5 mandatory footer
        Assert.Contains("%%EOF", pdfText);

        var euPdfRes = await admin.GetAsync($"/api/invoicing/invoices/{target.Id}/document?format=pdf&country=EU");
        Assert.Equal(HttpStatusCode.OK, euPdfRes.StatusCode);
        var euPdfText = Encoding.ASCII.GetString(await euPdfRes.Content.ReadAsByteArrayAsync());
        Assert.Contains("Reverse Charge", euPdfText);

        var htmlRes = await admin.GetAsync($"/api/invoicing/invoices/{target.Id}/document?format=html&country=US");
        Assert.Equal(HttpStatusCode.OK, htmlRes.StatusCode);
        var htmlText = await htmlRes.Content.ReadAsStringAsync();
        Assert.Contains(target.InvoiceNumber, htmlText);
        Assert.Contains(target.BuyerCompanyName, htmlText);
        Assert.Contains("ACH/wire", htmlText);

        var badFormatRes = await admin.GetAsync($"/api/invoicing/invoices/{target.Id}/document?format=docx");
        Assert.Equal(HttpStatusCode.BadRequest, badFormatRes.StatusCode);

        var badCountryRes = await admin.GetAsync($"/api/invoicing/invoices/{target.Id}/document?format=pdf&country=ZZ");
        Assert.Equal(HttpStatusCode.BadRequest, badCountryRes.StatusCode);
        Assert.Contains("UNSUPPORTED_COUNTRY_PROFILE", await badCountryRes.Content.ReadAsStringAsync());

        // 5. Invoicing GraphQL Subgraph (/api/invoicing/graphql)
        var gqlRes = await admin.PostAsJsonAsync("/api/invoicing/graphql", new InvoicingGraphQLRequest(
            Query: "query { invoices { id invoiceNumber status balanceDueTtc } creditNotes { creditNoteNumber totalTtc } invoicingSummary { totalInvoices totalCreditedTtc } }"));
        Assert.Equal(HttpStatusCode.OK, gqlRes.StatusCode);
        var gql = await gqlRes.Content.ReadFromJsonAsync<InvoicingGraphQLResponse>();
        Assert.Null(gql?.Errors);
        Assert.True(gql?.Data?.ContainsKey("invoices"));
        Assert.True(gql?.Data?.ContainsKey("creditNotes"));
        Assert.True(gql?.Data?.ContainsKey("invoicingSummary"));
    }

    [Fact]
    public async Task Invoicing_MultiTenantIsolation_And_RBAC_Should_EnforceForbiddenOnCrossTenantAndUnauthorizedRoles()
    {
        await using var factory = CreateDevFactory();

        using var defaultAdmin = factory.CreateClient();
        await defaultAdmin.AuthenticateAsDefaultAdminAsync();

        using var acmeAdmin = factory.CreateClient();
        await acmeAdmin.AuthenticateAsAcmeAdminAsync();

        // Create an order & invoice inside Acme tenant
        var acmeOrderRes = await acmeAdmin.PostAsJsonAsync("/api/ordering/orders", new CreatePurchaseOrderCommand(
            BuyerCompanyName: "Acme Heavy Robotics GmbH",
            BuyerVatNumber: "DE901234567",
            PaymentTermsDays: 30,
            ShippingDestination: "Munich",
            Items: [new OrderLineRequest("ACME-ROBOT-ARM-X1", 1)],
            AutoConfirm: true));
        Assert.Equal(HttpStatusCode.Created, acmeOrderRes.StatusCode);
        var acmeOrder = await acmeOrderRes.Content.ReadFromJsonAsync<PurchaseOrderDto>();
        var acmeInvoices = await acmeAdmin.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices");
        var acmeInvoice = Assert.Single(acmeInvoices!, i => i.OrderId == acmeOrder!.Id);

        // 1. Default Admin cannot read, export, pay, or credit Acme's invoice -> 403 Forbidden
        Assert.Equal(HttpStatusCode.Forbidden, (await defaultAdmin.GetAsync($"/api/invoicing/invoices/{acmeInvoice.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await defaultAdmin.GetAsync($"/api/invoicing/invoices/{acmeInvoice.Id}/document?format=pdf")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await defaultAdmin.PostAsJsonAsync(
            $"/api/invoicing/invoices/{acmeInvoice.Id}/payments",
            new RecordInvoicePaymentCommand(acmeInvoice.Id, 100m))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await defaultAdmin.PostAsJsonAsync(
            $"/api/invoicing/invoices/{acmeInvoice.Id}/credit-notes",
            new IssueCreditNoteCommand(acmeInvoice.Id, 100m, "Cross-tenant tamper"))).StatusCode);

        // 2. Customer role can read & export PDF in own tenant, but cannot record payments or issue credit notes
        var defaultInvoices = await defaultAdmin.GetFromJsonAsync<List<B2BInvoiceDto>>("/api/invoicing/invoices");
        var defaultInvoice = defaultInvoices![0];

        using var customer = factory.CreateClient();
        await customer.AuthenticateAsCustomerAsync();
        Assert.Equal(HttpStatusCode.OK, (await customer.GetAsync($"/api/invoicing/invoices/{defaultInvoice.Id}/document?format=pdf")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.PostAsJsonAsync(
            $"/api/invoicing/invoices/{defaultInvoice.Id}/payments",
            new RecordInvoicePaymentCommand(defaultInvoice.Id, 50m))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.PostAsJsonAsync(
            $"/api/invoicing/invoices/{defaultInvoice.Id}/credit-notes",
            new IssueCreditNoteCommand(defaultInvoice.Id, 50m, "Customer attempt"))).StatusCode);

        // 3. Supplier role is forbidden from Invoicing endpoints
        using var supplier = factory.CreateClient();
        await supplier.AuthenticateAsSupplierAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await supplier.GetAsync("/api/invoicing/summary")).StatusCode);

        // 4. SuperAdmin can inspect Acme's invoicing summary & export Acme's PDF via ?tenantId=
        using var superAdmin = factory.CreateClient();
        await superAdmin.AuthenticateAsSuperAdminAsync();
        var acmeSummary = await superAdmin.GetFromJsonAsync<InvoicingSummaryDto>(
            $"/api/invoicing/summary?tenantId={TenantDefaults.SecondaryDemoTenantId}");
        Assert.Equal(TenantDefaults.SecondaryDemoTenantId, acmeSummary?.TenantId);
        Assert.True(acmeSummary!.TotalInvoices >= 1);

        var superPdfRes = await superAdmin.GetAsync(
            $"/api/invoicing/invoices/{acmeInvoice.Id}/document?format=pdf&tenantId={TenantDefaults.SecondaryDemoTenantId}");
        Assert.Equal(HttpStatusCode.OK, superPdfRes.StatusCode);
    }

    private static WebApplicationFactory<Program> CreateDevFactory() =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
}

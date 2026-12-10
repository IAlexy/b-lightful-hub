namespace Invoicing.Service.Services;

using System.Globalization;
using System.Net;
using System.Text;

/// <summary>
/// Pluggable country/jurisdiction invoice compliance profile.
/// Allows plugging in full e-invoicing standards (e.g. Factur-X, XRechnung, FatturaPA, Peppol UBL)
/// per country without changing the core Invoicing service or REST/GraphQL contracts.
/// </summary>
public static class InvoiceComplianceProfileRegistry
{
    private static readonly Dictionary<string, InvoiceComplianceProfileDto> Profiles =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["FR"] = new InvoiceComplianceProfileDto(
                CountryCode: "FR",
                DisplayName: "France B2B (Factur-X ready layout)",
                StandardReference: "Code de commerce Art. L441-9 / Factur-X profile placeholder",
                TaxLabel: "TVA",
                LegalFooterNotice: "Penalites de retard: 3x taux d'interet legal. Indemnite forfaitaire de recouvrement: 40.00 EUR (Art. D441-5)."),
            ["EU"] = new InvoiceComplianceProfileDto(
                CountryCode: "EU",
                DisplayName: "EU Intra-Community B2B (Peppol BIS ready layout)",
                StandardReference: "EU VAT Directive 2006/112/EC / Peppol BIS 3.0 placeholder",
                TaxLabel: "VAT",
                LegalFooterNotice: "Intra-EU B2B supply subject to applicable VAT or Reverse Charge mechanism where valid EU VAT ID applies."),
            ["US"] = new InvoiceComplianceProfileDto(
                CountryCode: "US",
                DisplayName: "United States Commercial B2B Invoice",
                StandardReference: "US Commercial Invoice / Net Terms",
                TaxLabel: "Tax",
                LegalFooterNotice: "Payment due in full by the specified Net due date. Reference invoice number on ACH/wire remittance.")
        };

    public static IReadOnlyList<InvoiceComplianceProfileDto> GetAll() =>
        Profiles.Values.OrderBy(p => p.CountryCode, StringComparer.OrdinalIgnoreCase).ToList();

    public static InvoiceComplianceProfileDto Resolve(string? countryCode)
    {
        var key = string.IsNullOrWhiteSpace(countryCode) ? "FR" : countryCode.Trim().ToUpperInvariant();
        if (!Profiles.TryGetValue(key, out var profile))
        {
            throw new InvoicingDomainException(
                "UNSUPPORTED_COUNTRY_PROFILE",
                $"Unsupported invoice country compliance profile '{countryCode}'. Supported profiles: {string.Join(", ", Profiles.Keys)}.");
        }

        return profile;
    }
}

/// <summary>
/// Dependency-free B2B Invoice document exporter supporting printable HTML and valid PDF 1.4 binary generation
/// formatted with a pluggable country compliance profile (<see cref="InvoiceComplianceProfileRegistry"/>).
/// </summary>
public static class InvoiceDocumentExporter
{
    public static InvoiceDocumentResult Export(B2BInvoiceDto invoice, string? format, string? countryCode = "FR")
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var normalized = string.IsNullOrWhiteSpace(format) ? "pdf" : format.Trim().ToLowerInvariant();
        var profile = InvoiceComplianceProfileRegistry.Resolve(countryCode);

        if (normalized == "html")
        {
            var html = BuildHtml(invoice, profile);
            return new InvoiceDocumentResult(
                FileName: $"{invoice.InvoiceNumber}-{profile.CountryCode}.html",
                ContentType: "text/html; charset=utf-8",
                Content: Encoding.UTF8.GetBytes(html),
                CountryCode: profile.CountryCode);
        }

        if (normalized != "pdf")
        {
            throw new InvoicingDomainException(
                "UNSUPPORTED_EXPORT_FORMAT",
                $"Unsupported invoice export format '{format}'. Supported formats: pdf, html.");
        }

        var pdfBytes = BuildMinimalPdf(invoice, profile);
        return new InvoiceDocumentResult(
            FileName: $"{invoice.InvoiceNumber}-{profile.CountryCode}.pdf",
            ContentType: "application/pdf",
            Content: pdfBytes,
            CountryCode: profile.CountryCode);
    }

    private static string BuildHtml(B2BInvoiceDto invoice, InvoiceComplianceProfileDto profile)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"UTF-8\" />");
        sb.AppendLine($"<title>Invoice {WebUtility.HtmlEncode(invoice.InvoiceNumber)} ({WebUtility.HtmlEncode(profile.CountryCode)})</title>");
        sb.AppendLine("<style>body{font-family:Arial,sans-serif;max-width:820px;margin:32px auto;color:#111827}table{width:100%;border-collapse:collapse;margin-top:16px}th,td{border-bottom:1px solid #e5e7eb;padding:8px;text-align:left}.totals{margin-top:20px;text-align:right}.legal{margin-top:28px;padding-top:12px;border-top:1px solid #d1d5db;font-size:12px;color:#4b5563}</style>");
        sb.AppendLine("</head><body>");
        sb.AppendLine($"<h1>B-Lightful Hub — B2B Invoice {WebUtility.HtmlEncode(invoice.InvoiceNumber)}</h1>");
        sb.AppendLine($"<p><strong>Compliance Profile:</strong> {WebUtility.HtmlEncode(profile.DisplayName)} ({WebUtility.HtmlEncode(profile.CountryCode)})</p>");
        sb.AppendLine($"<p><strong>Purchase Order:</strong> {WebUtility.HtmlEncode(invoice.OrderNumber)} | <strong>Status:</strong> {WebUtility.HtmlEncode(invoice.Status)}</p>");
        sb.AppendLine($"<p><strong>Buyer:</strong> {WebUtility.HtmlEncode(invoice.BuyerCompanyName)} ({WebUtility.HtmlEncode(profile.TaxLabel)} ID: {WebUtility.HtmlEncode(invoice.BuyerVatNumber)})</p>");
        sb.AppendLine($"<p><strong>Issued:</strong> {invoice.IssuedAtUtc:yyyy-MM-dd} | <strong>Due Date:</strong> {invoice.DueDateUtc:yyyy-MM-dd}</p>");

        if (invoice.Lines is { Count: > 0 })
        {
            sb.AppendLine("<table><thead><tr><th>SKU</th><th>Product</th><th>Qty</th><th>Unit HT</th><th>Line HT</th></tr></thead><tbody>");
            foreach (var line in invoice.Lines)
            {
                sb.AppendLine(
                    $"<tr><td>{WebUtility.HtmlEncode(line.Sku)}</td><td>{WebUtility.HtmlEncode(line.ProductName)}</td>" +
                    $"<td>{line.Quantity}</td><td>{FormatEur(line.UnitPriceHt)}</td><td>{FormatEur(line.LineTotalHt)}</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        sb.AppendLine("<div class=\"totals\">");
        sb.AppendLine($"<p>Subtotal HT: <strong>{FormatEur(invoice.SubtotalHt)}</strong></p>");
        sb.AppendLine($"<p>{WebUtility.HtmlEncode(profile.TaxLabel)} ({invoice.VatRatePercent.ToString("0.##", CultureInfo.InvariantCulture)}%): <strong>{FormatEur(invoice.VatAmount)}</strong></p>");
        sb.AppendLine($"<p>Total TTC: <strong>{FormatEur(invoice.TotalTtc)}</strong></p>");
        sb.AppendLine($"<p>Paid TTC: <strong>{FormatEur(invoice.PaidAmountTtc)}</strong> | Credited TTC: <strong>{FormatEur(invoice.CreditedAmountTtc)}</strong></p>");
        sb.AppendLine($"<p>Balance Due TTC: <strong>{FormatEur(invoice.BalanceDueTtc)}</strong></p>");
        sb.AppendLine("</div>");
        sb.AppendLine($"<div class=\"legal\"><strong>{WebUtility.HtmlEncode(profile.StandardReference)}</strong><br />{WebUtility.HtmlEncode(profile.LegalFooterNotice)}</div>");
        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    private static byte[] BuildMinimalPdf(B2BInvoiceDto invoice, InvoiceComplianceProfileDto profile)
    {
        var textLines = new List<string>
        {
            $"B-LIGHTFUL HUB - B2B INVOICE {invoice.InvoiceNumber} [{profile.CountryCode}]",
            $"Profile: {profile.DisplayName}",
            $"Order: {invoice.OrderNumber}   Status: {invoice.Status}",
            $"Buyer: {invoice.BuyerCompanyName} ({profile.TaxLabel} ID: {invoice.BuyerVatNumber})",
            $"Issued: {invoice.IssuedAtUtc:yyyy-MM-dd}   Due Date: {invoice.DueDateUtc:yyyy-MM-dd}",
            "------------------------------------------------------------------------"
        };

        if (invoice.Lines is { Count: > 0 })
        {
            textLines.Add("LINE ITEMS:");
            foreach (var line in invoice.Lines)
            {
                textLines.Add($"  {line.Sku} | {line.ProductName} | Qty {line.Quantity} x {FormatEur(line.UnitPriceHt)} = {FormatEur(line.LineTotalHt)}");
            }
            textLines.Add("------------------------------------------------------------------------");
        }

        textLines.Add($"Subtotal HT:      {FormatEur(invoice.SubtotalHt)}");
        textLines.Add($"{profile.TaxLabel} ({invoice.VatRatePercent.ToString("0.##", CultureInfo.InvariantCulture)}%):       {FormatEur(invoice.VatAmount)}");
        textLines.Add($"Total TTC:        {FormatEur(invoice.TotalTtc)}");
        textLines.Add($"Paid TTC:         {FormatEur(invoice.PaidAmountTtc)}");
        textLines.Add($"Credited TTC:     {FormatEur(invoice.CreditedAmountTtc)}");
        textLines.Add($"Balance Due TTC:  {FormatEur(invoice.BalanceDueTtc)}");

        if (invoice.CreditNotes is { Count: > 0 })
        {
            textLines.Add("CREDIT NOTES:");
            foreach (var cn in invoice.CreditNotes)
            {
                textLines.Add($"  {cn.CreditNoteNumber}: -{FormatEur(cn.TotalTtc)} ({cn.Reason})");
            }
        }

        textLines.Add("------------------------------------------------------------------------");
        textLines.Add($"Standard: {profile.StandardReference}");
        textLines.Add(profile.LegalFooterNotice);

        var contentStream = new StringBuilder();
        contentStream.AppendLine("BT");
        contentStream.AppendLine("/F1 10 Tf");
        var y = 785;
        foreach (var rawLine in textLines)
        {
            var escaped = EscapePdfText(rawLine);
            contentStream.AppendLine($"1 0 0 1 40 {y} Tm ({escaped}) Tj");
            y -= 15;
            if (y < 42)
            {
                break;
            }
        }
        contentStream.AppendLine("ET");

        var streamContent = contentStream.ToString();
        var streamBytesLength = Encoding.ASCII.GetByteCount(streamContent);

        var objects = new[]
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>\nendobj\n",
            "4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n",
            $"5 0 obj\n<< /Length {streamBytesLength} >>\nstream\n{streamContent}endstream\nendobj\n"
        };

        var pdf = new StringBuilder();
        pdf.Append("%PDF-1.4\n");

        var offsets = new List<int> { 0 };
        foreach (var obj in objects)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append(obj);
        }

        var xrefStart = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append($"xref\n0 {objects.Length + 1}\n");
        pdf.Append("0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++)
        {
            pdf.Append($"{offsets[i]:D10} 00000 n \n");
        }

        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xrefStart}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private static string FormatEur(decimal amount) =>
        $"{amount.ToString("0.00", CultureInfo.InvariantCulture)} EUR";

    private static string EscapePdfText(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            var safeChar = ch is >= ' ' and <= '~' ? ch : '?';
            if (safeChar is '(' or ')' or '\\')
            {
                sb.Append('\\');
            }
            sb.Append(safeChar);
        }
        return sb.ToString();
    }
}

namespace Invoicing.Service;

using B2B.BuildingBlocks.Cqrs;
using B2B.BuildingBlocks.Mapping;
using B2B.BuildingBlocks.Messaging;
using B2B.BuildingBlocks.Security;
using Invoicing.Service.GraphQL;
using Invoicing.Service.Handlers;
using Invoicing.Service.Persistence;
using Invoicing.Service.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

public sealed class InvoiceToDtoProfile : IMapProfile<B2BInvoice, B2BInvoiceDto>
{
    public B2BInvoiceDto Map(B2BInvoice source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var paidTtc = source.Status == B2BInvoiceStatus.Paid ? source.TotalTtc : 0m;
        var balanceDue = Math.Max(0m, source.TotalTtc - paidTtc);
        return new B2BInvoiceDto(
            source.Id,
            source.InvoiceNumber,
            source.OrderId,
            source.OrderNumber,
            source.BuyerCompanyName,
            source.BuyerVatNumber,
            source.SubtotalHt,
            source.VatRatePercent,
            source.VatAmount,
            source.TotalTtc,
            source.Status.ToString(),
            source.IssuedAtUtc,
            source.DueDateUtc,
            source.PaidAtUtc,
            source.TenantId,
            PaidAmountTtc: paidTtc,
            CreditedAmountTtc: 0m,
            BalanceDueTtc: balanceDue,
            IsOverdue: balanceDue > 0m && source.DueDateUtc < DateTime.UtcNow);
    }
}

public static class InvoicingServiceRegistration
{
    public static IServiceCollection AddInvoicingMicroservice(
        this IServiceCollection services,
        string? sqliteConnectionString = null)
    {
        services.TryAddSingleton<ITenantContext, AsyncLocalTenantContext>();
        services.AddSingleton<InvoicingSequenceGenerator>();
        services.AddSingleton<IMapProfile<B2BInvoice, B2BInvoiceDto>, InvoiceToDtoProfile>();

        // Register EF Core InvoicingDbContext backed by SQLite relational engine (4 tables)
        var connString = string.IsNullOrWhiteSpace(sqliteConnectionString)
            ? $"DataSource=invoicing_{Guid.NewGuid():N};Mode=Memory;Cache=Shared"
            : sqliteConnectionString;

        var keepAliveConnection = new SqliteConnection(connString);
        keepAliveConnection.Open();
        services.AddSingleton(keepAliveConnection);

        services.AddDbContext<InvoicingDbContext>(options =>
            options.UseSqlite(connString),
            contextLifetime: ServiceLifetime.Transient,
            optionsLifetime: ServiceLifetime.Singleton);

        using (var tempProvider = services.BuildServiceProvider())
        using (var db = tempProvider.GetRequiredService<InvoicingDbContext>())
        {
            db.Database.EnsureCreated();
        }

        services.AddTransient<IInvoicingService, InvoicingCrudService>();

        // Command Handlers
        services.AddTransient<ICommandHandler<IssueInvoiceCommand, B2BInvoiceDto>, IssueInvoiceCommandHandler>();
        services.AddTransient<ICommandHandler<MarkInvoicePaidCommand, B2BInvoiceDto?>, MarkInvoicePaidCommandHandler>();
        services.AddTransient<ICommandHandler<RecordInvoicePaymentCommand, B2BInvoiceDto>, RecordInvoicePaymentCommandHandler>();
        services.AddTransient<ICommandHandler<IssueCreditNoteCommand, CreditNoteDto>, IssueCreditNoteCommandHandler>();
        services.AddTransient<ICommandHandler<RefreshOverdueInvoicesCommand, OverdueRefreshResultDto>, RefreshOverdueInvoicesCommandHandler>();

        // Query Handlers
        services.AddTransient<IQueryHandler<GetInvoicesQuery, IReadOnlyList<B2BInvoiceDto>>, GetInvoicesQueryHandler>();
        services.AddTransient<IQueryHandler<GetInvoiceByIdQuery, B2BInvoiceDto?>, GetInvoiceByIdQueryHandler>();
        services.AddTransient<IQueryHandler<GetInvoiceByOrderIdQuery, B2BInvoiceDto?>, GetInvoiceByOrderIdQueryHandler>();
        services.AddTransient<IQueryHandler<GetCreditNotesQuery, IReadOnlyList<CreditNoteDto>>, GetCreditNotesQueryHandler>();
        services.AddTransient<IQueryHandler<GetInvoicingSummaryQuery, InvoicingSummaryDto>, GetInvoicingSummaryQueryHandler>();
        services.AddTransient<IQueryHandler<ExportInvoiceDocumentQuery, InvoiceDocumentResult?>, ExportInvoiceDocumentQueryHandler>();

        // Integration Event Handlers (Saga: Issue on Confirm, Full Credit Note on Cancel, Partial Credit Note on Line Cancel)
        services.AddTransient<IIntegrationEventHandler<OrderConfirmedIntegrationEvent>, OrderConfirmedInvoiceHandler>();
        services.AddTransient<IIntegrationEventHandler<OrderCancelledIntegrationEvent>, OrderCancelledInvoiceHandler>();
        services.AddTransient<IIntegrationEventHandler<OrderLineCancelledIntegrationEvent>, OrderLineCancelledInvoiceHandler>();

        // GraphQL Subgraph Resolver
        services.AddTransient<InvoicingGraphQLResolver>();

        return services;
    }
}

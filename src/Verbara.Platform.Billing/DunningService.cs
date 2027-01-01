using Verbara.Platform.Core;
using Verbara.Sdk.Pro.MultiTenant;
using Verbara.Sdk.Resilience;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Verbara.Platform.Billing;

public sealed partial class DunningService : BackgroundService
{
    /// <summary>
    /// Keyed-service name for the per-cycle <see cref="ResiliencePolicy"/> that wraps each
    /// dunning pass. Circuit-open skips the current cycle; the next hourly tick retries.
    /// </summary>
    public const string ResiliencePolicyKey = "worker.dunning";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DunningService> _logger;
    private readonly DunningConfig _config;
    private readonly ResiliencePolicy _policy;

    public DunningService(
        IServiceScopeFactory scopeFactory,
        ILogger<DunningService> logger,
        IOptions<DunningConfig> config,
        [FromKeyedServices(ResiliencePolicyKey)] ResiliencePolicy? policy = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _config = config.Value;
        _policy = policy ?? ResiliencePolicy.NoOp;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await _policy.ExecuteAsync(
                        ResiliencePolicyKey,
                        async innerCt =>
                        {
                            await ProcessDunningCycleAsync(innerCt);
                            return 0;
                        },
                        stoppingToken);
                }
                catch (CircuitBreakerOpenException)
                {
                    // Circuit open — skip this cycle, next hourly tick retries.
                    LogCircuitOpen(_logger);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogDunningCycleFailed(_logger, ex);
                }

                await Task.Delay(TimeSpan.FromHours(_config.CheckIntervalHours), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown — host is stopping. Don't rethrow.
        }
        catch (Exception fatalEx)
        {
            LogWorkerCrash(_logger, nameof(DunningService), fatalEx.Message, fatalEx);
            throw;
        }
    }

    internal async Task ProcessDunningCycleAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        var invoiceStore = sp.GetRequiredService<IInvoiceStore>();
        var dunningStore = sp.GetRequiredService<IDunningStore>();
        var tenantStore = sp.GetRequiredService<ITenantStore>();
        var writer = sp.GetRequiredService<ITenantDunningWriter>();
        var lifecycle = sp.GetRequiredService<ITenantLifecycleDispatcher>();
        var clock = sp.GetRequiredService<IClock>();

        var now = clock.UtcNow;

        // The tenants the sweep never touches, decided once per distinct tenant per cycle and cached for the cycle:
        // - an id under which no tenant is stored: dunning runs only for a stored tenant;
        // - a Deleted tenant (deleted-tenant-stays-deleted, design D4): Deleted is terminal, so no record, no stage
        //   change, no status write and no suspension handler;
        // - a Partner's Customer (partner-channel-pilot-fixes, design D16): the Partner bills it outside Verbara.
        var skipped = new Dictionary<string, bool>(StringComparer.Ordinal);
        async ValueTask<bool> SkipAsync(string tenantId)
        {
            if (skipped.TryGetValue(tenantId, out var cached))
                return cached;
            bool skip;
            var tenant = await tenantStore.GetAsync(tenantId, ct);
            if (tenant is null)
            {
                skip = true;
                LogUnknownTenantSkipped(_logger, tenantId);
            }
            else if (tenant.Status == TenantStatus.Deleted)
            {
                skip = true;
                LogDeletedTenantSkipped(_logger, tenantId);
            }
            else
            {
                skip = await PartnerHierarchy.IsPartnerCustomerAsync(tenantStore, tenantId, ct);
                if (skip)
                    LogPartnerCustomerSkipped(_logger, tenantId);
            }

            skipped[tenantId] = skip;
            return skip;
        }

        // Both phases: the lists, the skip and the checks here only leave out work that is not due. The writer decides
        // again on what is stored when its turn comes, and writes the record, its invoice and the tenant's status together.

        // Phase 1: Detect new overdue invoices
        var issuedInvoices = await invoiceStore.ListByStatusAsync(InvoiceStatus.Issued, ct);
        foreach (var invoice in issuedInvoices)
        {
            if (invoice.DueDate is null || invoice.DueDate >= now)
                continue;

            try
            {
                // Inside the try: the lookup fails for an invoice with two stored records, and the others still go on.
                if (await dunningStore.GetByInvoiceAsync(invoice.InvoiceId.Value, ct) is not null)
                    continue;

                if (await SkipAsync(invoice.TenantId.Value))
                    continue;

                var record = new DunningRecord
                {
                    DunningId = EntityId.New().Value,
                    TenantId = invoice.TenantId.Value,
                    InvoiceId = invoice.InvoiceId.Value,
                    CurrentStage = TenantStatus.Warning,
                    StartedAt = invoice.DueDate.Value,
                };

                var opened = await writer.OpenAsync(record, ct);
                if (opened.Outcome == DunningWriteOutcome.Applied && record.IsPaused)
                    LogOpenedPaused(_logger, record.TenantId, record.InvoiceId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogDunningCreateFailed(_logger, invoice.InvoiceId.Value, ex);
            }
        }

        // Phase 2: Escalate existing records
        var activeRecords = await dunningStore.ListActiveAsync(ct);
        foreach (var record in activeRecords)
        {
            if (record.IsPaused)
                continue;

            try
            {
                // A record of a skipped tenant stays as it is.
                if (await SkipAsync(record.TenantId))
                    continue;

                var days = (now - record.StartedAt).TotalDays;
                TenantStatus? newStage = null;
                PaymentStatus? newPayment = null;

                if (days >= _config.PendingDeletionDays && record.CurrentStage != TenantStatus.PendingDeletion)
                {
                    newStage = TenantStatus.PendingDeletion;
                    newPayment = PaymentStatus.WrittenOff;
                }
                else if (days >= _config.SuspendedDays && record.CurrentStage is TenantStatus.Warning or TenantStatus.Degraded)
                {
                    newStage = TenantStatus.Suspended;
                    newPayment = PaymentStatus.Delinquent;
                }
                else if (days >= _config.DegradedDays && record.CurrentStage == TenantStatus.Warning)
                {
                    newStage = TenantStatus.Degraded;
                }

                if (newStage is null)
                    continue;

                var moved = await writer.MoveStageAsync(
                    new TenantId(record.TenantId), record.DunningId, record.CurrentStage, newStage.Value, newPayment, now, ct);

                // Dispatch the suspension (cleans up realtime rows) through the one lifecycle dispatcher, which logs
                // each handler's failure and keeps a tenant whose id breaks the tenant-id rule out of prefix sweeps.
                // Only when this unit moved the tenant to Suspended, not for every record that reaches that stage.
                if (moved is { Outcome: DunningWriteOutcome.Applied, StatusAfter: TenantStatus.Suspended }
                    && moved.StatusBefore != TenantStatus.Suspended)
                    await lifecycle.SuspendedAsync(record.TenantId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogEscalationFailed(_logger, record.TenantId, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dunning skipped for tenant {TenantId}: no tenant is stored under this id")]
    private static partial void LogUnknownTenantSkipped(ILogger logger, string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dunning of tenant {TenantId} is paused: the record of invoice {InvoiceId} opened paused")]
    private static partial void LogOpenedPaused(ILogger logger, string tenantId, string invoiceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Dunning skipped for tenant {TenantId}: the tenant is deleted")]
    private static partial void LogDeletedTenantSkipped(ILogger logger, string tenantId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Dunning skipped for tenant {TenantId}: a Partner's Customer, billed by the Partner outside Verbara")]
    private static partial void LogPartnerCustomerSkipped(ILogger logger, string tenantId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Dunning cycle failed")]
    private static partial void LogDunningCycleFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to create dunning for invoice {InvoiceId}")]
    private static partial void LogDunningCreateFailed(ILogger logger, string invoiceId, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dunning escalation failed for tenant {TenantId}")]
    private static partial void LogEscalationFailed(ILogger logger, string tenantId, Exception ex);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Circuit open for worker.dunning — skipping cycle")]
    private static partial void LogCircuitOpen(ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical,
        Message = "[WORKER] {WorkerName} crashed fatally — host will shut down for restart. Reason: {Reason}")]
    private static partial void LogWorkerCrash(ILogger logger, string workerName, string reason, Exception ex);
}

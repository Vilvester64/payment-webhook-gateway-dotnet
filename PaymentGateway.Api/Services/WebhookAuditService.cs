using Microsoft.EntityFrameworkCore;
using PaymentGateway.Api.Data;
using PaymentGateway.Api.Models;

namespace PaymentGateway.Api.Services;

public enum DlqRetryOutcome
{
    NotFound,
    AlreadyDelivered,
    Delivered,
    Failed
}

public record DlqRetryResult(
    DlqRetryOutcome Outcome,
    WebhookEventRecord? Record,
    DownstreamNotificationResult? DownstreamResult
);

public interface IWebhookAuditService
{
    Task<(WebhookEventRecord Record, DownstreamNotificationResult DownstreamResult)> IngestAndForwardAsync(
        WebhookPayload payload,
        string rawPayload,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DlqWebhookEventDto>> GetDlqEventsAsync(CancellationToken cancellationToken = default);

    Task<DlqRetryResult> RetryDlqEventAsync(string eventId, CancellationToken cancellationToken = default);
}

public class WebhookAuditService : IWebhookAuditService
{
    private readonly GatewayDbContext _dbContext;
    private readonly IDownstreamNotificationService _downstreamService;
    private readonly ILogger<WebhookAuditService> _logger;

    public WebhookAuditService(
        GatewayDbContext dbContext,
        IDownstreamNotificationService downstreamService,
        ILogger<WebhookAuditService> logger)
    {
        _dbContext = dbContext;
        _downstreamService = downstreamService;
        _logger = logger;
    }

    public async Task<(WebhookEventRecord Record, DownstreamNotificationResult DownstreamResult)> IngestAndForwardAsync(
        WebhookPayload payload,
        string rawPayload,
        CancellationToken cancellationToken = default)
    {
        var record = await _dbContext.WebhookEvents
            .FirstOrDefaultAsync(e => e.EventId == payload.EventId, cancellationToken);

        if (record is null)
        {
            record = new WebhookEventRecord
            {
                Id = Guid.NewGuid(),
                EventId = payload.EventId,
                EventType = payload.EventType,
                TransactionId = payload.TransactionId,
                OrderId = payload.OrderId,
                RawPayload = rawPayload,
                Status = WebhookEventStatus.Pending,
                AttemptCount = 0,
                CreatedAt = DateTimeOffset.UtcNow
            };
            _dbContext.WebhookEvents.Add(record);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        var downstreamResult = await _downstreamService.NotifyAsync(payload, cancellationToken);
        var attemptTime = DateTimeOffset.UtcNow;
        record.AttemptCount += 1;
        record.LastAttemptAt = attemptTime;

        if (downstreamResult.IsSuccess)
        {
            record.Status = WebhookEventStatus.Delivered;
            record.DeliveredAt = attemptTime;
            record.LastError = null;
        }
        else
        {
            record.Status = WebhookEventStatus.FailedDlq;
            record.LastError = downstreamResult.ErrorMessage ?? $"Downstream returned HTTP {downstreamResult.StatusCode}";
            _logger.LogWarning(
                "Webhook {EventId} for Order {OrderId} (Txn: {TransactionId}) moved to DLQ after {AttemptCount} attempt(s). LastError: {LastError}",
                record.EventId, record.OrderId, record.TransactionId, record.AttemptCount, record.LastError);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        return (record, downstreamResult);
    }

    public async Task<IReadOnlyList<DlqWebhookEventDto>> GetDlqEventsAsync(CancellationToken cancellationToken = default)
    {
        var records = await _dbContext.WebhookEvents
            .AsNoTracking()
            .Where(e => e.Status == WebhookEventStatus.FailedDlq)
            .ToListAsync(cancellationToken);

        return records
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => new DlqWebhookEventDto(
                e.Id, e.EventId, e.EventType, e.TransactionId, e.OrderId,
                e.Status.ToString(), e.AttemptCount, e.LastError, e.CreatedAt, e.LastAttemptAt))
            .ToList();
    }

    public async Task<DlqRetryResult> RetryDlqEventAsync(string eventId, CancellationToken cancellationToken = default)
    {
        var record = await _dbContext.WebhookEvents
            .FirstOrDefaultAsync(e => e.EventId == eventId, cancellationToken);

        if (record is null)
            return new DlqRetryResult(DlqRetryOutcome.NotFound, null, null);

        if (record.Status == WebhookEventStatus.Delivered)
            return new DlqRetryResult(DlqRetryOutcome.AlreadyDelivered, record, null);

        var downstreamResult = await _downstreamService.NotifyRawAsync(record.RawPayload, record.EventId, cancellationToken);
        var attemptTime = DateTimeOffset.UtcNow;
        record.AttemptCount += 1;
        record.LastAttemptAt = attemptTime;

        if (downstreamResult.IsSuccess)
        {
            record.Status = WebhookEventStatus.Delivered;
            record.DeliveredAt = attemptTime;
            record.LastError = null;
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("DLQ replay succeeded for webhook {EventId} on attempt {AttemptCount}", record.EventId, record.AttemptCount);
            return new DlqRetryResult(DlqRetryOutcome.Delivered, record, downstreamResult);
        }

        record.Status = WebhookEventStatus.FailedDlq;
        record.LastError = downstreamResult.ErrorMessage ?? $"Downstream returned HTTP {downstreamResult.StatusCode}";
        await _dbContext.SaveChangesAsync(cancellationToken);
        _logger.LogWarning("DLQ replay failed for webhook {EventId} on attempt {AttemptCount}. LastError: {LastError}", record.EventId, record.AttemptCount, record.LastError);
        return new DlqRetryResult(DlqRetryOutcome.Failed, record, downstreamResult);
    }
}

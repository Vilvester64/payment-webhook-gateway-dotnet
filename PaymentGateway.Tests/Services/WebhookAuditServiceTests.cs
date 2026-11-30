using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PaymentGateway.Api.Data;
using PaymentGateway.Api.Models;
using PaymentGateway.Api.Services;

namespace PaymentGateway.Tests.Services;

public class WebhookAuditServiceTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection;
    private readonly GatewayDbContext _dbContext;
    private readonly StubDownstreamNotificationService _downstream;
    private readonly WebhookAuditService _service;

    public WebhookAuditServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        var options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite(_connection)
            .Options;

        _dbContext = new GatewayDbContext(options);
        _downstream = new StubDownstreamNotificationService();
        _service = new WebhookAuditService(_dbContext, _downstream, NullLogger<WebhookAuditService>.Instance);
    }

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        await _dbContext.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _dbContext.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static WebhookPayload SamplePayload(string eventId) => new(
        EventId: eventId,
        EventType: "payment.settled",
        TransactionId: "TXN-TEST-001",
        OrderId: "ORD-TEST-001",
        Status: "SETTLED",
        GrossAmount: 150000m,
        Timestamp: DateTimeOffset.UtcNow
    );

    [Fact]
    public async Task IngestAndForwardAsync_WhenDownstreamSucceeds_MarksRecordAsDelivered()
    {
        _downstream.NextResult = new DownstreamNotificationResult(true, 200, "{\"ok\":true}");
        var payload = SamplePayload("evt_ok_001");

        var (record, result) = await _service.IngestAndForwardAsync(payload, "{\"eventId\":\"evt_ok_001\"}");

        Assert.True(result.IsSuccess);
        Assert.Equal(WebhookEventStatus.Delivered, record.Status);
        Assert.Equal(1, record.AttemptCount);
        Assert.NotNull(record.DeliveredAt);
        Assert.NotNull(record.LastAttemptAt);
        Assert.Null(record.LastError);

        var persisted = await _dbContext.WebhookEvents.SingleAsync(e => e.EventId == "evt_ok_001");
        Assert.Equal(WebhookEventStatus.Delivered, persisted.Status);
    }

    [Fact]
    public async Task IngestAndForwardAsync_WhenDownstreamFails_MovesRecordToFailedDlqWithLastError()
    {
        _downstream.NextResult = new DownstreamNotificationResult(false, 503, null, "Downstream order service responded with HTTP 503");
        var payload = SamplePayload("evt_fail_001");

        var (record, result) = await _service.IngestAndForwardAsync(payload, "{\"eventId\":\"evt_fail_001\"}");

        Assert.False(result.IsSuccess);
        Assert.Equal(WebhookEventStatus.FailedDlq, record.Status);
        Assert.Equal(1, record.AttemptCount);
        Assert.Equal("Downstream order service responded with HTTP 503", record.LastError);
        Assert.Null(record.DeliveredAt);
        Assert.NotNull(record.LastAttemptAt);

        var dlqItems = await _service.GetDlqEventsAsync();
        Assert.Single(dlqItems);
        Assert.Equal("evt_fail_001", dlqItems[0].EventId);
        Assert.Equal("FailedDlq", dlqItems[0].Status);
    }

    [Fact]
    public async Task RetryDlqEventAsync_WhenDownstreamRecovers_TransitionsFailedDlqToDelivered()
    {
        _downstream.NextResult = new DownstreamNotificationResult(false, 502, null, "Connection refused");
        var payload = SamplePayload("evt_retry_001");
        await _service.IngestAndForwardAsync(payload, "{\"eventId\":\"evt_retry_001\"}");

        // Downstream recovers
        _downstream.NextResult = new DownstreamNotificationResult(true, 200, "{\"ok\":true}");
        var retryResult = await _service.RetryDlqEventAsync("evt_retry_001");

        Assert.Equal(DlqRetryOutcome.Delivered, retryResult.Outcome);
        Assert.NotNull(retryResult.Record);
        Assert.Equal(WebhookEventStatus.Delivered, retryResult.Record!.Status);
        Assert.Equal(2, retryResult.Record.AttemptCount);
        Assert.NotNull(retryResult.Record.DeliveredAt);
        Assert.Null(retryResult.Record.LastError);

        var dlqItems = await _service.GetDlqEventsAsync();
        Assert.Empty(dlqItems);
    }

    [Fact]
    public async Task RetryDlqEventAsync_WhenEventMissingOrAlreadyDelivered_ReturnsExpectedOutcome()
    {
        var missing = await _service.RetryDlqEventAsync("evt_nonexistent");
        Assert.Equal(DlqRetryOutcome.NotFound, missing.Outcome);

        _downstream.NextResult = new DownstreamNotificationResult(true, 200, "{\"ok\":true}");
        await _service.IngestAndForwardAsync(SamplePayload("evt_done_001"), "{\"eventId\":\"evt_done_001\"}");

        var alreadyDone = await _service.RetryDlqEventAsync("evt_done_001");
        Assert.Equal(DlqRetryOutcome.AlreadyDelivered, alreadyDone.Outcome);
    }

    private sealed class StubDownstreamNotificationService : IDownstreamNotificationService
    {
        public DownstreamNotificationResult NextResult { get; set; } =
            new(true, 200, "{\"ok\":true}");

        public Task<DownstreamNotificationResult> NotifyAsync(WebhookPayload payload, CancellationToken cancellationToken = default)
            => Task.FromResult(NextResult);

        public Task<DownstreamNotificationResult> NotifyRawAsync(string rawPayload, string eventId, CancellationToken cancellationToken = default)
            => Task.FromResult(NextResult);
    }
}

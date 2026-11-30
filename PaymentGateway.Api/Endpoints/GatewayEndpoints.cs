using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using PaymentGateway.Api.Configuration;
using PaymentGateway.Api.Filters;
using PaymentGateway.Api.Models;
using PaymentGateway.Api.Services;

namespace PaymentGateway.Api.Endpoints;

public static class GatewayEndpoints
{
    public static RouteGroupBuilder MapGatewayEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/v1");

        api.MapPost("/payments", async (
            CreatePaymentRequest request,
            IPaymentService paymentService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var errors = Validate(request);
            if (errors is not null)
            {
                return Results.ValidationProblem(
                    errors,
                    statusCode: StatusCodes.Status400BadRequest,
                    extensions: ErrorExtensions(httpContext, "VALIDATION_FAILED"));
            }

            var response = await paymentService.CreatePaymentAsync(request, ct);
            return Results.Created($"/api/v1/payments/{response.TransactionId}", response);
        })
        .AddEndpointFilter<ApiKeyFilter>()
        .AddEndpointFilter<IdempotencyFilter>()
        .RequireRateLimiting("payments")
        .WithName("CreatePayment")
        .WithSummary("Creates a new payment intent with idempotency guarantees.");

        api.MapGet("/payments/{transactionId}", async (
            string transactionId,
            IPaymentStore paymentStore,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var payment = await paymentStore.GetAsync(transactionId, ct);
            if (payment is null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Payment Not Found",
                    detail: $"No payment intent exists for transaction '{transactionId}'.",
                    extensions: ErrorExtensions(httpContext, "PAYMENT_NOT_FOUND"));
            }

            return Results.Ok(payment);
        })
        .AddEndpointFilter<ApiKeyFilter>()
        .RequireRateLimiting("payments")
        .WithName("GetPayment")
        .WithSummary("Returns a previously created payment intent by transaction id.");

        api.MapPost("/webhooks/payment-callback", async (
            WebhookPayload payload,
            IWebhookAuditService auditService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var rawPayload = await ReadRawBodyOrSerializeAsync(httpContext, payload, ct);
            var (record, downstreamResult) = await auditService.IngestAndForwardAsync(payload, rawPayload, ct);

            if (!downstreamResult.IsSuccess)
            {
                return Results.Accepted(
                    $"/api/v1/webhooks/dlq/{record.EventId}",
                    new
                    {
                        status = "queued_dlq",
                        eventId = record.EventId,
                        transactionId = record.TransactionId,
                        orderId = record.OrderId,
                        attemptCount = record.AttemptCount,
                        message = "Downstream delivery failed; event persisted to Dead-Letter Queue.",
                        queuedAt = record.LastAttemptAt
                    });
            }

            return Results.Ok(new
            {
                status = "success",
                eventId = payload.EventId,
                transactionId = payload.TransactionId,
                orderId = payload.OrderId,
                downstreamStatus = downstreamResult.StatusCode,
                acknowledgedAt = DateTimeOffset.UtcNow
            });
        })
        .AddEndpointFilter<WebhookSignatureFilter>()
        .AddEndpointFilter<IdempotencyFilter>()
        .WithName("ProcessPaymentCallbackWebhook")
        .WithSummary("Ingests, validates HMAC signature, deduplicates, audits, and forwards webhook to downstream.");

        api.MapGet("/webhooks/dlq", async (
            IWebhookAuditService auditService,
            CancellationToken ct) =>
        {
            var events = await auditService.GetDlqEventsAsync(ct);
            return Results.Ok(events);
        })
        .WithName("ListDlqWebhooks")
        .WithSummary("Lists all webhook events currently in the Dead-Letter Queue (FailedDlq).");

        api.MapPost("/webhooks/dlq/{eventId}/retry", async (
            string eventId,
            IWebhookAuditService auditService,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var result = await auditService.RetryDlqEventAsync(eventId, ct);

            return result.Outcome switch
            {
                DlqRetryOutcome.NotFound => Results.NotFound(new ApiErrorResponse(
                    Code: "DLQ_EVENT_NOT_FOUND",
                    Message: $"No webhook event found for EventId '{eventId}'.",
                    TraceId: httpContext.TraceIdentifier)),

                DlqRetryOutcome.AlreadyDelivered => Results.BadRequest(new ApiErrorResponse(
                    Code: "EVENT_ALREADY_DELIVERED",
                    Message: $"Webhook event '{eventId}' has already been delivered.",
                    TraceId: httpContext.TraceIdentifier)),

                DlqRetryOutcome.Delivered => Results.Ok(new
                {
                    status = "success",
                    eventId = result.Record!.EventId,
                    transactionId = result.Record.TransactionId,
                    orderId = result.Record.OrderId,
                    attemptCount = result.Record.AttemptCount,
                    deliveredAt = result.Record.DeliveredAt
                }),

                _ => Results.Json(
                    new ApiErrorResponse(
                        Code: "DLQ_RETRY_FAILED",
                        Message: result.Record?.LastError ?? "Failed to forward webhook to downstream service.",
                        TraceId: httpContext.TraceIdentifier),
                    statusCode: StatusCodes.Status502BadGateway)
            };
        })
        .WithName("RetryDlqWebhook")
        .WithSummary("Re-attempts downstream delivery for a Dead-Letter Queue webhook event.");

        api.MapGet("/health", (IOptions<GatewaySettings> settings) =>
        {
            var cacheMode = settings.Value.UseRedis ? "Redis" : "Memory";
            return Results.Ok(new
            {
                status = "Healthy",
                cacheMode,
                timestamp = DateTimeOffset.UtcNow
            });
        })
        .WithName("ApiHealthCheck")
        .WithSummary("Returns service health status and cache configuration.");

        return api;
    }

    private static async Task<string> ReadRawBodyOrSerializeAsync(
        HttpContext httpContext,
        WebhookPayload payload,
        CancellationToken ct)
    {
        var body = httpContext.Request.Body;
        if (body.CanSeek)
        {
            body.Position = 0;
            using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var raw = await reader.ReadToEndAsync(ct);
            body.Position = 0;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                return raw;
            }
        }

        return JsonSerializer.Serialize(payload);
    }

    private static Dictionary<string, string[]>? Validate(CreatePaymentRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(request.OrderId))
        {
            errors["orderId"] = ["orderId is required."];
        }

        if (request.Amount <= 0)
        {
            errors["amount"] = ["amount must be greater than zero."];
        }

        var currency = request.Currency?.Trim() ?? string.Empty;
        if (currency.Length != 3 || !currency.All(char.IsLetter))
        {
            errors["currency"] = ["currency must be a 3-letter ISO-4217 code."];
        }

        if (string.IsNullOrWhiteSpace(request.CustomerEmail) ||
            !MailAddress.TryCreate(request.CustomerEmail, out _))
        {
            errors["customerEmail"] = ["customerEmail must be a valid email address."];
        }

        if (string.IsNullOrWhiteSpace(request.PaymentMethod))
        {
            errors["paymentMethod"] = ["paymentMethod is required."];
        }

        return errors.Count == 0 ? null : errors;
    }

    private static IDictionary<string, object?> ErrorExtensions(HttpContext httpContext, string code)
    {
        return new Dictionary<string, object?>
        {
            ["code"] = code,
            ["traceId"] = httpContext.TraceIdentifier,
            ["timestamp"] = DateTimeOffset.UtcNow
        };
    }
}

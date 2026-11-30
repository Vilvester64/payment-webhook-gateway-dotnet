using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.Options;
using PaymentGateway.Api.Configuration;
using PaymentGateway.Api.Models;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace PaymentGateway.Api.Services;

public record DownstreamNotificationResult(
    bool IsSuccess,
    int StatusCode,
    string? ResponseBody,
    string? ErrorMessage = null
);

public interface IDownstreamNotificationService
{
    Task<DownstreamNotificationResult> NotifyAsync(WebhookPayload payload, CancellationToken cancellationToken = default);
    Task<DownstreamNotificationResult> NotifyRawAsync(string rawPayload, string eventId, CancellationToken cancellationToken = default);
}

public class DownstreamNotificationService : IDownstreamNotificationService
{
    private readonly HttpClient _httpClient;
    private readonly GatewaySettings _settings;
    private readonly ILogger<DownstreamNotificationService> _logger;

    public DownstreamNotificationService(
        HttpClient httpClient,
        IOptions<GatewaySettings> settings,
        ILogger<DownstreamNotificationService> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public Task<DownstreamNotificationResult> NotifyAsync(WebhookPayload payload, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation(
            "Forwarding verified webhook {EventId} for Order {OrderId} (Txn: {TransactionId}) to downstream URL: {Url}",
            payload.EventId, payload.OrderId, payload.TransactionId, _settings.DownstreamOrderServiceUrl);

        return ExecuteForwardAsync(
            () => _httpClient.PostAsJsonAsync(_settings.DownstreamOrderServiceUrl, payload, cancellationToken),
            payload.EventId,
            cancellationToken);
    }

    public Task<DownstreamNotificationResult> NotifyRawAsync(string rawPayload, string eventId, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation(
            "Replaying raw webhook {EventId} to downstream URL: {Url}",
            eventId, _settings.DownstreamOrderServiceUrl);

        return ExecuteForwardAsync(
            () =>
            {
                var content = new StringContent(rawPayload, Encoding.UTF8, "application/json");
                return _httpClient.PostAsync(_settings.DownstreamOrderServiceUrl, content, cancellationToken);
            },
            eventId,
            cancellationToken);
    }

    private async Task<DownstreamNotificationResult> ExecuteForwardAsync(
        Func<Task<HttpResponseMessage>> sendAsync,
        string eventId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await sendAsync();
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "Downstream notification successful for Event {EventId}. Status: {StatusCode}",
                    eventId, (int)response.StatusCode);

                return new DownstreamNotificationResult(true, (int)response.StatusCode, content);
            }

            _logger.LogWarning(
                "Downstream notification returned non-success HTTP {StatusCode} for Event {EventId}",
                (int)response.StatusCode, eventId);

            return new DownstreamNotificationResult(
                false,
                (int)response.StatusCode,
                content,
                $"Downstream order service responded with HTTP {(int)response.StatusCode}");
        }
        catch (BrokenCircuitException ex)
        {
            _logger.LogError(
                ex,
                "Downstream circuit breaker is open for Event {EventId}",
                eventId);

            return new DownstreamNotificationResult(
                false,
                StatusCodes.Status502BadGateway,
                null,
                "Downstream circuit breaker is open; request was short-circuited.");
        }
        catch (TimeoutRejectedException ex)
        {
            _logger.LogError(
                ex,
                "Downstream notification timed out for Event {EventId}",
                eventId);

            return new DownstreamNotificationResult(
                false,
                StatusCodes.Status504GatewayTimeout,
                null,
                "The downstream service did not respond within the configured timeout.");
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Downstream notification failed for Event {EventId} due to exception: {Message}",
                eventId, ex.Message);

            return new DownstreamNotificationResult(
                false,
                StatusCodes.Status502BadGateway,
                null,
                $"Failed to communicate with downstream service: {ex.Message}");
        }
    }
}

using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>
/// 6.2 (W3): the state of one optimization run. A new context is made for every run and never shared, so a failure part-way through
/// always reports this run's inputs and nothing left over from an earlier one (the old worker-wide _pending field could).
/// </summary>
public sealed class CycleContext(DecisionLogEntry start)
{
    /// <summary>The log entry as built so far: what was read, computed, asked and applied up to now.</summary>
    public DecisionLogEntry Entry { get; set; } = start;
}

/// <summary>A run failed part-way. <see cref="Partial"/> is the entry as far as it got, so the failure can be logged with its inputs.</summary>
public sealed class CycleFailedException(Exception cause, DecisionLogEntry partial) : Exception(cause.Message, cause)
{
    public DecisionLogEntry Partial { get; } = partial;
}

/// <summary>6.2 (W4): where finished decisions go: the history file first, then Home Assistant. Recording never fails a run.</summary>
public interface IDecisionSink
{
    Task RecordAsync(DecisionLogEntry entry, CancellationToken ct);
}

/// <summary>
/// Appends to the history, then publishes to Home Assistant with its own 15 s limit. A publishing failure, an HTTP error or a timeout is only a warning:
/// the history of decisions must never break a run. Cancellation of the caller still propagates.
/// </summary>
public sealed class DecisionSink(DecisionHistoryService history, IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<DecisionSink> logger) : IDecisionSink
{
    public static readonly TimeSpan DefaultPublishTimeout = TimeSpan.FromSeconds(15);

    public TimeSpan PublishTimeout { get; init; } = DefaultPublishTimeout;

    public async Task RecordAsync(DecisionLogEntry entry, CancellationToken ct)
    {
        history.Append(entry);

        try
        {
            string entityId = EntityMap.From(config).DecisionSensorEntity;
            using var publishCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            publishCts.CancelAfter(PublishTimeout);
            await DecisionPublisher.PublishAsync(HomeAssistantHttp.CreateClient(httpClientFactory, config), entityId, entry, publishCts.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not publish the AI decision to Home Assistant history.");
        }
    }
}

public static class HomeAssistantHttp
{
    public static HttpClient CreateClient(IHttpClientFactory factory, IConfiguration config)
    {
        var client = factory.CreateClient();
        string baseUrl = config["HomeAssistant:BaseUrl"] ?? "http://supervisor/core";
        if (!baseUrl.EndsWith('/'))
        {
            baseUrl += "/";
        }

        string token = config["HomeAssistant:Token"] ?? throw new InvalidOperationException("HomeAssistant:Token is missing.");

        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }
}

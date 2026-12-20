using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>Asks the AI for a battery decision.</summary>
public interface IAiAdvisor
{
    /// <summary>
    /// Sends the prompt and returns the model's decision, or null when the model answered with an empty (JSON null) decision.
    /// Throws when the key is missing, the provider keeps failing, or the reply is not a decision: the caller must not change any setting then.
    /// </summary>
    Task<OptimizerDecision?> GetDecisionAsync(string prompt, CancellationToken ct);
}

/// <summary>An OpenAI-compatible chat-completions endpoint (Gemini's OpenAI layer by default) with retry on temporary failures.</summary>
public sealed class OpenAiCompatibleClient(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<OpenAiCompatibleClient> logger, TimeProvider clock) : IAiAdvisor
{
    public const string DefaultModel = "gemini-3.5-flash-lite";
    public const string DefaultEndpoint = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions";

    // Short waits so a busy free-tier model (HTTP 503) is retried without delaying the cycle for long.
    public static readonly IReadOnlyList<TimeSpan> RetryDelays = new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30) };

    /// <summary>429, 500, 502, 503 and 504 are retried; every other status fails immediately.</summary>
    public static bool IsTemporaryFailure(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    public async Task<OptimizerDecision?> GetDecisionAsync(string prompt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(2);

        string endpoint = config["AiProvider:Endpoint"] ?? DefaultEndpoint;
        string apiKey = config["AiProvider:ApiKey"] ?? throw new InvalidOperationException("AiProvider:ApiKey is missing.");
        string model = config["AiProvider:Model"] ?? DefaultModel;

        if (!string.IsNullOrWhiteSpace(apiKey) && apiKey != "none")
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var requestBody = new
        {
            model,
            messages = new[]
            {
                new { role = "user", content = prompt }
            },
            response_format = new
            {
                type = "json_object"
            }
        };

        HttpResponseMessage response;
        string rawBody;
        for (int attempt = 1; ; attempt++)
        {
            response = await client.PostAsJsonAsync(endpoint, requestBody, ct);
            rawBody = await response.Content.ReadAsStringAsync(ct);

            if (response.IsSuccessStatusCode || attempt >= RetryDelays.Count + 1 || !IsTemporaryFailure(response.StatusCode))
                break;

            TimeSpan delay = RetryDelays[attempt - 1];
            logger.LogWarning("AI provider returned HTTP {Status}; retrying in {Seconds}s (attempt {Attempt} of {Max}).",
                (int)response.StatusCode, delay.TotalSeconds, attempt + 1, RetryDelays.Count + 1);
            await Task.Delay(delay, clock, ct);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"AI Provider returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {rawBody}");
        }

        JsonElement result;
        try
        {
            result = JsonSerializer.Deserialize<JsonElement>(rawBody);
        }
        catch (JsonException ex)
        {
            throw new JsonException($"Expected JSON from {endpoint}, but received non-JSON body: '{rawBody}'", ex);
        }

        if (!result.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException($"Unexpected response structure from AI provider: {rawBody}");
        }

        string content = choices[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString()!;

        try
        {
            return JsonSerializer.Deserialize<OptimizerDecision>(content);
        }
        catch (JsonException ex)
        {
            throw new JsonException($"Could not parse the AI response as a decision: '{content}'", ex);
        }
    }
}

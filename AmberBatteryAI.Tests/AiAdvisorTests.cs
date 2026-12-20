using System.Net;
using System.Text;
using System.Text.Json;
using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmberBatteryAI.Tests;

/// <summary>A clock whose timers fire at once and remember how long they were asked to wait, so retry back-off can be asserted without sleeping.</summary>
internal sealed class InstantTimers : TimeProvider
{
    public List<TimeSpan> Delays { get; } = new();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Delays.Add(dueTime);
        _ = Task.Run(() => callback(state));
        return new NoopTimer();
    }

    private sealed class NoopTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Answers each POST with the next scripted reply (the last one repeats) and records what was sent.</summary>
internal sealed class ScriptedAiHandler(params (HttpStatusCode Status, string Body)[] script) : HttpMessageHandler
{
    private int _calls;
    public int Calls => _calls;
    public List<string> Requests { get; } = new();
    public List<string?> AuthHeaders { get; } = new();
    public List<Uri?> Uris { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
        AuthHeaders.Add(request.Headers.Authorization?.ToString());
        Uris.Add(request.RequestUri);
        var (status, body) = script[Math.Min(_calls++, script.Length - 1)];
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json"), ReasonPhrase = status.ToString() };
    }
}

// Phase 1.5: the OpenAI-compatible call, its retry/back-off rules and its failure behaviour, behind IAiAdvisor.
public class AiAdvisorTests
{
    private const string Decision = """{"mode":"DISCHARGE","export_price":0.4,"export_stop_soc":30,"export_power_limit":5000,"import_price":0.1,"import_stop_soc":50,"import_power_limit":3000,"hot_water":"FULL","reasoning":"sell"}""";

    private static string Chat(string content) => JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });

    private static (OpenAiCompatibleClient Client, ScriptedAiHandler Handler, InstantTimers Timers) Make(
        ScriptedAiHandler handler, Dictionary<string, string?>? settings = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["AiProvider:Endpoint"] = "https://ai.test/v1/chat/completions",
            ["AiProvider:ApiKey"] = "secret",
            ["AiProvider:Model"] = "test-model"
        };
        if (settings is not null) foreach (var (k, v) in settings) values[k] = v;
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var timers = new InstantTimers();
        return (new OpenAiCompatibleClient(new FakeHttpClientFactory(handler), config, NullLogger<OpenAiCompatibleClient>.Instance, timers), handler, timers);
    }

    private static ScriptedAiHandler Ok() => new((HttpStatusCode.OK, Chat(Decision)));

    // ---- the request -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ASuccessfulCallParsesTheDecisionAndSendsTheModelPromptAndJsonMode()
    {
        var (client, handler, timers) = Make(Ok());
        var d = await client.GetDecisionAsync("the prompt", default);

        Assert.NotNull(d);
        Assert.Equal("DISCHARGE", d!.Mode);
        Assert.Equal(0.4, d.ExportPrice);
        Assert.Equal(30, d.ExportStopSoc);
        Assert.Equal(1, handler.Calls);
        Assert.Empty(timers.Delays);

        using var body = JsonDocument.Parse(handler.Requests[0]);
        Assert.Equal("test-model", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("the prompt", body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("user", body.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal("json_object", body.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal("https://ai.test/v1/chat/completions", handler.Uris[0]!.ToString());
    }

    [Fact]
    public async Task TheKeyIsSentAsABearerTokenExceptWhenItIsNone()
    {
        var (client, handler, _) = Make(Ok());
        await client.GetDecisionAsync("p", default);
        Assert.Equal("Bearer secret", handler.AuthHeaders[0]);

        var (none, noneHandler, _) = Make(Ok(), new() { ["AiProvider:ApiKey"] = "none" });
        await none.GetDecisionAsync("p", default);
        Assert.Null(noneHandler.AuthHeaders[0]);

        var (blank, blankHandler, _) = Make(Ok(), new() { ["AiProvider:ApiKey"] = "  " });
        await blank.GetDecisionAsync("p", default);
        Assert.Null(blankHandler.AuthHeaders[0]);
    }

    [Fact]
    public async Task TheDefaultsAreTheGeminiEndpointAndModel()
    {
        var (client, handler, _) = Make(Ok(), new() { ["AiProvider:Endpoint"] = null, ["AiProvider:Model"] = null });
        await client.GetDecisionAsync("p", default);

        Assert.Equal(OpenAiCompatibleClient.DefaultEndpoint, handler.Uris[0]!.ToString());
        using var body = JsonDocument.Parse(handler.Requests[0]);
        Assert.Equal(OpenAiCompatibleClient.DefaultModel, body.RootElement.GetProperty("model").GetString());
    }

    // ---- missing API key ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AMissingApiKeyFailsBeforeAnyRequestIsSent()
    {
        var (client, handler, _) = Make(Ok(), new() { ["AiProvider:ApiKey"] = null });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetDecisionAsync("p", default));

        Assert.Contains("AiProvider:ApiKey is missing", ex.Message);
        Assert.Equal(0, handler.Calls);
    }

    // ---- transient failures and rate limits --------------------------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task TemporaryStatusesAreRetriedAndASuccessAfterwardsIsUsed(HttpStatusCode status)
    {
        var (client, handler, timers) = Make(new ScriptedAiHandler((status, "busy"), (HttpStatusCode.OK, Chat(Decision))));
        var d = await client.GetDecisionAsync("p", default);

        Assert.Equal("DISCHARGE", d!.Mode);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(new[] { TimeSpan.FromSeconds(5) }, timers.Delays);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task OtherErrorsFailAtOnceWithoutRetryAndIncludeTheProvidersMessage(HttpStatusCode status)
    {
        var (client, handler, timers) = Make(new ScriptedAiHandler((status, "bad key or request")));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetDecisionAsync("p", default));

        Assert.Equal(1, handler.Calls);
        Assert.Empty(timers.Delays);
        Assert.Contains($"HTTP {(int)status}", ex.Message);
        Assert.Contains("bad key or request", ex.Message);
    }

    [Fact]
    public async Task BackOffIsFiveThenFifteenThenThirtySecondsAndThereAreFourAttemptsInAll()
    {
        var (client, handler, timers) = Make(new ScriptedAiHandler((HttpStatusCode.ServiceUnavailable, "overloaded")));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetDecisionAsync("p", default));

        Assert.Equal(4, handler.Calls);
        Assert.Equal(new[] { 5.0, 15.0, 30.0 }, timers.Delays.Select(d => d.TotalSeconds));
        Assert.Contains("HTTP 503", ex.Message);
        Assert.Contains("overloaded", ex.Message);
    }

    [Fact]
    public async Task ARecoveryOnTheLastAttemptStillSucceeds()
    {
        var script = new[]
        {
            (HttpStatusCode.TooManyRequests, "slow down"), (HttpStatusCode.BadGateway, "x"), (HttpStatusCode.ServiceUnavailable, "y"),
            (HttpStatusCode.OK, Chat(Decision))
        };
        var (client, handler, timers) = Make(new ScriptedAiHandler(script));
        var d = await client.GetDecisionAsync("p", default);

        Assert.NotNull(d);
        Assert.Equal(4, handler.Calls);
        Assert.Equal(3, timers.Delays.Count);
    }

    [Fact]
    public async Task ARetryThenAHardErrorStopsRetryingAtTheHardError()
    {
        var (client, handler, timers) = Make(new ScriptedAiHandler((HttpStatusCode.ServiceUnavailable, "busy"), (HttpStatusCode.Unauthorized, "no")));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetDecisionAsync("p", default));

        Assert.Equal(2, handler.Calls);
        Assert.Single(timers.Delays);
    }

    [Fact]
    public void OnlyTheDocumentedStatusesCountAsTemporary()
    {
        var temporary = Enum.GetValues<HttpStatusCode>().Where(OpenAiCompatibleClient.IsTemporaryFailure).Select(s => (int)s).Distinct().Order();
        Assert.Equal(new[] { 429, 500, 502, 503, 504 }, temporary);
        Assert.Equal(new[] { 5.0, 15.0, 30.0 }, OpenAiCompatibleClient.RetryDelays.Select(d => d.TotalSeconds));
    }

    // ---- malformed and non-JSON replies ------------------------------------------------------------------------------

    [Fact]
    public async Task ANonJsonBodyFailsWithTheBodyInTheMessage()
    {
        var (client, handler, _) = Make(new ScriptedAiHandler((HttpStatusCode.OK, "<html>maintenance</html>")));
        var ex = await Assert.ThrowsAnyAsync<JsonException>(() => client.GetDecisionAsync("p", default));

        Assert.Contains("non-JSON body", ex.Message);
        Assert.Contains("<html>maintenance</html>", ex.Message);
        Assert.Equal(1, handler.Calls);   // a bad body is not retried
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"error":{"message":"quota"}}""")]
    public async Task AReplyWithoutChoicesIsAnUnexpectedStructure(string body)
    {
        var (client, _, _) = Make(new ScriptedAiHandler((HttpStatusCode.OK, body)));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetDecisionAsync("p", default));
        Assert.Contains("Unexpected response structure", ex.Message);
    }

    [Fact]
    public async Task AChoiceWithoutAMessageOrContentIsNotADecision()
    {
        var (noMessage, _, _) = Make(new ScriptedAiHandler((HttpStatusCode.OK, """{"choices":[{}]}""")));
        await Assert.ThrowsAnyAsync<Exception>(() => noMessage.GetDecisionAsync("p", default));

        var (noContent, _, _) = Make(new ScriptedAiHandler((HttpStatusCode.OK, """{"choices":[{"message":{}}]}""")));
        await Assert.ThrowsAnyAsync<Exception>(() => noContent.GetDecisionAsync("p", default));
    }

    [Theory]
    [InlineData("Sure! Here is my answer: sell now.")]
    [InlineData("```json\n{\"mode\":\"CHARGE\"}\n```")]
    [InlineData("{\"mode\": ")]
    public async Task ContentThatIsNotADecisionObjectFailsAndQuotesTheContent(string content)
    {
        var (client, _, _) = Make(new ScriptedAiHandler((HttpStatusCode.OK, Chat(content))));
        var ex = await Assert.ThrowsAnyAsync<JsonException>(() => client.GetDecisionAsync("p", default));
        Assert.Contains("Could not parse the AI response as a decision", ex.Message);
        Assert.Contains(content, ex.Message);
    }

    [Fact]
    public async Task AJsonNullDecisionComesBackAsNullSoTheCallerCanLogNoDecision()
    {
        var (client, _, _) = Make(new ScriptedAiHandler((HttpStatusCode.OK, Chat("null"))));
        Assert.Null(await client.GetDecisionAsync("p", default));
    }

    [Fact]
    public async Task CancellationStopsTheCallInsteadOfRetrying()
    {
        var (client, handler, _) = Make(new ScriptedAiHandler((HttpStatusCode.ServiceUnavailable, "busy")));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetDecisionAsync("p", cts.Token));
        Assert.Equal(0, handler.Calls);
    }

    // ---- fallback: a failed AI leaves the deterministic side safe --------------------------------------------------------

    private static readonly DateTimeOffset Noon = CycleHarness.LocalToday(12);

    [Fact]
    public async Task AMissingKeyGivesAnErrorRowAndNoSetpointIsWritten()
    {
        var ha = CycleHarness.NormalDay(Noon);
        var r = await CycleHarness.RunAsync(ha, Noon, new() { ["AiProvider:ApiKey"] = null });

        Assert.Equal(DecisionOutcome.Error, r.Entry.Outcome);
        Assert.Contains("AiProvider:ApiKey is missing", r.Entry.Note);
        Assert.False(ha.WroteAnySetpoint);
        Assert.Equal(0, ha.AiCalls);
        Assert.False(string.IsNullOrEmpty(r.Entry.Prompt));   // the computed context is still logged for diagnosis
    }

    [Fact]
    public async Task AHardProviderErrorGivesAnErrorRowAndNoSetpointIsWritten()
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.AiStatus = HttpStatusCode.Unauthorized;
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(DecisionOutcome.Error, r.Entry.Outcome);
        Assert.Contains("401", r.Entry.Note);
        Assert.False(ha.WroteAnySetpoint);
        Assert.Equal(1, ha.AiCalls);
    }

    [Fact]
    public async Task ANonJsonReplyGivesAnErrorRowAndNoSetpointIsWritten()
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.AiRawBody = "I cannot help with that.";
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(DecisionOutcome.Error, r.Entry.Outcome);
        Assert.False(ha.WroteAnySetpoint);
    }

    [Fact]
    public async Task AnEmptyDecisionIsLoggedAsNoDecisionAndNothingIsWritten()
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.AiRawBody = Chat("null");
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(DecisionOutcome.NoDecision, r.Entry.Outcome);
        Assert.Contains("empty response", r.Entry.Note);
        Assert.False(ha.WroteAnySetpoint);
    }
}

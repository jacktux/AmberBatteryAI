using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmberBatteryAI.Tests;

public class Phase6Tests
{
    [Fact]
    public void OutputEntityDefaultsAreTheOldHardCodedIds()
    {
        var m = new EntityMap();
        Assert.Equal("input_number.export_price", m.ExportPriceEntity);
        Assert.Equal("input_number.export_stop_soc", m.ExportStopSocEntity);
        Assert.Equal("input_number.export_power_limit", m.ExportPowerLimitEntity);
        Assert.Equal("input_number.import_price", m.ImportPriceEntity);
        Assert.Equal("input_number.import_stop_soc", m.ImportStopSocEntity);
        Assert.Equal("input_number.import_power_limit", m.ImportPowerLimitEntity);
        Assert.Equal(TelemetryReader.ExportPriceHelper, m.ExportPriceEntity);
        Assert.Equal(TelemetryReader.ImportPowerLimitHelper, m.ImportPowerLimitEntity);
        foreach (var k in new[] { "ExportPriceEntity", "ExportStopSocEntity", "ExportPowerLimitEntity", "ImportPriceEntity", "ImportStopSocEntity", "ImportPowerLimitEntity" })
            Assert.True(EntityMap.Defaults.ContainsKey(k), k);
    }

    [Fact]
    public void OutputEntitiesCanBeConfigured()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["HomeAssistant:ExportPriceEntity"] = "input_number.my_export" }).Build();
        var m = EntityMap.From(config);
        Assert.Equal("input_number.my_export", m.ExportPriceEntity);
        Assert.Equal("input_number.import_price", m.ImportPriceEntity);
    }

    [Fact]
    public void OutputEntitiesAreRewrittenInBundledAutomations()
    {
        Assert.Equal("HomeAssistant:ExportPriceEntity", AutomationDeployer.OptionBackedEntities["input_number.export_price"]);
        Assert.Equal("HomeAssistant:ImportStopSocEntity", AutomationDeployer.OptionBackedEntities["input_number.import_stop_soc"]);
    }

    [Fact]
    public async Task ConfiguredOutputEntitiesAreWritten()
    {
        var now = CycleHarness.LocalToday(10);
        var ha = CycleHarness.NormalDay(now);
        var r = await CycleHarness.RunAsync(ha, now, new() { ["HomeAssistant:ExportPriceEntity"] = "input_number.my_export" });
        Assert.True(r.Numbers.ContainsKey("input_number.my_export"));
        Assert.False(r.Numbers.ContainsKey("input_number.export_price"));
    }

    sealed class ThrowingHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(ct);
    }

    static (DecisionSink Sink, string Dir, DecisionHistoryService History) MakeSink(HttpMessageHandler handler, TimeSpan? timeout = null)
    {
        string dir = Path.Combine(Path.GetTempPath(), "amber-sink-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["HomeAssistant:Token"] = "t", ["HomeAssistant:BaseUrl"] = "http://ha.test" }).Build();
        var storage = new PromptStorageService(NullLogger<PromptStorageService>.Instance, dir);
        var history = new DecisionHistoryService(storage, config, NullLogger<DecisionHistoryService>.Instance);
        var sink = new DecisionSink(history, new FakeHttpClientFactory(handler), config, NullLogger<DecisionSink>.Instance) { PublishTimeout = timeout ?? DecisionSink.DefaultPublishTimeout };
        return (sink, dir, history);
    }

    static DecisionLogEntry Entry() => new() { Timestamp = DateTimeOffset.Now, Outcome = DecisionOutcome.Skipped, Note = "x" };

    [Fact]
    public void PublishTimeoutIsFifteenSeconds() => Assert.Equal(TimeSpan.FromSeconds(15), DecisionSink.DefaultPublishTimeout);

    [Fact]
    public async Task SinkKeepsHistoryWhenPublishThrows()
    {
        var (sink, dir, _) = MakeSink(new ThrowingHandler(_ => throw new HttpRequestException("down")));
        await sink.RecordAsync(Entry(), CancellationToken.None);
        Assert.Single(Directory.GetFiles(dir, "decisions-*.jsonl"));
    }

    [Fact]
    public async Task SinkToleratesHttpErrors()
    {
        var (sink, dir, _) = MakeSink(new ThrowingHandler(_ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError))));
        await sink.RecordAsync(Entry(), CancellationToken.None);
        Assert.Single(Directory.GetFiles(dir, "decisions-*.jsonl"));
    }

    [Fact]
    public async Task SinkToleratesPublishTimeout()
    {
        var (sink, dir, _) = MakeSink(new ThrowingHandler(async ct => { await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(); }), TimeSpan.FromMilliseconds(50));
        var handlerHang = sink.RecordAsync(Entry(), CancellationToken.None);
        await handlerHang.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(Directory.GetFiles(dir, "decisions-*.jsonl"));
    }

    [Fact]
    public async Task SinkPropagatesCallerCancellation()
    {
        var (sink, _, _) = MakeSink(new ThrowingHandler(async ct => { await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(); }));
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sink.RecordAsync(Entry(), cts.Token));
    }

    [Fact]
    public void CycleContextsAreIndependent()
    {
        var a = new CycleContext(new DecisionLogEntry { Timestamp = DateTimeOffset.Now, Note = "a" });
        var b = new CycleContext(new DecisionLogEntry { Timestamp = DateTimeOffset.Now, Note = "b" });
        a.Entry = a.Entry with { Prompt = "p" };
        Assert.Null(b.Entry.Prompt);
        Assert.Equal("b", b.Entry.Note);
    }

    [Fact]
    public async Task CycleLogsAppliedDecision()
    {
        var now = CycleHarness.LocalToday(10);
        var r = await CycleHarness.RunAsync(CycleHarness.NormalDay(now), now);
        Assert.Equal(DecisionOutcome.Applied, r.Entry.Outcome);
        Assert.Equal(RunTrigger.Scheduled, r.Entry.Trigger);
    }

    [Fact]
    public async Task MidRunFailureLogsPartialInputs()
    {
        var now = CycleHarness.LocalToday(10);
        var ha = CycleHarness.NormalDay(now);
        ha.AiStatus = System.Net.HttpStatusCode.BadRequest;
        var r = await CycleHarness.RunAsync(ha, now);
        Assert.Equal(DecisionOutcome.Error, r.Entry.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(r.Entry.Prompt));
        Assert.False(r.Ha.WroteAnySetpoint);
    }
}

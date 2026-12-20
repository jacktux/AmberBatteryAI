using AmberBatteryAI.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmberBatteryAI.Tests;

public class MigratedServicesTests
{
    private static IHomeAssistantClient Ha(FakeHaHandler h) =>
        new HomeAssistantClient(new HttpClient(h, disposeHandler: false) { BaseAddress = new Uri("http://ha.test/") }, NullLogger.Instance);

    private static IConfiguration Config(Dictionary<string, string?>? extra = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(extra ?? new()).Build();

    private static TelemetryReader Reader(IConfiguration c) =>
        new(new FakeHttpClientFactory(new FakeHaHandler()), c, NullLogger<TelemetryReader>.Instance);

    private static EvGrabService EvGrab(IConfiguration c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "ev-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return new EvGrabService(new PromptStorageService(NullLogger<PromptStorageService>.Instance, dir), c, NullLogger<EvGrabService>.Instance);
    }

    [Fact]
    public async Task TelemetryReaderReadsSetpointsAndTreatsUnavailableAsNull()
    {
        var h = new FakeHaHandler();
        h.Set(TelemetryReader.ExportPriceHelper, "0.25");
        h.Set(TelemetryReader.ExportStopSocHelper, "unavailable");
        var sp = await Reader(Config()).ReadSetpointsAsync(Ha(h), CancellationToken.None);

        Assert.Equal(0.25, sp.ExportPrice);
        Assert.Null(sp.ExportStopSoc);
        Assert.Null(sp.ImportPrice);
    }

    [Fact]
    public async Task TelemetryReaderFeedInForecastIsNullWhenTheEntityIsMissing()
    {
        var reader = Reader(Config());
        Assert.Null(await reader.ReadFeedInForecastAsync(Ha(new FakeHaHandler()), 6, CancellationToken.None));
    }

    [Fact]
    public async Task EvGrabReadsNothingAndWritesNothingWhenDisabled()
    {
        var h = new FakeHaHandler();
        var result = await EvGrab(Config()).RestoreAsync(Ha(h), CancellationToken.None);

        Assert.Null(result);
        Assert.Empty(h.Posts);
    }

    [Fact]
    public async Task EvGrabApplyReturnsNullWhenTheThresholdCannotBeRead()
    {
        var h = new FakeHaHandler();
        var cfg = Config(new() { ["Ev:Enabled"] = "true" });
        var result = await EvGrab(cfg).ApplyAsync(Ha(h), false, 0.1, true, 20, null, CancellationToken.None);

        Assert.Null(result);
        Assert.Empty(h.Posts);
    }

    [Fact]
    public async Task EvGrabStatusDegradesWhenEntitiesAreMissing()
    {
        var status = await EvGrab(Config()).ReadStatusAsync(Ha(new FakeHaHandler()), CancellationToken.None);
        Assert.NotNull(status);
    }
}

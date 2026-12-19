using AmberBatteryAI.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmberBatteryAI.Tests;

// Phase 1.2: the three read helpers keep their different tolerance rules (T2) behind IHomeAssistantClient.
public class HomeAssistantClientTests
{
    private static (HomeAssistantClient Client, FakeHaHandler Ha) Make()
    {
        var ha = new FakeHaHandler();
        var http = new HttpClient(ha, disposeHandler: false) { BaseAddress = new Uri("http://ha.test/") };
        return (new HomeAssistantClient(http, NullLogger.Instance), ha);
    }

    [Fact]
    public async Task GetStateReturnsTheStateAndThrowsWhenTheEntityIsMissing()
    {
        var (c, ha) = Make();
        ha.Set("sensor.a", "42");
        Assert.Equal("42", await c.GetStateAsync("sensor.a", default));
        await Assert.ThrowsAnyAsync<Exception>(() => c.GetStateAsync("sensor.missing", default));
    }

    [Fact]
    public async Task GetStateWithUnitAppendsTheUnitAndNeverThrows()
    {
        var (c, ha) = Make();
        ha.Set("sensor.t", "55", new { unit_of_measurement = "°C" });
        ha.Set("sensor.n", "7");
        Assert.Equal("55 °C", await c.GetStateWithUnitAsync("sensor.t", default));
        Assert.Equal("7", await c.GetStateWithUnitAsync("sensor.n", default));
        Assert.Equal("unavailable", await c.GetStateWithUnitAsync("sensor.missing", default));
    }

    [Theory]
    [InlineData("12.5", 12.5)]
    [InlineData("0", 0)]
    [InlineData("-1", 9)]
    [InlineData("unknown", 9)]
    [InlineData("NaN", 9)]
    public async Task ReadHelperNumberFallsBackWhenNegativeOrNotANumber(string state, double expected)
    {
        var (c, ha) = Make();
        ha.Set("input_number.h", state);
        Assert.Equal(expected, await c.ReadHelperNumberAsync("input_number.h", 9, default));
    }

    [Fact]
    public async Task ReadHelperNumberFallsBackWhenTheEntityIsMissing()
    {
        var (c, _) = Make();
        Assert.Equal(9, await c.ReadHelperNumberAsync("input_number.missing", 9, default));
    }

    [Fact]
    public async Task SetInputNumberRejectsABlankEntityAndPostsTheServiceCall()
    {
        var (c, ha) = Make();
        await Assert.ThrowsAsync<ArgumentException>(() => c.SetInputNumberAsync(" ", 1, default));
        await c.SetInputNumberAsync("input_number.x", 3, default);
        Assert.Contains(ha.Posts, p => p.Path == "api/services/input_number/set_value" && p.Body.Contains("input_number.x"));
        await c.SetInputSelectAsync("input_select.m", "Full", default);
        Assert.Contains(ha.Posts, p => p.Path == "api/services/input_select/select_option" && p.Body.Contains("Full"));
    }
}

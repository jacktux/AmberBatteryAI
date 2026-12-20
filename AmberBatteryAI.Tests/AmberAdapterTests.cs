using System.Text.Json;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

// Phase 1.3: Amber JSON parsing and the three views of it (decision-log points, prompt summary, planner slots).
public class AmberAdapterTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 10, 0, 0, TimeSpan.FromHours(10));

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static string Interval(DateTimeOffset t, string value) => $$"""{ "time": "{{t:yyyy-MM-ddTHH:mm:sszzz}}", "value": {{value}} }""";

    private static PriceSeries Series(string state, string? descriptor, params string[] intervals)
    {
        string desc = descriptor is null ? "" : $"\"descriptor\": \"{descriptor}\",";
        return PriceSeries.Parse(Json($$"""{ "state": "{{state}}", "attributes": { {{desc}} "forecast": [ {{string.Join(",", intervals)}} ] } }"""));
    }

    // ---- parsing ---------------------------------------------------------------------------------------------------

    [Fact]
    public void ANumericStateIsTheLivePriceAndNegativePricesAreKept()
    {
        Assert.Equal(-0.012, Series("-0.012", null).LivePrice);
        Assert.Equal(0.31, Series("0.31", null).LivePrice);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("unavailable")]
    [InlineData("")]
    public void ANonNumericStateHasNoLivePrice(string state) => Assert.Null(Series(state, null).LivePrice);

    [Fact]
    public void AnObjectWithoutStateOrAttributesParsesAsUnknownWithNothingElse()
    {
        var s = PriceSeries.Parse(Json("{}"));
        Assert.Equal("unknown", s.State);
        Assert.False(s.HasAttributes);
        Assert.False(s.HasForecast);
        Assert.Empty(s.Intervals);
        Assert.Null(s.Points(Now, 6));
        Assert.Empty(s.PlannerSlots(Now, 6));
        Assert.Equal("Current=$unknown", s.Compact(Now, 6));
    }

    [Fact]
    public void ANullStateParsesAsUnknown()
    {
        var s = PriceSeries.Parse(Json("""{ "state": null, "attributes": {} }"""));
        Assert.Equal("unknown", s.State);
    }

    [Fact]
    public void TheSpikeDescriptorIsRecognisedCaseInsensitively()
    {
        Assert.True(Series("1.5", "spike").IsSpike);
        Assert.True(Series("1.5", "Spike").IsSpike);
        Assert.False(Series("0.2", "neutral").IsSpike);
        Assert.False(Series("0.2", null).IsSpike);
        Assert.Equal("spike", Series("1.5", "spike").Descriptor);
    }

    [Fact]
    public void ValuesMayBeNumbersOrNumericStringsAndNegativeOnesSurvive()
    {
        var s = Series("0.1", null,
            Interval(Now.AddMinutes(30), "-0.05"),
            Interval(Now.AddMinutes(60), "\"0.15\""),
            Interval(Now.AddMinutes(90), "0.40"));
        Assert.Equal(new double?[] { -0.05, 0.15, 0.40 }, s.Intervals.Select(i => i.Value));
    }

    [Fact]
    public void IntervalsWithAnUnreadableValueKeepTheirTimeButHaveNoPrice()
    {
        var s = Series("0.1", null,
            Interval(Now.AddMinutes(30), "null"),
            Interval(Now.AddMinutes(60), "\"abc\""),
            "{ \"time\": \"2026-11-17T11:30:00+10:00\" }");
        Assert.Equal(3, s.Intervals.Count);
        Assert.All(s.Intervals, i => Assert.Null(i.Value));
    }

    [Fact]
    public void IntervalsWithoutAParseableTimeAreDropped()
    {
        var s = PriceSeries.Parse(Json("""
            { "state": "0.1", "attributes": { "forecast": [
                { "value": 0.2 },
                { "time": "not a time", "value": 0.2 },
                { "time": 12345, "value": 0.2 },
                "junk",
                { "time": "2026-11-17T10:30:00+10:00", "value": 0.3 } ] } }
            """));
        Assert.Single(s.Intervals);
        Assert.Equal(0.3, s.Intervals[0].Value);
    }

    // ---- missing / empty forecast ----------------------------------------------------------------------------------

    [Fact]
    public void AnEmptyForecastIsDistinctFromAMissingOne()
    {
        var empty = Series("0.2", "neutral");
        Assert.True(empty.HasForecast);
        Assert.Empty(empty.Intervals);
        Assert.Empty(empty.Points(Now, 6)!);

        var missing = PriceSeries.Parse(Json("""{ "state": "0.2", "attributes": { "descriptor": "neutral" } }"""));
        Assert.False(missing.HasForecast);
        Assert.Null(missing.Points(Now, 6));
    }

    [Fact]
    public void AForecastThatIsNotAnArrayIsTreatedAsMissing()
    {
        var s = PriceSeries.Parse(Json("""{ "state": "0.2", "attributes": { "forecast": "soon" } }"""));
        Assert.True(s.HasAttributes);
        Assert.False(s.HasForecast);
        Assert.Null(s.Points(Now, 6));
    }

    [Fact]
    public void TheCompactLineWithoutAForecastIsJustTheCurrentPriceAndDescriptor()
    {
        Assert.Equal("Current=$0.2 (neutral)", Series("0.2", "neutral").Compact(Now, 6));
        Assert.Equal("Current=$0.2", Series("0.2", null).Compact(Now, 6));
        var noAttrs = PriceSeries.Parse(Json("""{ "state": "0.2" }"""));
        Assert.Equal("Current=$0.2", noAttrs.Compact(Now, 6));
    }

    [Fact]
    public void WhenEveryIntervalIsOutsideTheWindowTheCompactLineKeepsTheDescriptorBrackets()
    {
        var s = Series("0.2", "neutral", Interval(Now.AddHours(-3), "0.1"), Interval(Now.AddHours(20), "0.1"));
        Assert.Equal("Current=$0.2 (neutral)", s.Compact(Now, 6));
        Assert.DoesNotContain(s.PlannerSlots(Now, 6), x => x.Time < Now);
    }

    // ---- decision-log points ---------------------------------------------------------------------------------------

    [Fact]
    public void PointsKeepOnlyPricedIntervalsInTheWindowWithTheirLeadTime()
    {
        var s = Series("0.1", null,
            Interval(Now.AddMinutes(-5), "0.30"),
            Interval(Now, "0.20"),
            Interval(Now.AddMinutes(30), "-0.02"),
            Interval(Now.AddMinutes(45), "null"),
            Interval(Now.AddMinutes(60), "\"0.15\""),
            Interval(Now.AddHours(7), "0.99"));
        var points = s.Points(Now, 6)!;

        Assert.Equal(new[] { 0.0, 30.0, 60.0 }, points.Select(p => p.LeadMinutes));
        Assert.Equal(new[] { 0.20, -0.02, 0.15 }, points.Select(p => p.Price));
    }

    [Fact]
    public void PointsAreSortedByTimeEvenWhenTheSourceIsNot()
    {
        var s = Series("0.1", null, Interval(Now.AddMinutes(60), "0.3"), Interval(Now.AddMinutes(30), "0.2"));
        Assert.Equal(new[] { 30.0, 60.0 }, s.Points(Now, 6)!.Select(p => p.LeadMinutes));
    }

    [Fact]
    public void PointsKeepTheFutureIntervalsInsideTheHorizon()
    {
        const string attrs = """
            { "forecast": [
                { "time": "2026-11-17T09:55:00+10:00", "value": 0.30 },
                { "time": "2026-11-17T10:30:00+10:00", "value": 0.12 },
                { "time": "2026-11-17T11:00:00+10:00", "value": "0.15" },
                { "time": "2026-11-17T22:30:00+10:00", "value": 0.40 } ] }
            """;
        
        var points = PriceSeries.ParseAttributes(Json(attrs)).Points(Now, 6)!;

        Assert.Equal(new[] { 30.0, 60.0 }, points.Select(p => p.LeadMinutes));
        Assert.Equal(new[] { 0.12, 0.15 }, points.Select(p => p.Price));
    }

    // ---- planner slots ---------------------------------------------------------------------------------------------

    [Fact]
    public void PlannerSlotsStartAtNowStopAtTheHorizonAndTreatAMissingPriceAsZero()
    {
        var s = Series("0.1", null,
            Interval(Now.AddMinutes(-5), "0.9"),
            Interval(Now, "0.20"),
            Interval(Now.AddMinutes(5), "null"),
            Interval(Now.AddMinutes(10), "-0.10"),
            Interval(Now.AddHours(2), "0.5"),
            Interval(Now.AddHours(1), "0.7"));   // after the first out-of-window interval: never reached
        var slots = s.PlannerSlots(Now, 1);

        Assert.Equal(new[] { 0.20, 0.0, -0.10 }, slots.Select(x => x.Value));
        Assert.Equal(Now, slots[0].Time);
    }

    // ---- 5-minute / 30-minute alignment ----------------------------------------------------------------------------

    private static PriceSeries FiveThenThirty(double fiveMinPrice, double thirtyMinPrice)
    {
        var items = new List<string>();
        for (int m = 0; m < 30; m += 5) items.Add(Interval(Now.AddMinutes(m), fiveMinPrice.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)));
        for (int m = 30; m < 120; m += 30) items.Add(Interval(Now.AddMinutes(m), thirtyMinPrice.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)));
        return Series("0.20", "neutral", items.ToArray());
    }

    [Fact]
    public void TheNextThirtyMinutesAreFiveMinuteBucketsAndLaterOnesAreThirtyMinuteBuckets()
    {
        var line = FiveThenThirty(0.20, 0.30).Compact(Now, 2);
        var buckets = line[(line.IndexOf('[') + 1)..line.IndexOf(']')].Split(", ");

        var first = Now.ToLocalTime();
        var expected = Enumerable.Range(0, 6).Select(i => $"{first.AddMinutes(i * 5):HH:mm}=$0.2")
            .Concat(new[] { 30, 60, 90 }.Select(m => $"{first.AddMinutes(m):HH:mm}=$0.3"));
        Assert.Equal(expected, buckets);
        Assert.StartsWith("Current=$0.20 (neutral) | Next 2h: [", line);
    }

    [Fact]
    public void ThirtyMinuteBucketsAverageFiveMinuteSlotsThatFallInThemAndFlagABigMax()
    {
        // 30-minute slots only: 40 minutes and 50 minutes ahead both land in the same bucket (40 / 30 * 30 = :30 past the hour start).
        var s = Series("0.2", null,
            Interval(Now.AddMinutes(60), "0.10"),
            Interval(Now.AddMinutes(65), "0.50"),
            Interval(Now.AddMinutes(90), "0.30"));
        var line = s.Compact(Now, 3);

        var t = Now.AddMinutes(60).ToLocalTime();
        string label = new DateTime(t.Year, t.Month, t.Day, t.Hour, (t.Minute / 30) * 30, 0).ToString("HH:mm");
        Assert.Contains($"{label}=avg$0.3/max$0.5", line);   // avg(0.10, 0.50) = 0.30, max - avg = 0.20 >= 0.05
        Assert.EndsWith("]", line);
    }

    [Fact]
    public void ANegativePriceAveragesAndPrintsWithItsSign()
    {
        var s = Series("-0.02", "low", Interval(Now.AddMinutes(60), "-0.04"), Interval(Now.AddMinutes(90), "-0.02"));
        var line = s.Compact(Now, 3);
        Assert.StartsWith("Current=$-0.02 (low) | Next 3h: [", line);
        Assert.Contains("=$-0.04", line);
        Assert.Contains("=$-0.02", line);
    }

    [Fact]
    public void AnIntervalFiveMinutesInThePastIsStillInTheCompactLine()
    {
        var s = Series("0.2", null, Interval(Now.AddMinutes(-5), "0.25"), Interval(Now.AddMinutes(-6), "0.99"));
        var line = s.Compact(Now, 1);
        Assert.Contains("=$0.25", line);
        Assert.DoesNotContain("0.99", line);
    }

    // ---- spike status ----------------------------------------------------------------------------------------------

    [Fact]
    public void ASpikeSeriesKeepsItsHighForecastPricesAndTheDescriptorInThePrompt()
    {
        var s = Series("1.85", "spike", Interval(Now.AddMinutes(30), "2.10"), Interval(Now.AddMinutes(60), "0.30"));
        Assert.True(s.IsSpike);
        Assert.Equal(1.85, s.LivePrice);
        Assert.StartsWith("Current=$1.85 (spike) | Next 6h:", s.Compact(Now, 6));
        Assert.Equal(2.10, s.Points(Now, 6)![0].Price);
    }

    // ---- the adapter -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheAdapterReadsOneStateCallAndParsesIt()
    {
        var ha = new FakeHaHandler();
        ha.Set("sensor.feed", "-0.03", new { descriptor = "low", forecast = new[] { new { time = Now.AddMinutes(30).ToString("O"), value = -0.01 } } });
        var adapter = new AmberAdapter(new HomeAssistantClient(new HttpClient(ha, disposeHandler: false) { BaseAddress = new Uri("http://ha.test/") }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));

        var series = await adapter.ReadAsync("sensor.feed", default);

        Assert.Equal(-0.03, series.LivePrice);
        Assert.Equal("low", series.Descriptor);
        Assert.Single(series.Intervals);
        Assert.Equal(-0.01, series.Intervals[0].Value);
    }

    [Fact]
    public async Task TheAdapterThrowsForAnUnknownEntitySoTheCallerCanDecide()
    {
        var ha = new FakeHaHandler();
        var adapter = new AmberAdapter(new HomeAssistantClient(new HttpClient(ha, disposeHandler: false) { BaseAddress = new Uri("http://ha.test/") }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
        await Assert.ThrowsAnyAsync<Exception>(() => adapter.ReadAsync("sensor.missing", default));
    }
}

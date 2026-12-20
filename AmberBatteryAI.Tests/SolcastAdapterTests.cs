using System.Text.Json;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

// Phase 1.4: Solcast payload parsing and the two views of it (planner slots, prompt line), read once per cycle.
public class SolcastAdapterTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 10, 0, 0, TimeSpan.FromHours(10));

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static string Period(DateTimeOffset start, string pv, string? pv10 = null, string? pv90 = null)
    {
        string extra = (pv10 is null ? "" : $", \"pv_estimate10\": {pv10}") + (pv90 is null ? "" : $", \"pv_estimate90\": {pv90}");
        return $$"""{ "period_start": "{{start:yyyy-MM-ddTHH:mm:sszzz}}", "pv_estimate": {{pv}}{{extra}} }""";
    }

    private static SolcastSeries Series(string state, params string[] periods) =>
        SolcastSeries.Parse(Json($$"""{ "state": "{{state}}", "attributes": { "detailedForecast": [ {{string.Join(",", periods)}} ] } }"""));

    // ---- missing / empty forecast ------------------------------------------------------------------------------------

    [Fact]
    public void AnEmptyDetailedForecastIsAForecastWithNoPeriods()
    {
        var s = Series("12.5");
        Assert.True(s.HasForecast);
        Assert.Empty(s.Periods);
        Assert.Empty(s.SolarSlots());
        Assert.Equal("Remaining today=3.1kWh | Next 6h solar: 0kW (night/no generation)", s.Compact("3.1", Now, 6));
    }

    [Fact]
    public void AMissingDetailedForecastGivesOnlyTheRemainingLine()
    {
        var s = SolcastSeries.Parse(Json("""{ "state": "12.5", "attributes": { "unit_of_measurement": "kWh" } }"""));
        Assert.False(s.HasForecast);
        Assert.Empty(s.SolarSlots());
        Assert.Equal("Remaining today: 3.1 kWh", s.Compact("3.1", Now, 6));
    }

    [Fact]
    public void ADetailedForecastThatIsNotAnArrayIsTreatedAsMissing()
    {
        var s = SolcastSeries.Parse(Json("""{ "state": "1", "attributes": { "detailedForecast": "later" } }"""));
        Assert.False(s.HasForecast);
        Assert.Empty(s.SolarSlots());
    }

    [Fact]
    public void ThereIsNoAttributesObjectAtAll()
    {
        var s = SolcastSeries.Parse(Json("""{ "state": "4.2" }"""));
        Assert.False(s.HasForecast);
        Assert.True(s.HasState);
        Assert.Equal(4.2, s.StateKwh);
    }

    [Fact]
    public void DetailedHourlyIsNotReadAndNeverStandsInForDetailedForecast()
    {
        // Solcast's integration also publishes detailedHourly; the optimizer has only ever used detailedForecast.
        var s = SolcastSeries.Parse(Json($$"""{ "state": "9", "attributes": { "detailedHourly": [ {{Period(Now.AddHours(1), "3.0")}} ] } }"""));
        Assert.False(s.HasForecast);
        Assert.Empty(s.SolarSlots());
    }

    [Fact]
    public void AnEmptyObjectParsesAsAnUnknownStateWithNothingElse()
    {
        var s = SolcastSeries.Parse(Json("{}"));
        Assert.False(s.HasState);
        Assert.Equal("unknown", s.State);
        Assert.Null(s.StateKwh);
        Assert.Empty(s.Periods);
    }

    // ---- pv_estimate / pv_estimate10 / pv_estimate90 -----------------------------------------------------------------

    [Fact]
    public void ThePessimisticAndOptimisticEstimatesAreOptionalAndSeparateFromTheCentralOne()
    {
        var slots = Series("1", Period(Now.AddHours(1), "2.0", "1.2", "2.9"), Period(Now.AddHours(2), "1.0")).SolarSlots();
        Assert.Equal(2, slots.Count);
        Assert.Equal((2.0, 1.2, 2.9), (slots[0].Kw, slots[0].Kw10, slots[0].Kw90));
        Assert.Equal((1.0, (double?)null, (double?)null), (slots[1].Kw, slots[1].Kw10, slots[1].Kw90));
    }

    [Fact]
    public void ThereIsNoFallbackFromTheCentralEstimateToTheLowerOne()
    {
        // A period with only pv_estimate10 has no central estimate, so the planner gets no slot for it (the old code did the same).
        var s = SolcastSeries.Parse(Json($$"""{ "state": "1", "attributes": { "detailedForecast": [ { "period_start": "{{Now.AddHours(1):O}}", "pv_estimate10": 1.5 } ] } }"""));
        Assert.Single(s.Periods);
        Assert.Null(s.Periods[0].Pv);
        Assert.Equal(1.5, s.Periods[0].Pv10);
        Assert.Empty(s.SolarSlots());
    }

    [Fact]
    public void NegativeEstimatesAreClampedToZeroForPlanningAndNonNumbersAreNotEstimates()
    {
        var s = SolcastSeries.Parse(Json($$"""
            { "state": "1", "attributes": { "detailedForecast": [
                { "period_start": "{{Now.AddHours(1):O}}", "pv_estimate": -0.2, "pv_estimate10": -1, "pv_estimate90": "high" },
                { "period_start": "{{Now.AddHours(2):O}}", "pv_estimate": "2.0" } ] } }
            """));
        var slots = s.SolarSlots();
        Assert.Single(slots);                                      // a string central estimate is not a number: dropped
        Assert.Equal((0.0, 0.0, (double?)null), (slots[0].Kw, slots[0].Kw10, slots[0].Kw90));
    }

    // ---- timezone / period alignment ---------------------------------------------------------------------------------

    [Fact]
    public void PeriodsKeepTheirPayloadOffsetAndPlannerSlotsUseLocalClockTime()
    {
        var utc = Series("1", Period(new DateTimeOffset(2026, 11, 17, 0, 0, 0, TimeSpan.Zero), "1.0"));
        var plus10 = Series("1", Period(new DateTimeOffset(2026, 11, 17, 10, 0, 0, TimeSpan.FromHours(10)), "1.0"));

        Assert.Equal(utc.Periods[0].Start!.Value.UtcDateTime, plus10.Periods[0].Start!.Value.UtcDateTime);   // same instant
        Assert.Equal(TimeSpan.Zero, utc.Periods[0].Start!.Value.Offset);
        Assert.Equal(utc.SolarSlots()[0].Start, plus10.SolarSlots()[0].Start);                              // same local wall-clock time
        Assert.Equal(utc.Periods[0].Start!.Value.ToLocalTime().DateTime, utc.SolarSlots()[0].Start);
    }

    [Fact]
    public void ThirtyMinutePeriodsStayAtTheirStartTimesInOrder()
    {
        var slots = Series("1",
            Period(Now, "1.0"), Period(Now.AddMinutes(30), "1.5"), Period(Now.AddMinutes(60), "2.0")).SolarSlots();
        Assert.Equal(new[] { 0, 30, 60 }, slots.Select(s => (int)(s.Start - slots[0].Start).TotalMinutes));
        Assert.Equal(new[] { 1.0, 1.5, 2.0 }, slots.Select(s => s.Kw));
    }

    [Fact]
    public void PeriodsWithoutAParseableStartAreKeptButGiveNoPlannerSlot()
    {
        var s = SolcastSeries.Parse(Json($$"""
            { "state": "1", "attributes": { "detailedForecast": [
                { "pv_estimate": 1.0 },
                { "period_start": "tomorrow-ish", "pv_estimate": 2.0 },
                { "period_start": "{{Now.AddHours(1):O}}", "pv_estimate": 3.0 } ] } }
            """));
        Assert.Equal(3, s.Periods.Count);
        Assert.Single(s.SolarSlots());
        Assert.Equal("tomorrow-ish", s.Periods[1].PeriodStartText);
        Assert.Null(s.Periods[1].Start);
    }

    [Fact]
    public void TheCompactLineListsPeriodsFromThirtyMinutesAgoToTheHorizonAtLocalTime()
    {
        var s = Series("1",
            Period(Now.AddMinutes(-60), "9.0"),   // too old
            Period(Now.AddMinutes(-30), "0.50"),  // exactly 30 minutes old: kept
            Period(Now, "1.234"),
            Period(Now.AddMinutes(30), "0.005"),  // below 0.01 kW: left out
            Period(Now.AddHours(2), "2.0"),
            Period(Now.AddHours(7), "8.0"));      // past the horizon
        var line = s.Compact("5", Now, 3);

        string L(DateTimeOffset t) => t.ToLocalTime().ToString("HH:mm");
        Assert.Equal($"Remaining today=5kWh | Next 3h solar: [{L(Now.AddMinutes(-30))}=0.5kW, {L(Now)}=1.23kW, {L(Now.AddHours(2))}=2kW]", line);
    }

    [Fact]
    public void ACompactEntryWithAnUnparseableStartShowsItsRawTextAndIsNotWindowFiltered()
    {
        var s = SolcastSeries.Parse(Json("""{ "state": "1", "attributes": { "detailedForecast": [ { "period_start": "dawn", "pv_estimate": 1.5 } ] } }"""));
        Assert.Equal("Remaining today=2kWh | Next 3h solar: [dawn=1.5kW]", s.Compact("2", Now, 3));
    }

    // ---- remaining-today vs tomorrow totals --------------------------------------------------------------------------

    [Fact]
    public void TheStateIsTheKwhTotalAndNonNumericStatesAreNotATotal()
    {
        Assert.Equal(31.87, Series("31.87").StateKwh);
        Assert.Equal(0, Series("0").StateKwh);
        Assert.Null(Series("unavailable").StateKwh);
        Assert.Null(Series("unknown").StateKwh);
        Assert.Null(Series("NaN").StateKwh);
    }

    private static SolcastForecast Forecast(SolcastSeries? today, SolcastSeries? remaining, SolcastSeries? tomorrow) =>
        new(today, remaining, tomorrow, null, null, null);

    [Fact]
    public void RemainingKwhIsTheRemainingSensorNotTodaysTotalOrTomorrows()
    {
        var f = Forecast(Series("30"), Series("11.4"), Series("25"));
        Assert.Equal(11.4, f.RemainingKwh);
        Assert.Equal(30, f.Today!.StateKwh);
        Assert.Equal(25, f.Tomorrow!.StateKwh);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("unknown")]
    [InlineData("")]
    public void RemainingKwhIsZeroWhenTheSensorIsNotANumber(string state) =>
        Assert.Equal(0, Forecast(Series("30"), Series(state), null).RemainingKwh);

    [Fact]
    public void RemainingKwhIsZeroWhenTheRemainingSensorCouldNotBeRead() =>
        Assert.Equal(0, new SolcastForecast(Series("30"), null, null, null, new Exception("404"), null).RemainingKwh);

    [Fact]
    public void PlannerSlotsAreTodayThenTomorrowAndToleranceForAMissingDayIsPerEntity()
    {
        var today = Series("30", Period(Now, "1.0"));
        var tomorrow = Series("25", Period(Now.AddDays(1), "2.0"));

        Assert.Equal(new[] { 1.0, 2.0 }, Forecast(today, null, tomorrow).AllSlots().Select(s => s.Kw));
        Assert.Equal(new[] { 1.0 }, Forecast(today, null, null).AllSlots().Select(s => s.Kw));       // tomorrow unreadable: today only
        Assert.Equal(new[] { 2.0 }, Forecast(null, null, tomorrow).AllSlots().Select(s => s.Kw));    // today unreadable: tomorrow only
        Assert.Empty(Forecast(null, null, null).AllSlots());
    }

    [Fact]
    public void TheForecastLineIsUnavailableWhenTodayOrRemainingCouldNotBeReadButNotForTomorrow()
    {
        Assert.Equal("unavailable", Forecast(null, Series("1"), null).Compact(Now, 6));
        Assert.Equal("unavailable", Forecast(Series("1"), null, null).Compact(Now, 6));
        Assert.StartsWith("Remaining today=", Forecast(Series("1"), Series("2"), null).Compact(Now, 6));
    }

    [Fact]
    public void ARemainingSensorWithNoStateAtAllGivesTheUnknownLine()
    {
        var noState = SolcastSeries.Parse(Json("{}"));
        Assert.Equal("Remaining today: unknown kWh", Forecast(Series("1"), noState, null).Compact(Now, 6));
    }

    [Fact]
    public void ANullRemainingStateIsPrintedAsUnknownKwh()
    {
        var nullState = SolcastSeries.Parse(Json("""{ "state": null }"""));
        Assert.Equal("Remaining today=unknownkWh | Next 6h solar: 0kW (night/no generation)", Forecast(Series("1", Period(Now.AddHours(1), "0.0")), nullState, null).Compact(Now, 6));
        Assert.Equal("Remaining today: unknown kWh", Forecast(SolcastSeries.Parse(Json("""{ "state": "1", "attributes": {} }""")), nullState, null).Compact(Now, 6));
    }

    // ---- the adapter -------------------------------------------------------------------------------------------------

    private static (SolcastAdapter Adapter, FakeHaHandler Ha) Make()
    {
        var ha = new FakeHaHandler();
        return (new SolcastAdapter(new HomeAssistantClient(new HttpClient(ha, disposeHandler: false) { BaseAddress = new Uri("http://ha.test/") }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)), ha);
    }

    [Fact]
    public async Task TheAdapterReadsEachEntityOnceAndParsesIt()
    {
        var (adapter, ha) = Make();
        ha.Set("sensor.today", "30", new { detailedForecast = new[] { new { period_start = Now.ToString("O"), pv_estimate = 1.5, pv_estimate10 = 1.0, pv_estimate90 = 2.0 } } });
        ha.Set("sensor.remaining", "11.4");
        ha.Set("sensor.tomorrow", "25", new { detailedForecast = new[] { new { period_start = Now.AddDays(1).ToString("O"), pv_estimate = 2.5 } } });

        var f = await adapter.ReadAsync("sensor.today", "sensor.remaining", "sensor.tomorrow", default);

        Assert.Null(f.TodayError ?? f.RemainingError ?? f.TomorrowError);
        Assert.Equal(11.4, f.RemainingKwh);
        Assert.Equal(new[] { 1.5, 2.5 }, f.AllSlots().Select(s => s.Kw));
    }

    [Fact]
    public async Task AFailedReadIsKeptOnTheResultAndTheOthersStillLoad()
    {
        var (adapter, ha) = Make();
        ha.Set("sensor.today", "30", new { detailedForecast = new[] { new { period_start = Now.ToString("O"), pv_estimate = 1.5 } } });
        ha.Set("sensor.remaining", "11.4");   // tomorrow is not set: 404

        var f = await adapter.ReadAsync("sensor.today", "sensor.remaining", "sensor.tomorrow", default);

        Assert.NotNull(f.Today);
        Assert.NotNull(f.Remaining);
        Assert.Null(f.Tomorrow);
        Assert.NotNull(f.TomorrowError);
        Assert.Null(f.TodayError);
        Assert.Single(f.AllSlots());
    }
}

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace AmberBatteryAI.Services;

/// <summary>One Solcast <c>detailedForecast</c> period. Values are kW averages for the period (Solcast's period is 30 minutes).</summary>
/// <param name="PeriodStartText">The raw <c>period_start</c> text, or null when absent.</param>
/// <param name="Start">The parsed start (keeps the payload's offset), or null when the text is missing or unparseable.</param>
/// <param name="Pv">The central estimate <c>pv_estimate</c> (P50), or null when absent or not a number.</param>
/// <param name="Pv10">The pessimistic <c>pv_estimate10</c>, clamped to 0 or more, or null when absent.</param>
/// <param name="Pv90">The optimistic <c>pv_estimate90</c>, clamped to 0 or more, or null when absent.</param>
public readonly record struct SolcastPeriod(string? PeriodStartText, DateTimeOffset? Start, double? Pv, double? Pv10, double? Pv90);

/// <summary>
/// One Solcast entity (today, remaining today, or tomorrow) read once. Pure: parsing plus the two views the optimizer needs, the
/// planner's solar slots and the prompt's compact solar line. No HTTP.
/// </summary>
public sealed class SolcastSeries
{
    public SolcastSeries(string? state, bool hasState, bool hasForecast, IReadOnlyList<SolcastPeriod> periods)
    {
        State = state;
        HasState = hasState;
        HasForecast = hasForecast;
        Periods = periods;
    }

    /// <summary>The entity state text: today's or tomorrow's total kWh, or the kWh still to come for the remaining-today sensor. "unknown" when the payload has no state; null for a null state.</summary>
    public string? State { get; }
    /// <summary>True when the payload has a <c>state</c> property at all.</summary>
    public bool HasState { get; }
    /// <summary>True when the payload has a <c>detailedForecast</c> attribute that is an array (it may be empty).</summary>
    public bool HasForecast { get; }
    public IReadOnlyList<SolcastPeriod> Periods { get; }

    /// <summary>The state as kWh (invariant culture), or null when it is not a finite number.</summary>
    public double? StateKwh =>
        double.TryParse(State, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;

    public static SolcastSeries Parse(JsonElement state)
    {
        bool hasState = state.ValueKind == JsonValueKind.Object && state.TryGetProperty("state", out _);
        string? text = hasState ? state.GetProperty("state").GetString() : "unknown";
        var periods = new List<SolcastPeriod>();
        bool hasForecast = false;
        if (state.ValueKind == JsonValueKind.Object && state.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object &&
            attrs.TryGetProperty("detailedForecast", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            hasForecast = true;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? startText = item.TryGetProperty("period_start", out var ps) && ps.ValueKind == JsonValueKind.String ? ps.GetString() : null;
                DateTimeOffset? start = DateTimeOffset.TryParse(startText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
                double? Number(string name) => item.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var v) ? v : null;
                double? NonNegative(string name) => Number(name) is double v ? Math.Max(v, 0) : null;
                periods.Add(new SolcastPeriod(startText, start, Number("pv_estimate"), NonNegative("pv_estimate10"), NonNegative("pv_estimate90")));
            }
        }

        return new SolcastSeries(text, hasState, hasForecast, periods);
    }

    /// <summary>
    /// The planner's slots: periods with a parseable start and a central estimate, at local clock time, with P50 clamped to 0 or more.
    /// Empty when there is no forecast.
    /// </summary>
    public IReadOnlyList<SocPlanner.SolarSlot> SolarSlots() =>
        Periods.Where(p => p.Start is not null && p.Pv is not null)
            .Select(p => new SocPlanner.SolarSlot(p.Start!.Value.ToLocalTime().DateTime, Math.Max(p.Pv!.Value, 0), p.Pv10, p.Pv90))
            .ToList();

    /// <summary>
    /// The prompt's solar line. <paramref name="remainingState"/> is the remaining-today sensor's state text. Periods from 30 minutes
    /// ago to <paramref name="hoursAhead"/> hours ahead whose rounded P50 is above 0.01 kW are listed at local time; periods whose start
    /// cannot be parsed are listed under their raw text and are not window-filtered.
    /// </summary>
    public string Compact(string? remainingState, DateTimeOffset now, int hoursAhead)
    {
        string remainingKwh = remainingState ?? "unknown";
        if (!HasForecast) return $"Remaining today: {remainingKwh} kWh";

        var cutoff = now.AddHours(hoursAhead);
        var entries = new List<string>();
        foreach (var p in Periods)
        {
            if (p.Start is DateTimeOffset start)
            {
                if (start < now.AddMinutes(-30)) continue;
                if (start > cutoff) break;
            }

            double pv = p.Pv is double d ? Math.Round(d, 2) : 0;
            if (pv <= 0.01) continue;

            string label = p.Start is DateTimeOffset s ? s.ToLocalTime().ToString("HH:mm") : p.PeriodStartText ?? "?";
            entries.Add($"{label}={pv}kW");
        }

        return entries.Count > 0
            ? $"Remaining today={remainingKwh}kWh | Next {hoursAhead}h solar: [{string.Join(", ", entries)}]"
            : $"Remaining today={remainingKwh}kWh | Next {hoursAhead}h solar: 0kW (night/no generation)";
    }

    /// <summary>The "Remaining today: unknown kWh" line the prompt uses when the remaining sensor has no state at all.</summary>
    public const string RemainingUnknownLine = "Remaining today: unknown kWh";
}

/// <summary>
/// The three Solcast entities read once per cycle. A piece that could not be read is null and its error is kept, so each caller applies
/// its own tolerance (the prompt line needs today and remaining; the planner slots tolerate any of them missing).
/// </summary>
public sealed record SolcastForecast(
    SolcastSeries? Today, SolcastSeries? Remaining, SolcastSeries? Tomorrow,
    Exception? TodayError, Exception? RemainingError, Exception? TomorrowError)
{
    /// <summary>Today's planner slots followed by tomorrow's (tomorrow tells when solar takes over in the morning).</summary>
    public List<SocPlanner.SolarSlot> AllSlots()
    {
        var slots = new List<SocPlanner.SolarSlot>();
        if (Today is not null) slots.AddRange(Today.SolarSlots());
        if (Tomorrow is not null) slots.AddRange(Tomorrow.SolarSlots());
        return slots;
    }

    /// <summary>The prompt line; "unavailable" when today's forecast or the remaining sensor could not be read.</summary>
    public string Compact(DateTimeOffset now, int hoursAhead)
    {
        if (Today is null || Remaining is null) return "unavailable";
        if (!Remaining.HasState) return SolcastSeries.RemainingUnknownLine;
        return Today.Compact(Remaining.State, now, hoursAhead);
    }

    /// <summary>Kilowatt-hours still to come today: the remaining sensor's state parsed as before (0 when unread or not a number).</summary>
    public double RemainingKwh => double.TryParse(Remaining?.State, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
}

/// <summary>Reads the Solcast entities from Home Assistant.</summary>
public interface ISolcastAdapter
{
    /// <summary>Reads today, remaining-today and tomorrow once each. Never throws except on cancellation; failures are kept on the result.</summary>
    Task<SolcastForecast> ReadAsync(string todayEntity, string remainingEntity, string tomorrowEntity, CancellationToken ct);
}

public sealed class SolcastAdapter(HttpClient http) : ISolcastAdapter
{
    public async Task<SolcastForecast> ReadAsync(string todayEntity, string remainingEntity, string tomorrowEntity, CancellationToken ct)
    {
        var (today, todayError) = await TryRead(todayEntity, ct);
        var (remaining, remainingError) = await TryRead(remainingEntity, ct);
        var (tomorrow, tomorrowError) = await TryRead(tomorrowEntity, ct);
        return new SolcastForecast(today, remaining, tomorrow, todayError, remainingError, tomorrowError);
    }

    private async Task<(SolcastSeries?, Exception?)> TryRead(string entityId, CancellationToken ct)
    {
        try
        {
            return (SolcastSeries.Parse(await http.GetFromJsonAsync<JsonElement>($"api/states/{entityId}", ct)), null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (null, ex);
        }
    }
}

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>One Amber forecast interval. <see cref="Value"/> is null when the interval has no usable price.</summary>
public readonly record struct PriceInterval(DateTimeOffset Time, double? Value);

/// <summary>
/// One Amber price entity (feed-in or general) read once: the live state, the descriptor and the forecast intervals in source order.
/// Pure: parsing and the three views the optimizer needs (decision-log points, prompt summary, planner slots) live here, with no HTTP.
/// </summary>
public sealed class PriceSeries
{
    public PriceSeries(string state, string descriptor, bool hasAttributes, bool hasForecast, IReadOnlyList<PriceInterval> intervals)
    {
        State = state;
        Descriptor = descriptor;
        HasAttributes = hasAttributes;
        HasForecast = hasForecast;
        Intervals = intervals;
    }

    /// <summary>The entity state text ("unknown" when the payload has none).</summary>
    public string State { get; }
    /// <summary>Amber's price descriptor attribute ("spike", "high", "neutral", "low", "extremelyLow"...), or empty.</summary>
    public string Descriptor { get; }
    public bool HasAttributes { get; }
    /// <summary>True when the payload has a <c>forecast</c> attribute that is an array (it may be empty).</summary>
    public bool HasForecast { get; }
    public IReadOnlyList<PriceInterval> Intervals { get; }

    /// <summary>Amber flags a spike through the descriptor.</summary>
    public bool IsSpike => string.Equals(Descriptor, "spike", StringComparison.OrdinalIgnoreCase);

    /// <summary>The live price when the state is numeric (negative prices included).</summary>
    public double? LivePrice =>
        double.TryParse(State, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;

    /// <summary>Builds a series from a Home Assistant state payload (<c>api/states/{id}</c>).</summary>
    public static PriceSeries Parse(JsonElement state)
    {
        string text = state.ValueKind == JsonValueKind.Object && state.TryGetProperty("state", out var s) ? s.GetString() ?? "unknown" : "unknown";
        if (state.ValueKind != JsonValueKind.Object || !state.TryGetProperty("attributes", out var attrs) || attrs.ValueKind != JsonValueKind.Object)
            return new PriceSeries(text, "", false, false, Array.Empty<PriceInterval>());
        return ParseAttributes(text, attrs);
    }

    /// <summary>Builds a series from the attributes alone (the live state is unknown).</summary>
    public static PriceSeries ParseAttributes(JsonElement attributes) => ParseAttributes("unknown", attributes);

    private static PriceSeries ParseAttributes(string state, JsonElement attrs)
    {
        string descriptor = attrs.TryGetProperty("descriptor", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
        var intervals = new List<PriceInterval>();
        bool hasForecast = attrs.TryGetProperty("forecast", out var array) && array.ValueKind == JsonValueKind.Array;
        if (hasForecast)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("time", out var timeProp) || timeProp.ValueKind != JsonValueKind.String ||
                    !DateTimeOffset.TryParse(timeProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    continue;

                double? value = null;
                if (item.TryGetProperty("value", out var v))
                {
                    if (v.ValueKind == JsonValueKind.Number) value = v.GetDouble();
                    else if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) value = parsed;
                }

                intervals.Add(new PriceInterval(time, value));
            }
        }

        return new PriceSeries(state, descriptor, true, hasForecast, intervals);
    }

    /// <summary>
    /// Priced intervals from <paramref name="now"/> to <paramref name="hoursAhead"/> hours ahead with their lead time, oldest first;
    /// null when there is no forecast array. Intervals without a price are skipped.
    /// </summary>
    public List<ForecastPoint>? Points(DateTimeOffset now, int hoursAhead)
    {
        if (!HasForecast) return null;
        var points = new List<ForecastPoint>();
        foreach (var i in Intervals)
        {
            if (i.Value is not double price) continue;
            double lead = (i.Time - now).TotalMinutes;
            if (lead < 0 || lead > hoursAhead * 60) continue;
            points.Add(new ForecastPoint { Time = i.Time, LeadMinutes = Math.Round(lead, 1), Price = price });
        }

        return points.OrderBy(p => p.Time).ToList();
    }

    /// <summary>
    /// Slots for the export planner: intervals at or after <paramref name="now"/> up to the horizon, in source order (the scan stops at the
    /// first interval past the horizon). An interval without a price counts as 0. Empty when there is no forecast.
    /// </summary>
    public List<(DateTimeOffset Time, double Value)> PlannerSlots(DateTimeOffset now, int hoursAhead)
    {
        var cutoff = now.AddHours(hoursAhead);
        var slots = new List<(DateTimeOffset, double)>();
        foreach (var i in Intervals)
        {
            if (i.Time < now) continue;
            if (i.Time > cutoff) break;
            slots.Add((i.Time, i.Value ?? 0));
        }

        return slots;
    }

    /// <summary>
    /// The prompt's price line: the live price and descriptor, then the next <paramref name="hoursAhead"/> hours as 5-minute buckets for the
    /// next 30 minutes and 30-minute buckets after that (average, plus the maximum when it is at least $0.05 above the average).
    /// </summary>
    public string Compact(DateTimeOffset now, int hoursAhead)
    {
        string header = string.IsNullOrEmpty(Descriptor) ? $"Current=${State}" : $"Current=${State} ({Descriptor})";
        if (!HasAttributes) return $"Current=${State}";
        if (!HasForecast || Intervals.Count == 0) return header;

        var cutoff = now.AddHours(hoursAhead);
        var intervals = new List<(DateTimeOffset LocalTime, double Value)>();
        foreach (var i in Intervals)
        {
            if (i.Time < now.AddMinutes(-5)) continue;
            if (i.Time > cutoff) break;
            intervals.Add((i.Time.ToLocalTime(), i.Value ?? 0));
        }

        if (intervals.Count == 0) return $"Current=${State} ({Descriptor})";

        var fineCutoff = now.AddMinutes(30);
        var buckets = intervals
            .GroupBy(x =>
            {
                int bucketMinutes = x.LocalTime < fineCutoff ? 5 : 30;
                return new DateTime(x.LocalTime.Year, x.LocalTime.Month, x.LocalTime.Day, x.LocalTime.Hour, (x.LocalTime.Minute / bucketMinutes) * bucketMinutes, 0);
            })
            .Select(g =>
            {
                double avg = Math.Round(g.Average(x => x.Value), 3);
                double max = Math.Round(g.Max(x => x.Value), 3);
                string label = g.Key.ToString("HH:mm");
                return (max - avg) >= 0.05 ? $"{label}=avg${avg}/max${max}" : $"{label}=${avg}";
            });

        return $"{header} | Next {hoursAhead}h: [{string.Join(", ", buckets)}]";
    }
}

/// <summary>Reads Amber price entities from Home Assistant.</summary>
public interface IAmberAdapter
{
    /// <summary>One <c>api/states/{entityId}</c> call parsed into a <see cref="PriceSeries"/>. Throws when the call fails.</summary>
    Task<PriceSeries> ReadAsync(string entityId, CancellationToken ct);
}

public sealed class AmberAdapter(HttpClient http) : IAmberAdapter
{
    public async Task<PriceSeries> ReadAsync(string entityId, CancellationToken ct) =>
        PriceSeries.Parse(await http.GetFromJsonAsync<JsonElement>($"api/states/{entityId}", ct));
}

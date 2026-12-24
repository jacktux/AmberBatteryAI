using System.Globalization;

namespace AmberBatteryAI.Services;

/// <summary>
/// Tariffs with a premium sell window (for example Endeavour Energy N61: weekdays 16:00-20:00 from November to March)
/// pay more for the same energy. Before the window the battery should keep its energy for it, and, when
/// <see cref="Settings.ResellEnabled"/> is on, top up from the grid in the cheapest slots when solar will not fill it and the
/// difference pays after losses and wear.
/// </summary>
public static class PeakPrep
{
    /// <summary>Round trip: about 0.95 each way, the same assumption as the export planner.</summary>
    public const double Efficiency = 0.9;
    /// <summary>The forecast peak is trusted at this share when comparing with the live price.</summary>
    public const double PeakTrust = 0.95;
    /// <summary>The peak must beat the live 30-minute price by this much to hold for it.</summary>
    public const double HoldMarginDollars = 0.02;

    public record Settings(bool Enabled, double StartHour, double EndHour, bool WeekdaysOnly, int MonthFrom, int MonthTo,
        bool ResellEnabled, double Degradation, double MinMargin, bool PaceEnabled = false, double PaceEndMarginMinutes = 10)
    {
        public static Settings From(IConfiguration c) => new(
            c.GetValue("Optimizer:PeakPrepEnabled", false),
            c.GetValue("Optimizer:PeakWindowStartHour", 16.0),
            c.GetValue("Optimizer:PeakWindowEndHour", 20.0),
            c.GetValue("Optimizer:PeakWeekdaysOnly", true),
            c.GetValue("Optimizer:PeakMonthsFrom", 11),
            c.GetValue("Optimizer:PeakMonthsTo", 3),
            c.GetValue("Optimizer:PeakResellEnabled", false),
            Math.Max(0, c.GetValue("Optimizer:PeakResellDegradation", 0.05)),
            Math.Max(0, c.GetValue("Optimizer:PeakResellMinMargin", 0.01)),
            c.GetValue("Optimizer:PeakPaceEnabled", false),
            Math.Clamp(c.GetValue("Optimizer:PeakPaceEndMarginMinutes", 10.0), 0, 60));

        public bool Usable => Enabled && EndHour > StartHour;
    }

    public record Pace(int LimitWatts, string Text);

    /// <summary>
    /// Inside the premium window, the battery discharge limit that makes the surplus above the floor last until a few minutes
    /// before the window ends (so the battery reaches the floor just before then instead of being emptied early). Returns null
    /// when pacing does not apply: off, outside the window, in the last minutes, or nothing to sell. Pacing only lowers a
    /// limit; the caller never raises one with it. The limit covers the export plus the house load, like the export ramp.
    /// </summary>
    public static Pace? PaceLimit(DateTime now, Settings s, double surplusKwh, double? homeLoadWatts, double minWatts)
    {
        if (!s.Usable || !s.PaceEnabled || !IsActiveDay(now, s) || surplusKwh <= 0.2) return null;
        var start = now.Date.AddHours(s.StartHour);
        var end = now.Date.AddHours(s.EndHour);
        if (now < start || now >= end) return null;

        var target = end.AddMinutes(-s.PaceEndMarginMinutes);
        double hoursLeft = (target - now).TotalHours;
        if (hoursLeft < 10.0 / 60) return null;

        double exportKw = surplusKwh * 0.95 / hoursLeft;
        double load = homeLoadWatts is double h && double.IsFinite(h) ? Math.Max(0, h) : 0;
        int limit = (int)Math.Round(Math.Max(minWatts, exportKw * 1000 + load) / 100.0) * 100;
        return new Pace(limit, $"pacing the discharge limit to {limit} W so {surplusKwh.ToString("0.#", CultureInfo.InvariantCulture)} kWh above the floor lasts until {target:HH:mm}");
    }

    public static bool IsActiveDay(DateTime date, Settings s)
    {
        if (s.WeekdaysOnly && date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        int m = date.Month;
        return s.MonthFrom <= s.MonthTo ? m >= s.MonthFrom && m <= s.MonthTo : m >= s.MonthFrom || m <= s.MonthTo;
    }

    /// <param name="RawPrice">The forecast price before the bias discount (0 when no discount was applied).</param>
    public record Peak(DateTime WindowStart, DateTime WindowEnd, DateTime BestTime, double Price, double RawPrice = 0);

    /// <summary>
    /// Today's premium window and its best 30-minute average feed-in price, or null when it does not apply: off, not an active day,
    /// the window has started, or the forecast has no price in it.
    /// </summary>
    public static Peak? Find(DateTime now, Settings s, IReadOnlyList<PricePoint> feedInForecast, ForecastBiasReport? bias = null)
    {
        if (!s.Usable || !IsActiveDay(now, s)) return null;
        var start = now.Date.AddHours(s.StartHour);
        var end = now.Date.AddHours(s.EndHour);
        if (now >= start) return null;

        var raw = feedInForecast.Select(p => new ExportPricePlanner.Slot(p.Time, p.Price)).OrderBy(p => p.Time).ToList();
        // Forecast peaks have arrived lower than forecast; discount them by the measured overshoot (never raises a price).
        var slots = ForecastBiasAdjust.Apply(raw, new DateTimeOffset(now), bias);
        var smooth = ExportPricePlanner.Smooth(slots)
            .Where(p => p.Time.LocalDateTime >= start && p.Time.LocalDateTime < end)
            .ToList();
        if (smooth.Count == 0) return null;
        var best = smooth.MaxBy(p => p.Value)!;
        double rawBest = 0;
        if (bias is not null)
        {
            var rawSmooth = ExportPricePlanner.Smooth(raw).Where(p => p.Time == best.Time).ToList();
            if (rawSmooth.Count > 0 && rawSmooth[0].Value - best.Value > 0.0005) rawBest = Math.Round(rawSmooth[0].Value, 3);
        }

        return new Peak(start, end, best.Time.LocalDateTime, Math.Round(best.Value, 3), rawBest);
    }

    /// <summary>True when the battery should keep its energy for the peak instead of selling at the current price.</summary>
    public static bool ShouldHold(Peak? peak, double nowPrice30Min, double livePrice)
    {
        if (peak is null) return false;
        if (livePrice >= ExportPricePlanner.SpikeDollars) return false;
        return peak.Price * PeakTrust > nowPrice30Min + HoldMarginDollars;
    }

    public static string StatusText(Settings s, Peak? peak, DateTime now)
    {
        if (!s.Enabled) return "off";
        if (!IsActiveDay(now, s)) return "not an active day (outside the months or a weekend)";
        if (now >= now.Date.AddHours(s.StartHour)) return now < now.Date.AddHours(s.EndHour) ? "premium window is open: selling normally" : "premium window has finished for today";
        return peak is null
            ? "no premium window price in the forecast yet"
            : $"premium window {s.StartHour:0.#}:00-{s.EndHour:0.#}:00, best 30 minutes {peak.BestTime:HH:mm} at ${peak.Price.ToString("0.###", CultureInfo.InvariantCulture)}/kWh" +
              (peak.RawPrice > 0 ? $" (forecast ${peak.RawPrice.ToString("0.###", CultureInfo.InvariantCulture)} discounted by the measured forecast overshoot)" : "");
    }

    public record ResellInput(
        DateTime Now,
        double SocPercent,
        double CapacityKwh,
        double MaxImportStopSoc,
        double MaxImportPrice,
        IReadOnlyList<SocPlanner.SolarSlot> SolarSlots,
        double SolarConfidence,
        double DaytimeLoadKw,
        IReadOnlyList<PricePoint> BuyPrices,
        double? BuyNow,
        double PowerKw,
        double Tolerance,
        double HotWaterKwh = 0);

    public record ResellResult(GridBuyPlan Plan, DateTime? NextWindowStart);

    private static readonly TimeSpan Slot = TimeSpan.FromMinutes(30);
    private static string P(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static string K(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
    private static double Up(double price) => Math.Ceiling(Math.Round(price * 100, 6)) / 100;
    private static DateTime Floor30(DateTime t) => new(t.Ticks - t.Ticks % Slot.Ticks, t.Kind);

    /// <summary>
    /// Buys, before the premium window, only the energy solar will not supply to fill the battery, in the cheapest 30-minute slots
    /// whose price still leaves the minimum margin after round-trip losses and wear.
    /// </summary>
    public static ResellResult PlanResell(Settings s, Peak peak, ResellInput i)
    {
        ResellResult No(string why, DateTime? next = null) => new(GridBuyPlan.No("peak resell: " + why), next);

        if (!s.ResellEnabled) return No("off");
        if (i.CapacityKwh <= 0) return No("no battery size");

        double sell = peak.Price * PeakTrust;
        double ceiling = Math.Min(i.MaxImportPrice, sell * Efficiency - s.Degradation - s.MinMargin);
        if (ceiling <= 0)
            return No($"the peak ${P(peak.Price)} does not beat buying after losses (90%) and ${P(s.Degradation)} wear plus a ${P(s.MinMargin)} margin");

        double stored = i.SocPercent / 100 * i.CapacityKwh;
        double full = i.CapacityKwh * Math.Clamp(i.MaxImportStopSoc, 0, 100) / 100;
        double room = Math.Max(0, full - stored);
        double solar = i.SolarSlots.Where(x => x.Start >= Floor30(i.Now) && x.Start < peak.WindowStart)
            .Sum(x => Math.Max(0, x.Kw * 0.9 * i.SolarConfidence - i.DaytimeLoadKw) * 0.5);
        // Hot water heated before the window comes out of the battery, so the battery must be refilled by that much more.
        double hotWater = Math.Max(0, i.HotWaterKwh);
        double need = Math.Max(0, room + hotWater - solar);
        if (need <= 0.2)
            return No($"solar ({K(solar)} kWh net) is expected to fill the battery before {s.StartHour:0.#}:00");

        var buckets = i.BuyPrices
            .Select(p => (Start: Floor30(p.Time.LocalDateTime), p.Price))
            .Where(p => p.Start + Slot > i.Now && p.Start < peak.WindowStart)
            .GroupBy(p => p.Start)
            .Select(g => (Start: g.Key, Price: g.Average(x => x.Price)))
            .OrderBy(b => b.Start)
            .ToList();
        if (buckets.Count == 0) return No($"need {K(need)} kWh but there is no buy price forecast before the window");

        double perSlot = Math.Max(0.1, i.PowerKw) * 0.5 * LookAheadBuyPlanner.ChargeEfficiency;
        var chosen = new Dictionary<DateTime, double>();
        double left = need;
        foreach (var b in buckets.Where(b => b.Price <= ceiling).OrderBy(b => b.Price).ThenBy(b => b.Start))
        {
            if (left <= 0.001) break;
            double take = Math.Min(left, perSlot);
            chosen[b.Start] = take;
            left -= take;
        }

        string needText = $"need {K(need)} kWh to be full for the {s.StartHour:0.#}:00 window (room {K(room)} kWh{(hotWater > 0 ? $", hot water heating {K(hotWater)} kWh" : "")}, solar nets {K(solar)} kWh); sells at about ${P(peak.Price)} so buying is worth it up to ${P(ceiling)}";
        if (chosen.Count == 0)
            return No($"{needText}, but the cheapest slot before the window is ${P(buckets.Min(b => b.Price))}");

        var ordered = chosen.OrderBy(c => c.Key).ToList();
        string windowText = string.Join(", ", ordered.Select(c => c.Key.ToString("HH:mm")));
        double minPrice = ordered.Min(c => buckets.First(b => b.Start == c.Key).Price);
        DateTime? next = ordered.Select(c => c.Key).Where(t => t > i.Now).Cast<DateTime?>().FirstOrDefault();

        DateTime current = Floor30(i.Now);
        bool inWindow = chosen.ContainsKey(current);
        bool near = i.BuyNow is double n && n <= ceiling && n <= minPrice + Math.Max(0, i.Tolerance);
        if (!(inWindow || near) || i.BuyNow is not double buy || buy > ceiling)
        {
            string when = next is DateTime nx ? $"waiting for {nx:HH:mm} (cheapest slots {windowText}, from ${P(minPrice)})" : "waiting for a cheaper slot";
            return No($"{needText}; {when}", next);
        }

        double buyKwh = 0, windowMax = 0;
        if (inWindow)
        {
            for (var t = current; chosen.ContainsKey(t); t += Slot)
            {
                buyKwh += chosen[t];
                windowMax = Math.Max(windowMax, buckets.First(b => b.Start == t).Price);
            }
        }
        else { buyKwh = Math.Min(need, perSlot); windowMax = minPrice; }

        double maxStop = Math.Clamp(i.MaxImportStopSoc, 0, 100);
        if (i.SocPercent >= maxStop - GridBuyPlanner.MinRoomPoints)
            return No("the battery is already at its import limit");

        double target = Math.Min(maxStop, Math.Round(Math.Max(i.SocPercent + buyKwh / i.CapacityKwh * 100 + GridBuyPlanner.MarginPoints, i.SocPercent + 4), 0));
        double price = Math.Min(i.MaxImportPrice, Up(Math.Max(windowMax, buy)));
        return new ResellResult(
            new GridBuyPlan(true, price, target, need, $"peak resell: {needText}; buying now at ${P(buy)} (chosen slots {windowText}) to {K(target)}%"),
            next);
    }
}

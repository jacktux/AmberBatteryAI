using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class CyclePlannerTests
{
    private static readonly DateTime LocalNow = new(2025, 1, 15, 17, 0, 0, DateTimeKind.Local);
    private static readonly DateTimeOffset Now = new(2025, 1, 15, 17, 0, 0, TimeSpan.Zero);
    private static readonly PeakPrep.Settings NoPeak = new(false, 16, 20, true, 11, 3, false, 0.05, 0.01);
    private static readonly PeakPrep.Settings ResellPeak = new(true, 16, 20, false, 1, 12, true, 0.05, 0.01);

    private static CyclePlanInput Base() => new()
    {
        LocalNow = LocalNow, Now = Now, LocalNowOffset = Now, SocPercent = 60, CapacityKwh = 40, ConservePercent = 20,
        Settings = new PlannerSettings(40, 12, 0.6, 0.6, 1.0, 7),
        AvgLoadKw = 0.9, MorningLoadKw = 1.5, RemainingSolarKwh = 3,
        SolarSlots = Enumerable.Range(0, 12).Select(h => new SocPlanner.SolarSlot(LocalNow.Date.AddDays(1).AddHours(6 + h), h < 2 || h > 9 ? 0.5 : 4)).ToList(),
        TankC = 55, ImportPrice = 0.30, CarDraw = null, Delivery = new SolarDelivery.Result(1, 0, 0, false), HotWaterAlreadyFull = false,
        HotWaterKwhPerDegC = 0.12, HotWaterMinSoc = 35, HotWaterMarginKwh = 3,
        Reserve = new ReserveInput(false, false, 0, 0, false, null, 0.1, ExportPricePlanner.ExtremeSpikeDollars),
        FeedInSlots = Enumerable.Range(0, 6).Select(h => new ExportPricePlanner.Slot(Now.AddHours(h + 1), 0.10 + h * 0.02)).ToList(),
        LiveFeedIn = 0.12, ExportPowerKw = 5, ExportPriceHysteresis = 0.02, HomeLoadWatts = 800, MaxExportWatts = 5000, CoverHours = 0.5,
        Midday = new MiddayExport.Settings(0, 0, 10, 14), MiddayPenaltyActive = false, Peak = null, LaterCutoff = null, Bias = null,
        StopMarginPoints = 2, MinExportStopSoc = 20, MaxExportStopSoc = 95,
        LookAheadBuyEnabled = false,
        BuyPrices = Enumerable.Range(1, 10).Select(h => new PricePoint(Now.AddHours(h), h < 5 ? 0.30 : 0.04)).ToList(),
        CheapImportPrice = 0.10, StretchImportPrice = 0.15, MaxImportPrice = 0.25, MaxImportStopSoc = 100, ImportSocHysteresis = 5,
        Car = new EvStatus(null, null, EvPriority.NiceToHave, "nice to have", 60), EvPowerW = null, GridBuyPowerKw = 5, LookAheadTolerance = 0.01,
        PeakSettings = NoPeak, ForceOn = false, ForceTarget = 80, PreviousNextBuyWindow = null, Zone = TimeZoneInfo.Local
    };

    /// <summary>The worker's old inline path, rebuilt from the individual planners.</summary>
    private static GridBuyDecision Legacy(CyclePlanInput i, CyclePlan p)
    {
        bool floorKnown = p.Floor.Known && p.Floor.UsableForPlanning;
        double soc = i.SocPercent ?? 0, floorKwh = p.Floor.Kwh ?? 0;
        var plan = GridBuyPlan.No("not evaluated");
        DateTimeOffset? window = i.PreviousNextBuyWindow;
        bool changed = false;
        if (floorKnown && i.SocPercent is not null)
        {
            plan = GridBuyPlanner.Plan(new GridBuyInput(i.ImportPrice, soc, i.CapacityKwh, floorKwh, p.Solar.NetKwh, i.ConservePercent, i.CheapImportPrice,
                i.LookAheadBuyEnabled ? 0 : i.StretchImportPrice, i.MaxImportPrice, i.MaxImportStopSoc, i.Car.NeedKwh, i.Car.Priority));
            if (i.LookAheadBuyEnabled)
            {
                var look = LookAheadBuyPlanner.Plan(new LookAheadBuyInput(i.LocalNow, soc, i.CapacityKwh, floorKwh, i.ConservePercent, i.AvgLoadKw, i.Settings.DaytimeLoadKw,
                    i.MorningLoadKw, i.Settings.SolarConfidence, i.Settings.MorningSolarStartHour, i.SolarSlots, i.BuyPrices, i.ImportPrice, i.StretchImportPrice, i.MaxImportPrice,
                    i.MaxImportStopSoc, i.GridBuyPowerKw, i.LookAheadTolerance,
                    LookAheadBuyPlanner.CarShareKwh(i.Car.NeedKwh, i.Car.Priority, i.EvPowerW, p.Solar.NetKwh, soc / 100 * i.CapacityKwh, floorKwh)));
                if (!plan.Buy) plan = look.Plan;
                window = look.NextWindowStart is DateTime w ? new DateTimeOffset(w, i.Zone.GetUtcOffset(w)) : null;
            }
            else window = null;
            changed = true;
        }
        string peakReason = "";
        if (floorKnown && i.Peak is not null && i.PeakSettings.ResellEnabled)
        {
            var r = PeakPrep.PlanResell(i.PeakSettings, i.Peak, new PeakPrep.ResellInput(i.LocalNow, soc, i.CapacityKwh, i.MaxImportStopSoc, i.MaxImportPrice, i.SolarSlots,
                i.Settings.SolarConfidence, i.Settings.DaytimeLoadKw, i.BuyPrices, i.ImportPrice, i.GridBuyPowerKw, i.LookAheadTolerance));
            peakReason = r.Plan.Reason;
            if (!plan.Buy && r.Plan.Buy) plan = r.Plan;
            if (r.NextWindowStart is DateTime rw)
            {
                var o = new DateTimeOffset(rw, i.Zone.GetUtcOffset(rw));
                if (window is not DateTimeOffset cur || o < cur) { window = o; changed = true; }
            }
        }
        bool forceBuying = false, off = false;
        if (i.ForceOn)
        {
            var f = GridBuyPlanner.ForceCharge(soc, i.ForceTarget, i.MaxImportStopSoc, i.ImportPrice, i.MaxImportPrice);
            if (f.Plan.Buy) { plan = f.Plan; forceBuying = true; }
            else { if (!plan.Buy) plan = f.Plan; off = f.Plan.Reason.Contains("already at"); }
        }
        return new GridBuyDecision(plan, forceBuying, off, peakReason, window, changed);
    }

    private static void AssertEquivalent(CyclePlanInput i)
    {
        var plan = CyclePlanner.Plan(i);
        Assert.Equal(Legacy(i, plan), plan.GridBuy);
    }

    [Fact] public void Normal_Equivalent() => AssertEquivalent(Base());

    [Fact] public void CheapPrice_Buys_Equivalent()
    {
        var i = Base() with { ImportPrice = 0.05 };
        Assert.True(CyclePlanner.Plan(i).GridBuy.Plan.Buy);
        AssertEquivalent(i);
    }

    [Fact] public void Spike_Equivalent_AndNeverBuys()
    {
        var i = Base() with { ImportPrice = 3.0, LiveFeedIn = 3.0 };
        Assert.False(CyclePlanner.Plan(i).GridBuy.Plan.Buy);
        AssertEquivalent(i);
    }

    [Fact] public void LookAhead_Equivalent_AndMarksWindow()
    {
        var i = Base() with { LookAheadBuyEnabled = true };
        Assert.True(CyclePlanner.Plan(i).GridBuy.NextWindowChanged);
        AssertEquivalent(i);
        AssertEquivalent(i with { SocPercent = 25 });
        AssertEquivalent(i with { PreviousNextBuyWindow = Now.AddHours(-1) });
    }

    [Fact] public void PeakResell_Equivalent()
    {
        var peak = new PeakPrep.Peak(LocalNow.Date.AddHours(18), LocalNow.Date.AddHours(20), LocalNow.Date.AddHours(19), 0.60);
        var i = Base() with { PeakSettings = ResellPeak, Peak = peak, SocPercent = 30 };
        AssertEquivalent(i);
        AssertEquivalent(i with { LookAheadBuyEnabled = true });
        AssertEquivalent(i with { ImportPrice = 0.02, PreviousNextBuyWindow = Now.AddHours(10) });
        Assert.NotEmpty(CyclePlanner.Plan(i).GridBuy.PeakReason);
    }

    [Fact] public void ForceCharge_PrecedenceAndSwitch()
    {
        var i = Base() with { ForceOn = true, ForceTarget = 90, ImportPrice = 0.20 };
        var d = CyclePlanner.Plan(i).GridBuy;
        Assert.True(d.ForceBuying);
        Assert.Equal(90, d.Plan.TargetSocPercent);
        AssertEquivalent(i);
        AssertEquivalent(i with { ImportPrice = 0.05 });

        var done = i with { SocPercent = 90 };
        var dd = CyclePlanner.Plan(done).GridBuy;
        Assert.True(dd.TurnOffForceSwitch);
        Assert.False(dd.ForceBuying);
        AssertEquivalent(done);

        var expensive = i with { ImportPrice = 0.9 };
        Assert.False(CyclePlanner.Plan(expensive).GridBuy.TurnOffForceSwitch);
        AssertEquivalent(expensive);
        AssertEquivalent(i with { ImportPrice = null });
        AssertEquivalent(i with { MaxImportStopSoc = 70 });
    }

    [Fact] public void UnknownSoc_IsUnknownAndNotEvaluated()
    {
        var p = CyclePlanner.Plan(Base() with { SocPercent = null });
        Assert.Equal("unknown", p.Export.FloorKwh);
        Assert.Equal("unknown", p.Export.BestWindow);
        Assert.False(p.GridBuy.NextWindowChanged);
        Assert.Equal("not evaluated", p.GridBuy.Plan.Reason);
        Assert.False(p.HotWater.Ok);
    }

    [Fact] public void NormalDay_ExportStringsMatchFloor()
    {
        var i = Base();
        var p = CyclePlanner.Plan(i);
        Assert.Equal(p.Floor.Kwh!.Value.ToString("0.##"), p.Export.FloorKwh);
        Assert.Equal(p.Floor.SurplusKwh!.Value.ToString("0.##"), p.Export.SurplusKwh);
        Assert.Equal(ExportStop.From(p.Floor.FloorSoc, 2, 20, 95), p.ExportStop);
    }

    [Fact] public void HeatingReserveFeedsFloor_AndReserveTextInWindow()
    {
        var hot = CyclePlanner.Plan(Base() with { TankC = 40, SocPercent = 80 });
        var noHot = CyclePlanner.Plan(Base() with { TankC = null, SocPercent = 80 });
        Assert.True(hot.Floor.Kwh >= noHot.Floor.Kwh || hot.HotWater.ReserveKwh == 0);

        var kept = Base() with { SocPercent = 95, Reserve = new ReserveInput(true, true, 20, 1, false, null, 0.1, ExportPricePlanner.ExtremeSpikeDollars) };
        var p = CyclePlanner.Plan(kept);
        if (p.Reserve.TotalKwh > 0 && p.Export.BestWindow != "unknown")
            Assert.Contains("kWh above the floor because", p.Export.BestWindow);
    }

    [Fact] public void Deterministic()
    {
        var i = Base() with { LookAheadBuyEnabled = true, ForceOn = true };
        Assert.Equal(CyclePlanner.Plan(i).GridBuy, CyclePlanner.Plan(i).GridBuy);
        Assert.Equal(CyclePlanner.Plan(i).Export, CyclePlanner.Plan(i).Export);
    }

    [Fact] public void ExportFailureIsUnavailable()
    {
        var i = Base() with { FeedInSlots = null! };
        var p = CyclePlanner.Plan(i);
        Assert.Equal("unavailable", p.Export.BestWindow);
        Assert.Equal("unavailable", p.Export.SuggestedPrice);
    }
}

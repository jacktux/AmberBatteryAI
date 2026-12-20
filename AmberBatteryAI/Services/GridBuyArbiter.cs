using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>The force-charge plan plus whether the target is already reached (G2): the caller turns the switch off then, no string matching.</summary>
public sealed record ForcePlan(GridBuyPlan Plan, bool TargetReached);

public sealed record GridBuyArbiterInput(
    bool FloorKnown,
    bool ImportStopKnown,
    GridBuyInput Base,
    bool LookAheadEnabled,
    LookAheadBuyInput Look,
    PeakPrep.Settings PeakSettings,
    PeakPrep.Peak? Peak,
    PeakPrep.ResellInput Resell,
    bool ForceOn,
    double SocPercent,
    double ForceTarget,
    double MaxImportStopSoc,
    double? BuyNow,
    double MaxImportPrice,
    DateTimeOffset? PreviousNextWindow,
    TimeZoneInfo Zone)
{
    /// <summary>The base and look-ahead planners need a known floor and an import stop level.</summary>
    public bool Eligible => FloorKnown && ImportStopKnown;
}

/// <param name="Plan">The winning plan.</param>
/// <param name="ForceBuying">Force charge is the plan that buys.</param>
/// <param name="TurnOffForceSwitch">The force target is reached: the caller switches the helper off.</param>
/// <param name="PeakReason">The resell planner's reason, empty when it did not run.</param>
/// <param name="NextWindow">The next buy window, valid when <paramref name="NextWindowChanged"/>.</param>
/// <param name="NextWindowChanged">False when nothing evaluated a window, so the caller keeps its previous value.</param>
public sealed record GridBuyDecision(GridBuyPlan Plan, bool ForceBuying, bool TurnOffForceSwitch, string PeakReason, DateTimeOffset? NextWindow, bool NextWindowChanged);

/// <summary>
/// G1, G3: who gets to buy, in a fixed order. The base planner (cheap, stretch) goes first; the look-ahead and the peak resell
/// only fill in when nothing bought; force charge beats everything that is not already buying.
/// </summary>
public static class GridBuyArbiter
{
    private static DateTimeOffset Offset(DateTime local, TimeZoneInfo zone) => new(local, zone.GetUtcOffset(local));

    public static GridBuyDecision Decide(GridBuyArbiterInput i)
    {
        var plan = GridBuyPlan.No("not evaluated");
        DateTimeOffset? window = i.PreviousNextWindow;
        bool changed = false;

        if (i.Eligible)
        {
            plan = GridBuyPlanner.Plan(i.Base);
            if (i.LookAheadEnabled)
            {
                var look = LookAheadBuyPlanner.Plan(i.Look);
                if (!plan.Buy) plan = look.Plan;
                window = look.NextWindowStart is DateTime ws ? Offset(ws, i.Zone) : null;
            }
            else window = null;
            changed = true;
        }

        string peakReason = "";
        if (i.FloorKnown && i.Peak is not null && i.PeakSettings.ResellEnabled)
        {
            var resell = PeakPrep.PlanResell(i.PeakSettings, i.Peak, i.Resell);
            peakReason = resell.Plan.Reason;
            if (!plan.Buy && resell.Plan.Buy) plan = resell.Plan;
            if (resell.NextWindowStart is DateTime rw)
            {
                var rwo = Offset(rw, i.Zone);
                if (window is not DateTimeOffset cur || rwo < cur) { window = rwo; changed = true; }
            }
        }

        bool forceBuying = false, turnOff = false;
        if (i.ForceOn)
        {
            var force = GridBuyPlanner.ForceCharge(i.SocPercent, i.ForceTarget, i.MaxImportStopSoc, i.BuyNow, i.MaxImportPrice);
            if (force.Plan.Buy) { plan = force.Plan; forceBuying = true; }
            else
            {
                plan = plan.Buy ? plan : force.Plan;
                turnOff = force.TargetReached;
            }
        }

        return new GridBuyDecision(plan, forceBuying, turnOff, peakReason, window, changed);
    }
}

using System.Globalization;

namespace AmberBatteryAI.Services;

/// <param name="RefillKeepEnabled">The opt-in RefillKeepEnabled option.</param>
/// <param name="HasLaterCutoff">There is a later refill window to keep energy for.</param>
/// <param name="RoomKwh">Room in the battery tomorrow.</param>
/// <param name="TomorrowNetSolarKwh">Tomorrow's solar after the house load.</param>
/// <param name="NoLossSellEnabled">The no-loss sell option (default on).</param>
/// <param name="Bought">Grid energy bought recently, or null when it was not measured.</param>
/// <param name="LiveFeedIn">The live feed-in price.</param>
/// <param name="SpikePrice">A feed-in price at or above this always sells.</param>
public sealed record ReserveInput(
    bool RefillKeepEnabled,
    bool HasLaterCutoff,
    double RoomKwh,
    double TomorrowNetSolarKwh,
    bool NoLossSellEnabled,
    BoughtEnergy.Result? Bought,
    double? LiveFeedIn,
    double SpikePrice);

/// <summary>Energy kept above the floor and why (F6). <see cref="Note"/> explains the reserve; it is empty-safe when the reserve is zero.</summary>
public sealed record ReservePlan(double RefillKwh, double BoughtKwh, string Note)
{
    public const string RefillNote = "tomorrow's solar cannot fully refill the battery";
    public double TotalKwh => RefillKwh + BoughtKwh;
}

public static class ReservePlanner
{
    public static ReservePlan Plan(ReserveInput i)
    {
        double refill = !i.HasLaterCutoff || !i.RefillKeepEnabled ? 0 : RefillHorizon.KeepKwh(i.RoomKwh, i.TomorrowNetSolarKwh);
        string note = ReservePlan.RefillNote;
        double bought = 0;
        if (i.NoLossSellEnabled && i.Bought is { } b)
        {
            bought = BoughtEnergy.KeepKwh(b, i.LiveFeedIn, i.SpikePrice);
            if (bought > 0)
            {
                var c = CultureInfo.InvariantCulture;
                note = string.Create(c, $"{bought:0.#} kWh was bought from the grid at about ${b.AvgPrice:0.###} and the live feed-in ${i.LiveFeedIn:0.###} is below its break-even ${b.BreakEvenFeedIn():0.###}");
            }
            else bought = 0;
        }
        return new ReservePlan(refill, bought, note);
    }
}

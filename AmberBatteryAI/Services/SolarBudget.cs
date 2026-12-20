namespace AmberBatteryAI.Services;

/// <summary>
/// Solar still to come before 18:00 after the house load until then (F2). One formula for every caller; callers differ only in the
/// confidence they pass (hot water uses the raw option, the planners the clamped one) and in whether they scale the forecast.
/// </summary>
public sealed record SolarBudget(double RemainingKwh, double AvgLoadKw, double DaytimeLoadKw, double HoursTo18, double Confidence)
{
    /// <summary>The haircut for forecast error.</summary>
    public const double Haircut = 0.9;

    public static SolarBudget At(double remainingKwh, double avgLoadKw, double daytimeLoadKw, double hourOfDay, double confidence) =>
        new(remainingKwh, avgLoadKw, daytimeLoadKw, Math.Max(0, 18 - hourOfDay), confidence);

    /// <summary>Negative when the load until 18:00 outweighs the solar.</summary>
    public double NetKwh => RemainingKwh * Haircut * Confidence - Math.Max(AvgLoadKw, DaytimeLoadKw) * HoursTo18;

    /// <summary>The net energy, never below zero.</summary>
    public double NetKwhNotBelowZero => Math.Max(0, NetKwh);

    /// <summary>The same budget with the remaining forecast scaled by the share that actually arrived (clamped 0..1).</summary>
    public SolarBudget Scaled(double ratio) => this with { RemainingKwh = RemainingKwh * Math.Clamp(ratio, 0, 1) };
}

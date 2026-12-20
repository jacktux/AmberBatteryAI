using System.Globalization;

namespace AmberBatteryAI.Services;

internal static class PolicyText
{
    public static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>E9, A3: the mode is derived by code. The model's mode survives only as a hint.</summary>
public static class ModePolicy
{
    public const string Charge = "CHARGE", Discharge = "DISCHARGE", SelfConsume = "SELF CONSUME";

    public static bool Is(string? mode, string name) => string.Equals(mode?.Trim(), name, StringComparison.OrdinalIgnoreCase);

    /// <summary>While the look-ahead says HOLD the export price is above live, so the mode must not be DISCHARGE.</summary>
    public static (string? Mode, string? Note) ApplyHold(string? mode, bool hold) =>
        hold && Is(mode, Discharge)
            ? (SelfConsume, "mode DISCHARGE -> SELF CONSUME (look-ahead says HOLD for a better later window)")
            : (mode, null);
}

/// <summary>C1: every value that reaches Home Assistant is inside the configured limits.</summary>
public static class SafetyClamp
{
    public sealed record Limits(double MinExportPrice, double MaxExportPrice, double MinExportSoc, double MaxExportSoc, double MaxExportWatts,
        double MinImportPrice, double MaxImportPrice, double MinImportSoc, double MaxImportSoc, double MaxPowerWatts);

    public sealed record Values(double ExportPrice, double ExportStopSoc, double ExportLimit, double ImportPrice, double ImportStopSoc, double ImportLimit);

    public static (Values Safe, List<string> Notes) Apply(Values v, Limits l)
    {
        var safe = new Values(
            Math.Round(Math.Clamp(v.ExportPrice, l.MinExportPrice, l.MaxExportPrice), 3),
            Math.Round(Math.Clamp(v.ExportStopSoc, l.MinExportSoc, l.MaxExportSoc), 0),
            Math.Round(Math.Clamp(v.ExportLimit, 1000, Math.Max(1000, l.MaxExportWatts)), 0),
            Math.Round(Math.Clamp(v.ImportPrice, l.MinImportPrice, l.MaxImportPrice), 2),
            Math.Round(Math.Clamp(v.ImportStopSoc, l.MinImportSoc, l.MaxImportSoc), 0),
            Math.Round(Math.Clamp(v.ImportLimit, 1000, l.MaxPowerWatts), 0));
        var notes = new List<string>();
        void Note(string name, double before, double after, double tol)
        {
            if (Math.Abs(before - after) > tol) notes.Add($"{name} {PolicyText.F(before)} -> {PolicyText.F(after)} (limit)");
        }
        Note("export_price", v.ExportPrice, safe.ExportPrice, 0.0005);
        Note("export_stop_soc", v.ExportStopSoc, safe.ExportStopSoc, 0.5);
        Note("export_power_limit", v.ExportLimit, safe.ExportLimit, 0.5);
        Note("import_price", v.ImportPrice, safe.ImportPrice, 0.005);
        Note("import_stop_soc", v.ImportStopSoc, safe.ImportStopSoc, 0.5);
        Note("import_power_limit", v.ImportLimit, safe.ImportLimit, 0.5);
        return (safe, notes);
    }
}

/// <summary>F9, G5: CHARGE means grid charging; without it nothing should raise the import stop SOC, and a charge must be able to start.</summary>
public static class ImportPolicy
{
    public sealed record Result(string? Mode, double ImportStopSoc, List<string> Notes);

    public static Result Apply(string? mode, double importPrice, double importStopSoc, double? importNow, double socNow,
        double minImportSoc, double maxImportSoc, double? importMinStopSoc, double importSocHysteresis)
    {
        var notes = new List<string>();

        if (ModePolicy.Is(mode, ModePolicy.Charge) && importNow is double now && now > importPrice)
        {
            mode = ModePolicy.SelfConsume;
            notes.Add($"mode CHARGE -> SELF CONSUME (import price now ${PolicyText.F(now)} is above the import threshold ${PolicyText.F(importPrice)}, so no grid charging would start)");
            importStopSoc = Math.Round(Math.Clamp(socNow, minImportSoc, maxImportSoc), 0);
        }

        if (!ModePolicy.Is(mode, ModePolicy.Charge))
        {
            double idle = Math.Round(Math.Clamp(socNow, minImportSoc, maxImportSoc), 0);
            if (Math.Abs(idle - importStopSoc) > 0.5)
                notes.Add($"import_stop_soc {PolicyText.F(importStopSoc)} -> {PolicyText.F(idle)} (mode is not CHARGE, so no grid charging)");
            importStopSoc = idle;
        }

        if (ModePolicy.Is(mode, ModePolicy.Charge) && importMinStopSoc is double minStop && importStopSoc < minStop)
        {
            double requested = importStopSoc;
            importStopSoc = Math.Round(Math.Min(maxImportSoc, minStop), 0);
            notes.Add($"import_stop_soc {PolicyText.F(requested)} -> {PolicyText.F(importStopSoc)} (charging starts only below the stop SOC minus {PolicyText.F(importSocHysteresis)}%)");
        }
        return new Result(mode, importStopSoc, notes);
    }
}

/// <summary>H3: the code decides Full or not; the model's hot water answer only survives when the code agrees.</summary>
public static class HotWaterPolicy
{
    public sealed record Result(string? Option, string? Action, string? Note);

    public static Result Apply(string? option, bool fullOk, string detail)
    {
        if (fullOk && option != "Full")
            return new Result("Full", "Full", $"hot_water {option ?? "unset"} -> Full ({detail})");
        if (!fullOk && option == "Full")
            return new Result("Minimal", "Minimal", $"hot_water Full -> Minimal ({detail})");
        return new Result(option, null, null);
    }
}

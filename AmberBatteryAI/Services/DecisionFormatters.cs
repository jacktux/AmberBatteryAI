using System.Globalization;

namespace AmberBatteryAI.Services;

/// <summary>A4: the lever log the dashboard and the history show. Pure formatting of what the lever planner returned.</summary>
public static class LeverLogFormatter
{
    private static string F(double v) => PolicyText.F(v);

    public static AiLeverLog Build(AiAuthority authority, AiLevers? requested, LeverResult? result, bool applied, bool spike, LeverEnvelope? env,
        double codeStop, double appliedPrice, double appliedStop, double appliedLimit)
    {
        string authorityText = authority == AiAuthority.On ? "on" : "shadow";
        if (spike || result is null || env is null)
            return new AiLeverLog
            {
                Authority = authorityText,
                Requested = requested,
                Notes = new List<string> { spike ? "feed-in spike: levers not used" : "no look-ahead data: levers not used" },
                Summary = spike ? "Feed-in spike: levers not used." : "No look-ahead data: levers not used."
            };

        string codeStrategy = env.CodeHold ? "HOLD" : "SELL_NOW";
        double wouldStop = Math.Round(Math.Min(100.0, codeStop + result.ReservePoints), 0);
        string reason = string.IsNullOrWhiteSpace(requested?.Reason) ? "" : $" Reason: {requested!.Reason!.Trim()}";
        string? asked = LeverPlanner.Normalize(requested?.Strategy);
        bool kept = !result.Differs && asked is not null && asked != result.Strategy;
        string summary = kept
            ? $"AI asked for {asked} but the system kept {codeStrategy} (${F(env.CodeThreshold + env.PriceOffset)}).{reason}"
            : applied
            ? (result.Differs ? $"AI levers applied: {result.Strategy}, export from ${F(result.ExportPrice)} to {F(wouldStop)}% (look-ahead: {codeStrategy} ${F(env.CodeThreshold + env.PriceOffset)}).{reason}" : $"AI levers agree with the look-ahead ({codeStrategy}).{reason}")
            : (result.Differs ? $"Shadow: AI chose {result.Strategy}, export from ${F(result.ExportPrice)} to {F(wouldStop)}%; applied {codeStrategy}, ${F(appliedPrice)} to {F(appliedStop)}%.{reason}" : $"Shadow: AI agrees with the look-ahead ({codeStrategy}).{reason}");
        if (result.Notes.Count > 0) summary += " (" + string.Join("; ", result.Notes) + ")";

        return new AiLeverLog
        {
            Authority = authorityText,
            Requested = requested,
            Strategy = result.Strategy,
            ExportPrice = result.ExportPrice,
            ExportStopSoc = wouldStop,
            ExportPowerLimit = result.PowerLimitWatts ?? appliedLimit,
            CodeStrategy = codeStrategy,
            CodeExportPrice = env.CodeThreshold + env.PriceOffset,
            CodeExportStopSoc = Math.Round(codeStop, 0),
            Differs = result.Differs,
            Applied = applied,
            Notes = result.Notes,
            Summary = summary
        };
    }
}

/// <summary>A5: the model's reasoning can describe a plan the system did not apply, so a "[System] Applied..." note states what is in force.</summary>
public static class AppliedNote
{
    private static string F(double v) => PolicyText.F(v);

    public static string Append(string? reasoning, string? mode, double exportPrice, double exportStartSoc, double soc, string feedInState, bool hold, double? baseSoc = null)
    {
        string note;
        if (!double.TryParse(feedInState, NumberStyles.Float, CultureInfo.InvariantCulture, out double feedIn))
            note = $"Applied: {mode}. Export starts only when feed-in reaches ${F(exportPrice)}.";
        else if (feedIn >= exportPrice && soc > exportStartSoc)
            note = $"Applied: {mode}. Feed-in ${F(feedIn)} is at or above the export price ${F(exportPrice)}, so the export automation is exporting.";
        else if (feedIn < exportPrice)
            note = $"Applied: {mode}. Not exporting: feed-in ${F(feedIn)} is below the export price ${F(exportPrice)}{(hold ? " (look-ahead HOLD for a better later window)" : "")}. The battery only covers the house load.";
        else
            note = $"Applied: {mode}. Not exporting: SOC {F(soc)}% is not above the export start SOC {F(exportStartSoc)}%.";

        if (baseSoc is double b) note += $" Current base: {F(Math.Round(b, 1))}% SOC.";

        return string.IsNullOrWhiteSpace(reasoning) ? note : reasoning.TrimEnd() + "\n\n[System] " + note;
    }
}

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace AmberBatteryAI.Services;

/// <summary>The Home Assistant REST calls the optimizer makes. Tolerance rules are deliberately different per method; see each summary.</summary>
public interface IHomeAssistantClient
{
    /// <summary>The entity's state text ("unknown" when the payload has no state). Throws when the call fails.</summary>
    Task<string> GetStateAsync(string entityId, CancellationToken ct);

    /// <summary>State plus unit ("12 °C"). Never throws: any failure gives "unavailable".</summary>
    Task<string> GetStateWithUnitAsync(string entityId, CancellationToken ct);

    /// <summary>A helper's numeric value; the fallback when the read fails or the value is not a finite number &gt;= 0.</summary>
    Task<double> ReadHelperNumberAsync(string entityId, double fallback, CancellationToken ct);

    Task SetInputNumberAsync(string entityId, double value, CancellationToken ct);
    Task SetInputSelectAsync(string entityId, string option, CancellationToken ct);

    /// <summary>Calls <c>api/services/{domain}/{service}</c>. Throws when the call fails.</summary>
    Task CallServiceAsync(string domain, string service, object payload, CancellationToken ct);
}

public sealed class HomeAssistantClient(HttpClient http, ILogger logger) : IHomeAssistantClient
{
    public async Task<string> GetStateAsync(string entityId, CancellationToken ct)
    {
        var json = await http.GetFromJsonAsync<JsonElement>($"api/states/{entityId}", ct);
        if (!json.TryGetProperty("state", out var stateProp))
            return "unknown";
        return stateProp.GetString() ?? "unknown";
    }

    public async Task<string> GetStateWithUnitAsync(string entityId, CancellationToken ct)
    {
        try
        {
            var json = await http.GetFromJsonAsync<JsonElement>($"api/states/{entityId}", ct);
            string state = json.GetProperty("state").GetString() ?? "unknown";
            string unit = json.TryGetProperty("attributes", out var attrs) &&
                          attrs.TryGetProperty("unit_of_measurement", out var u)
                ? u.GetString() ?? ""
                : "";

            return string.IsNullOrEmpty(unit) ? state : $"{state} {unit}";
        }
        catch
        {
            return "unavailable";
        }
    }

    public async Task<double> ReadHelperNumberAsync(string entityId, double fallback, CancellationToken ct)
    {
        try
        {
            string value = await GetStateAsync(entityId, ct);
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed) && parsed >= 0)
                return parsed;

            logger.LogWarning("Helper {Entity} is '{Value}'; using {Fallback}.", entityId, value, fallback);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read helper {Entity}; using {Fallback}.", entityId, fallback);
        }

        return fallback;
    }

    public async Task SetInputNumberAsync(string entityId, double value, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entityId))
            throw new ArgumentException("Entity ID cannot be null or empty.", nameof(entityId));

        await CallServiceAsync("input_number", "set_value", new { entity_id = entityId, value }, ct);
    }

    public Task SetInputSelectAsync(string entityId, string option, CancellationToken ct) =>
        CallServiceAsync("input_select", "select_option", new { entity_id = entityId, option }, ct);

    public async Task CallServiceAsync(string domain, string service, object payload, CancellationToken ct)
    {
        var response = await http.PostAsJsonAsync($"api/services/{domain}/{service}", payload, ct);
        response.EnsureSuccessStatusCode();
    }
}

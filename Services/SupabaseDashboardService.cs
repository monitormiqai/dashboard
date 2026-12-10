using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;

namespace MiqaiDashboard.Services;

public sealed class SupabaseDashboardService(HttpClient http, IConfiguration configuration)
{
    private readonly string _baseUrl = configuration["Supabase:Url"]?.TrimEnd('/') ?? "";
    private readonly string _secretKey = configuration["Supabase:SecretKey"] ?? "";
    private readonly HashSet<long> _allowedDeviceIds = (configuration["Dashboard:AllowedDeviceIds"] ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(x => long.TryParse(x, out var id) ? id : -1)
        .Where(x => x > 0)
        .ToHashSet();

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public bool IsConfigured => Uri.TryCreate(_baseUrl, UriKind.Absolute, out _) && !string.IsNullOrWhiteSpace(_secretKey);

    public async Task<IReadOnlyList<DashboardDevice>> GetDevicesAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        if (_allowedDeviceIds.Count == 0) return [];
        var query = new Dictionary<string, string?>
        {
            ["select"] = "device_id,environment_id,status,environments(name,domain,clients(name))",
            ["device_id"] = $"in.({string.Join(',', _allowedDeviceIds.Order())})",
            ["order"] = "device_id.asc"
        };
        using var response = await SendAsync("devices", query, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(json);
        var result = new List<DashboardDevice>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var id = item.GetProperty("device_id").GetInt64();
            var environmentId = item.GetProperty("environment_id").GetString() ?? "";
            var status = item.TryGetProperty("status", out var statusValue) ? statusValue.GetString() ?? "UNKNOWN" : "UNKNOWN";
            var environment = item.TryGetProperty("environments", out var env) && env.ValueKind == JsonValueKind.Object ? env : default;
            var environmentName = environment.ValueKind == JsonValueKind.Object && environment.TryGetProperty("name", out var name) ? name.GetString() ?? "Ambiente" : "Ambiente";
            var domain = environment.ValueKind == JsonValueKind.Object && environment.TryGetProperty("domain", out var domainValue) ? domainValue.GetString() ?? "" : "";
            var clientName = "Cliente";
            if (environment.ValueKind == JsonValueKind.Object && environment.TryGetProperty("clients", out var client) && client.ValueKind == JsonValueKind.Object && client.TryGetProperty("name", out var cn))
                clientName = cn.GetString() ?? clientName;
            result.Add(new DashboardDevice(id, environmentId, environmentName, domain, clientName, status));
        }
        return result;
    }

    public async Task<DashboardReading?> GetLatestReadingAsync(long deviceId, CancellationToken cancellationToken)
    {
        EnsureAllowed(deviceId);
        var query = new Dictionary<string, string?>
        {
            ["select"] = "reading_id,device_id,measured_at,received_at,time_status,temperature,humidity,co2,co,pm1_0,pm25,pm4_0,pm10,voc_index,nox_index,dew_point,signal_strength,parameter_status,public_response",
            ["device_id"] = $"eq.{deviceId.ToString(CultureInfo.InvariantCulture)}",
            ["order"] = "received_at.desc",
            ["limit"] = "1"
        };
        using var response = await SendAsync("sensor_readings", query, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(json);
        var rows = document.RootElement;
        if (rows.GetArrayLength() == 0) return null;
        var row = rows[0];
        return new DashboardReading(
            ReadString(row, "reading_id"),
            deviceId,
            ReadDate(row, "measured_at"),
            ReadDate(row, "received_at"),
            ReadString(row, "time_status"),
            ReadNumber(row, "temperature"),
            ReadNumber(row, "humidity"),
            ReadNumber(row, "co2"),
            ReadNumber(row, "co"),
            ReadNumber(row, "pm1_0"),
            ReadNumber(row, "pm25"),
            ReadNumber(row, "pm4_0"),
            ReadNumber(row, "pm10"),
            ReadNumber(row, "voc_index"),
            ReadNumber(row, "nox_index"),
            ReadNumber(row, "dew_point"),
            ReadNumber(row, "signal_strength"),
            row.TryGetProperty("parameter_status", out var ps) ? ps.Clone() : null,
            row.TryGetProperty("public_response", out var pr) ? pr.Clone() : null);
    }

    private async Task<HttpResponseMessage> SendAsync(string table, Dictionary<string, string?> query, CancellationToken cancellationToken)
    {
        var url = QueryHelpers.AddQueryString($"{_baseUrl}/rest/v1/{table}", query);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("apikey", _secretKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secretKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured) throw new InvalidOperationException("Integração Supabase não configurada no servidor.");
    }

    private void EnsureAllowed(long deviceId)
    {
        EnsureConfigured();
        if (!_allowedDeviceIds.Contains(deviceId)) throw new KeyNotFoundException("Dispositivo não disponível no Dashboard.");
    }

    private static string? ReadString(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    private static DateTimeOffset? ReadDate(JsonElement row, string name) =>
        DateTimeOffset.TryParse(ReadString(row, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? value : null;

    private static double? ReadNumber(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;
}

public sealed record DashboardDevice(long DeviceId, string EnvironmentId, string EnvironmentName, string Domain, string ClientName, string Status);
public sealed record DashboardReading(
    string? ReadingId, long DeviceId, DateTimeOffset? MeasuredAt, DateTimeOffset? ReceivedAt, string? TimeStatus,
    double? Temperature, double? Humidity, double? Co2, double? Co, double? Pm1_0, double? Pm25, double? Pm4_0, double? Pm10,
    double? VocIndex, double? NoxIndex, double? DewPoint, double? SignalStrength, JsonElement? ParameterStatus, JsonElement? PublicResponse);

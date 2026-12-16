using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace MiqaiDashboard.Services;

public sealed class TrendsService(HttpClient http, IConfiguration configuration)
{
    private readonly string _baseUrl = configuration["Supabase:Url"]?.TrimEnd('/') ?? "";
    private readonly string _secretKey = configuration["Supabase:SecretKey"] ?? "";
    private readonly HashSet<long> _allowedDeviceIds = (configuration.GetSection("Dashboard:AllowedDeviceIds").Get<string[]>() ?? [])
        .Select(x => long.TryParse(x, out var id) ? id : -1).Where(id => id > 0).ToHashSet();

    private static readonly HashSet<string> Parameters = ["temperature", "humidity", "co2", "pm1_0", "pm25", "pm4_0", "pm10"];
    private const int PageSize = 1000;
    private const int MaxPoints = 240;

    public async Task<TrendResponse> GetAsync(long deviceId, string parameter, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        EnsureAllowed(deviceId);
        if (!Parameters.Contains(parameter)) throw new ArgumentException("Parâmetro não suportado.");
        if (to <= from || to - from > TimeSpan.FromDays(31)) throw new ArgumentException("Período inválido.");

        var duration = to - from;
        var bucketSeconds = Math.Max(60, (long)Math.Ceiling(duration.TotalSeconds / MaxPoints));
        var bucketTicks = TimeSpan.FromSeconds(bucketSeconds).Ticks;
        var buckets = new SortedDictionary<long, Bucket>();
        var values = new List<(DateTimeOffset At, double Value)>();
        var offset = 0;
        while (true)
        {
            var query = new Dictionary<string, string?>
            {
                ["select"] = $"measured_at,{parameter}",
                ["device_id"] = $"eq.{deviceId.ToString(CultureInfo.InvariantCulture)}",
                ["time_status"] = "eq.SYNCED",
                ["measured_at"] = $"gte.{from.UtcDateTime:O}",
                ["order"] = "measured_at.asc,reading_id.asc",
                ["limit"] = PageSize.ToString(CultureInfo.InvariantCulture)
            };
            query["and"] = $"(measured_at.lt.{to.UtcDateTime:O},{parameter}.not.is.null)";
            using var request = new HttpRequestMessage(HttpMethod.Get, QueryHelpers.AddQueryString($"{_baseUrl}/rest/v1/sensor_readings", query));
            request.Headers.Add("apikey", _secretKey);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secretKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("Range-Unit", "items");
            request.Headers.Range = new RangeHeaderValue(offset, offset + PageSize - 1);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var rows = doc.RootElement;
            foreach (var row in rows.EnumerateArray())
            {
                if (!row.TryGetProperty("measured_at", out var time) || !DateTimeOffset.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) continue;
                if (!row.TryGetProperty(parameter, out var reading) || reading.ValueKind != JsonValueKind.Number || !reading.TryGetDouble(out var value)) continue;
                values.Add((at, value));
                var index = (at.UtcTicks - from.UtcTicks) / bucketTicks;
                if (!buckets.TryGetValue(index, out var bucket)) buckets[index] = bucket = new Bucket();
                bucket.Add(at, value);
            }
            if (rows.GetArrayLength() < PageSize) break;
            offset += PageSize;
        }

        var intervalSeconds = values.Zip(values.Skip(1), (a, b) => (b.At - a.At).TotalSeconds)
            .Where(x => x > 0).Order().ToArray();
        var medianInterval = intervalSeconds.Length == 0 ? (double?)null :
            intervalSeconds.Length % 2 == 1 ? intervalSeconds[intervalSeconds.Length / 2] :
            (intervalSeconds[intervalSeconds.Length / 2 - 1] + intervalSeconds[intervalSeconds.Length / 2]) / 2d;
        var gapThreshold = Math.Max(120d, (medianInterval ?? 60d) * 2.5d);
        var points = new List<TrendPoint>();
        for (long i = 0; i <= (long)Math.Ceiling(duration.Ticks / (double)bucketTicks); i++)
        {
            var start = from.AddTicks(i * bucketTicks);
            if (buckets.TryGetValue(i, out var b))
                points.Add(new TrendPoint(start, b.Average, b.Minimum, b.Maximum, b.Count));
            else
                points.Add(new TrendPoint(start, null, null, null, 0));
        }
        var gaps = new List<TrendGap>();
        for (var i = 1; i < values.Count; i++)
        {
            var seconds = (values[i].At - values[i - 1].At).TotalSeconds;
            if (seconds > gapThreshold) gaps.Add(new TrendGap(values[i - 1].At, values[i].At, seconds));
        }
        var min = values.Count == 0 ? (double?)null : values.Min(x => x.Value);
        var max = values.Count == 0 ? (double?)null : values.Max(x => x.Value);
        var avg = values.Count == 0 ? (double?)null : values.Average(x => x.Value);
        var coverage = duration.TotalSeconds <= 0 ? 0 : Math.Min(100, values.Count * (medianInterval ?? 60d) / duration.TotalSeconds * 100d);
        return new TrendResponse(deviceId, parameter, from, to, values.Count, min, max, avg, medianInterval, coverage, bucketSeconds, points, gaps);
    }

    private void EnsureAllowed(long id)
    {
        if (!Uri.TryCreate(_baseUrl, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp) ||
            string.IsNullOrWhiteSpace(_secretKey)) throw new InvalidOperationException("Supabase não configurado no servidor.");
        if (!_allowedDeviceIds.Contains(id)) throw new KeyNotFoundException("Dispositivo não autorizado.");
    }

    private sealed class Bucket
    {
        public int Count { get; private set; }
        public double Sum { get; private set; }
        public double Minimum { get; private set; } = double.PositiveInfinity;
        public double Maximum { get; private set; } = double.NegativeInfinity;
        public double Average => Count == 0 ? 0 : Sum / Count;
        public void Add(DateTimeOffset at, double value)
        {
            Count++; Sum += value; Minimum = Math.Min(Minimum, value); Maximum = Math.Max(Maximum, value);
        }
    }
}

public sealed record TrendPoint(DateTimeOffset At, double? Average, double? Minimum, double? Maximum, int Count);
public sealed record TrendGap(DateTimeOffset From, DateTimeOffset To, double DurationSeconds);
public sealed record TrendResponse(long DeviceId, string Parameter, DateTimeOffset From, DateTimeOffset To,
    int ReadingCount, double? Minimum, double? Maximum, double? Average, double? MedianIntervalSeconds,
    double CoveragePercent, long BucketSeconds, IReadOnlyList<TrendPoint> Points, IReadOnlyList<TrendGap> Gaps);

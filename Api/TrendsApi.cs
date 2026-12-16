using MiqaiDashboard.Services;

namespace MiqaiDashboard.Api;

public static class TrendsApi
{
    public static IEndpointRouteBuilder MapTrendsApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/dashboard/devices/{deviceId:long}/trends",
            async (long deviceId, string parameter, DateTimeOffset from, DateTimeOffset to, TrendsService service, CancellationToken ct) =>
            {
                try { return Results.Ok(await service.GetAsync(deviceId, parameter, from, to, ct)); }
                catch (KeyNotFoundException) { return Results.NotFound(); }
                catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
                catch (InvalidOperationException) { return Results.Problem("Integração de dados ainda não configurada.", statusCode: 503); }
                catch (HttpRequestException) { return Results.Problem("Não foi possível consultar o histórico.", statusCode: 502); }
            }).AllowAnonymous();
        return endpoints;
    }
}

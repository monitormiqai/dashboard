using MiqaiDashboard.Services;

namespace MiqaiDashboard.Api;

public static class DashboardApi
{
    public static IEndpointRouteBuilder MapDashboardApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/dashboard").AllowAnonymous();

        group.MapGet("/devices", async (SupabaseDashboardService service, CancellationToken ct) =>
        {
            try { return Results.Ok(await service.GetDevicesAsync(ct)); }
            catch (InvalidOperationException) { return Results.Problem("Integração de dados ainda não configurada.", statusCode: 503); }
            catch (HttpRequestException) { return Results.Problem("Não foi possível consultar os dispositivos.", statusCode: 502); }
        });

        group.MapGet("/devices/{deviceId:long}/latest", async (long deviceId, SupabaseDashboardService service, CancellationToken ct) =>
        {
            try
            {
                var reading = await service.GetLatestReadingAsync(deviceId, ct);
                return reading is null ? Results.NotFound() : Results.Ok(reading);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (InvalidOperationException) { return Results.Problem("Integração de dados ainda não configurada.", statusCode: 503); }
            catch (HttpRequestException) { return Results.Problem("Não foi possível consultar a leitura.", statusCode: 502); }
        });

        return endpoints;
    }
}

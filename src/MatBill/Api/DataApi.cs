using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using MatBill.Data.Entities;
using MatBill.Services;
using MatBill.UiKit;
using Microsoft.AspNetCore.RateLimiting;

namespace MatBill.Api;

/// <summary>
/// The contract <c>data.tables</c> (docs/DATA-API.md; MatBi reads MatBill through it): tables, relationships and proposals under <c>/api/provides/data.tables</c>, read only.
/// The way in is the sign-in in the browser (<see cref="AppSignInService"/>), the key belongs to a client that may read data and nothing else (<see cref="ApiClient.CanReadData"/>).
/// </summary>
public static class DataApi
{
    public const string Root = "/api/provides/data.tables";

    /// <summary>A whole library is read page by page: more calls than the invoice requests need.</summary>
    private const string RatePolicy = "data";
    private const int PermitsPerMinute = 600;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Rows: a value that is missing is written as null, else the order of the columns would be lost.</summary>
    private static readonly JsonSerializerOptions RowJson = new(JsonSerializerDefaults.Web);

    public static void AddDataApi(this IServiceCollection services)
    {
        services.AddScoped<DataTableService>();
        services.Configure<RateLimiterOptions>(options => options.AddPolicy(RatePolicy, http => RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = PermitsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
    }

    public static void MapDataApi(this WebApplication app)
    {
        app.MapGet(Root + "/info", () => Results.Json(new { Contract = "data.tables", Versions = new[] { 1 }, App = new { Id = "matbill", Name = "MatBill", Version = AppVersion.Current } }, Json))
            .AllowAnonymous().RequireRateLimiting(AppApi.DeviceRatePolicy);
        AppApi.MapDeviceSignIn(app, Root + "/device", DeviceScope.Data);

        var api = app.MapGroup(Root + "/v1").AllowAnonymous().DisableAntiforgery().RequireRateLimiting(RatePolicy);
        api.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var clients = http.RequestServices.GetRequiredService<ApiClientService>();
            var client = await clients.ValidateAsync(ApiClientService.Presented(http.Request), http.Connection.RemoteIpAddress?.ToString(), http.RequestAborted);
            if (client is null || client.CanReadData && !await clients.IsStillAllowedAsync(client, http.RequestAborted))
            {
                http.Response.Headers.WWWAuthenticate = "Bearer";
                return AppApi.Error(401, "invalid_key", "The access has ended or the key is wrong. Connect again.");
            }

            if (!client.CanReadData)
            {
                return AppApi.Error(403, "data_not_allowed", "This API client may not read the tables.");
            }

            http.Items[nameof(ApiClient)] = client;
            try
            {
                return await next(context);
            }
            catch (ApiRequestException ex)
            {
                return AppApi.Error(ex.Status, ex.Code, ex.Message);
            }
        });
        api.MapGet("/schema", async (HttpContext http, DataTableService data, ApiClientService clients)
            => Results.Json(data.Schema(await clients.AllowedByAsync((ApiClient)http.Items[nameof(ApiClient)]!, http.RequestAborted)), Json));
        api.MapGet("/tables/{name}/rows", async (string name, int? take, string? since, string? cursor, DataTableService data, HttpContext http)
            => await data.RowsAsync(name, take, since, cursor, http.RequestAborted) is { } page ? Results.Json(page, RowJson) : AppApi.Error(404, "not_found", "There is no such table."));
        api.MapDelete("/access", async (HttpContext http, ApiClientService clients) =>
        {
            var client = (ApiClient)http.Items[nameof(ApiClient)]!;
            await clients.RevokeAsync(client, http.RequestAborted);
            return Results.NoContent();
        });

        app.Map(Root + "/{**rest}", () => AppApi.Error(404, "not_found", "There is no such call. See docs/DATA-API.md.")).AllowAnonymous();
    }
}

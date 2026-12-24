using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using MatBill.Data.Entities;
using MatBill.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;

namespace MatBill.Api;

/// <summary>
/// The API for apps under /api/app/v1: ThixBill opens MatBill as its library. The same key as /api/v1 ("Authorization: Bearer mbk_…") of a client with
/// the right <see cref="ApiClient.CanUseApp"/>; the same rate limit, JSON errors and no-store answers, every change made as the client. The JSON is
/// ThixBill's library format (camelCase, enums as their names). The logic is <see cref="AppLibraryService"/>. Described in docs/APP-API.md.
/// </summary>
public static class AppApi
{
    private const long MaxBodyBytes = 4 * 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>The rate limit of the sign-in of a device (anonymous): a few starts and polls a minute per caller address.</summary>
    public const string DeviceRatePolicy = "app-device";

    public static void AddAppApi(this IServiceCollection services)
    {
        services.AddScoped<AppLibraryService>();
        services.AddScoped<AppSignInService>();
        services.Configure<RateLimiterOptions>(options => options.AddPolicy(DeviceRatePolicy, http => RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
    }

    public static void MapAppApi(this WebApplication app)
    {
        MapDeviceSignIn(app, "/api/app/v1/device", DeviceScope.App);
        MapLibrary(app);
    }

    /// <summary>The sign-in of a device in the browser (docs/APP-API.md, "Signing in a device"): before there is a key, so without the key filter.</summary>
    /// <param name="scope">What the key may do that an administrator allows here.</param>
    internal static void MapDeviceSignIn(WebApplication app, string root, DeviceScope scope)
    {
        var device = app.MapGroup(root).AllowAnonymous().DisableAntiforgery().RequireRateLimiting(DeviceRatePolicy);
        device.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try
            {
                return await next(context);
            }
            catch (ApiRequestException ex)
            {
                return Error(ex.Status, ex.Code, ex.Message);
            }
            catch (JsonException ex)
            {
                return Error(400, "invalid_json", "The body is not valid JSON for this call: " + ex.Message);
            }
        });
        device.MapPost("/start", async (HttpContext http, AppSignInService devices)
            => Ok(await devices.StartAsync(await BodyAsync<DeviceStartInput>(http), scope, http.RequestAborted)));
        device.MapPost("/poll", async (HttpContext http, AppSignInService devices) =>
        {
            var result = await devices.PollAsync((await BodyAsync<DevicePollInput>(http)).DeviceCode, scope, http.RequestAborted);
            return result.State switch
            {
                DevicePollState.Granted => Ok(result.Answer!),
                DevicePollState.Waiting => Error(428, "authorization_pending", "The device is not allowed yet: an administrator has to confirm it in the browser."),
                DevicePollState.Denied => Error(400, "access_denied", "The sign-in was denied in MatBill."),
                _ => Error(400, "expired_token", "The sign-in has expired or is finished already. Start it again."),
            };
        });
        device.Map("/{**rest}", () => Error(404, "not_found", "There is no such call of the app API. See docs/APP-API.md."));
    }

    private static void MapLibrary(WebApplication app)
    {
        var api = app.MapGroup("/api/app/v1").AllowAnonymous().DisableAntiforgery().RequireRateLimiting(InvoiceRequestApi.RatePolicy);
        api.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var ip = http.Connection.RemoteIpAddress?.ToString();
            var client = await http.RequestServices.GetRequiredService<ApiClientService>().ValidateAsync(ApiClientService.Presented(http.Request), ip, http.RequestAborted);
            if (client is null)
            {
                http.Response.Headers.WWWAuthenticate = "Bearer";
                return Error(401, "invalid_key", "No valid API key. Send it as \"Authorization: Bearer mbk_…\".");
            }

            if (!client.CanUseApp)
            {
                return Error(403, "app_not_allowed", "This API client may not use the app API: switch on its right in MatBill › Einstellungen › API.");
            }

            http.Items[nameof(ApiClient)] = client;
            using var actor = http.RequestServices.GetRequiredService<ICurrentUser>().RunAs(null, "API: " + client.Name, UserRole.User);
            try
            {
                return await next(context);
            }
            catch (ApiRequestException ex)
            {
                return Error(ex.Status, ex.Code, ex.Message, ex.Problems, ex.Current);
            }
            catch (JsonException ex)
            {
                return Error(400, "invalid_json", "The body is not valid JSON for this call: " + ex.Message);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Error(413, "too_large", $"The body is larger than {MaxBodyBytes / 1024 / 1024} MB.");
            }
        });

        api.MapGet("/info", (HttpContext http, AppLibraryService library) => Ok(library.Info((ApiClient)http.Items[nameof(ApiClient)]!)));
        api.MapGet("/company", async (HttpContext http, AppLibraryService library) => Ok(await library.CompanyAsync(http.RequestAborted)));
        api.MapGet("/company/logo", async (HttpContext http, AppLibraryService library)
            => await library.LogoAsync(http.RequestAborted) is { } logo ? Results.File(logo.Bytes, logo.ContentType, "Logo" + logo.Extension) : Error(404, "not_found", "The company has no logo."));
        api.MapGet("/changes", async (HttpContext http, string? since, AppLibraryService library) => Ok(await library.ChangesAsync(since, http.RequestAborted)));

        api.MapPut("/customers/{id:guid}", async (Guid id, HttpContext http, AppLibraryService library)
            => Ok(await library.PutCustomerAsync(id, await BodyAsync<AppCustomer>(http), http.RequestAborted)));
        api.MapDelete("/customers/{id:guid}", async (Guid id, HttpContext http, AppLibraryService library) => await DoneAsync(library.DeleteCustomerAsync(id, http.RequestAborted)));
        api.MapPut("/products/{id:guid}", async (Guid id, HttpContext http, AppLibraryService library)
            => Ok(await library.PutProductAsync(id, await BodyAsync<AppProduct>(http), http.RequestAborted)));
        api.MapDelete("/products/{id:guid}", async (Guid id, HttpContext http, AppLibraryService library) => await DoneAsync(library.DeleteProductAsync(id, http.RequestAborted)));

        api.MapPut("/documents/{id:guid}", async (Guid id, HttpContext http, AppLibraryService library)
            => Ok(await library.PutDocumentAsync(id, await BodyAsync<AppDocument>(http), http.RequestAborted)));
        api.MapDelete("/documents/{id:guid}", async (Guid id, HttpContext http, AppLibraryService library) => await DoneAsync(library.DeleteDocumentAsync(id, http.RequestAborted)));
        api.MapPost("/documents/{id:guid}/issue", async (Guid id, HttpContext http, AppLibraryService library) => Ok(await library.IssueAsync(id, http.RequestAborted)));
        api.MapPost("/documents/{id:guid}/cancel", async (Guid id, HttpContext http, AppLibraryService library)
            => Ok(await library.CancelAsync(id, (await BodyAsync<AppCancelInput>(http, optional: true))?.Reason, http.RequestAborted)));
        api.MapPost("/documents/{id:guid}/payments", async (Guid id, HttpContext http, AppLibraryService library)
            => Ok(await library.AddPaymentAsync(id, await BodyAsync<AppPayment>(http), http.RequestAborted)));
        api.MapDelete("/documents/{id:guid}/payments/{paymentId:guid}", async (Guid id, Guid paymentId, HttpContext http, AppLibraryService library)
            => Ok(await library.RemovePaymentAsync(id, paymentId, http.RequestAborted)));
        api.MapPost("/documents/{id:guid}/status", async (Guid id, HttpContext http, AppLibraryService library)
            => Ok(await library.SetStatusAsync(id, (await BodyAsync<AppStatusInput>(http)).Status, http.RequestAborted)));
        api.MapPost("/documents/{id:guid}/invoice", async (Guid id, HttpContext http, AppLibraryService library) => Ok(await library.ToInvoiceAsync(id, http.RequestAborted)));
        api.MapPost("/documents/{id:guid}/sent", async (Guid id, HttpContext http, AppLibraryService library) => Ok(await library.MarkSentAsync(id, http.RequestAborted)));
        api.MapGet("/mail", (MailService mail) => Ok(AppLibraryService.MailStatus(mail)));
        api.MapPost("/documents/{id:guid}/mail", async (Guid id, HttpContext http, AppLibraryService library, MailService mail)
            => Ok(await library.SendMailAsync(id, await BodyAsync<AppMailInput>(http, optional: true) ?? new AppMailInput(null, null, null, null), mail, http.RequestAborted)));
        api.MapGet("/documents/{id:guid}/pdf", async (Guid id, HttpContext http, AppLibraryService library) =>
        {
            var (bytes, name) = await library.PdfAsync(id, http.RequestAborted);
            return Results.File(bytes, "application/pdf", name);
        });

        api.MapPut("/recurring/{id:guid}", async (Guid id, HttpContext http, AppLibraryService library)
            => Ok(await library.PutRecurringAsync(id, await BodyAsync<AppRecurring>(http), http.RequestAborted)));
        api.MapDelete("/recurring/{id:guid}", async (Guid id, HttpContext http, AppLibraryService library) => await DoneAsync(library.DeleteRecurringAsync(id, http.RequestAborted)));

        api.MapPut("/expenses/{id:guid}", async (Guid id, HttpContext http, AppLibraryService library)
            => Ok(await library.PutExpenseAsync(id, await BodyAsync<AppExpense>(http), http.RequestAborted)));
        api.MapDelete("/expenses/{id:guid}", async (Guid id, HttpContext http, AppLibraryService library) => await DoneAsync(library.DeleteExpenseAsync(id, http.RequestAborted)));
        api.MapPost("/expenses/{id:guid}/receipts", async (Guid id, HttpContext http, AppLibraryService library) =>
        {
            if (!http.Request.HasFormContentType)
            {
                return Error(400, "file_required", "Send the receipt as multipart/form-data with the field \"file\".");
            }

            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            return Ok(await library.AddReceiptAsync(id, form.Files.GetFile("file"), http.RequestAborted));
        });
        api.MapGet("/expenses/{id:guid}/receipts/{name}", async (Guid id, string name, HttpContext http, AppLibraryService library) =>
        {
            var (bytes, type, fileName) = await library.ReceiptAsync(id, name, http.RequestAborted);
            return Results.File(bytes, type, fileName);
        });

        // anything else under /api/app/v1 is a JSON 404, never the HTML error page
        api.Map("/{**rest}", () => Error(404, "not_found", "There is no such call of the app API. See docs/APP-API.md."));
    }

    private static IResult Ok(object value) => Results.Json(value, Json);

    private static async Task<IResult> DoneAsync(Task action)
    {
        await action;
        return Results.NoContent();
    }

    /// <summary>The JSON body of a call (at most <see cref="MaxBodyBytes"/>); an empty one is a 400 unless the call may go without.</summary>
    private static async Task<T> BodyAsync<T>(HttpContext http) where T : class => (await BodyAsync<T>(http, optional: false))!;

    private static async Task<T?> BodyAsync<T>(HttpContext http, bool optional) where T : class
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxBodyBytes;
        }

        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        if (buffer.Length == 0)
        {
            return optional ? null : throw new ApiRequestException(400, "invalid_json", "The body is empty.");
        }

        if (buffer.Length > MaxBodyBytes)
        {
            throw new ApiRequestException(413, "too_large", $"The body is larger than {MaxBodyBytes / 1024 / 1024} MB.");
        }

        buffer.Position = 0;
        return await JsonSerializer.DeserializeAsync<T>(buffer, Json, http.RequestAborted)
            ?? (optional ? null : throw new ApiRequestException(400, "invalid_json", "The body is empty."));
    }

    internal static IResult Error(int status, string code, string message, IReadOnlyList<string>? problems = null, object? current = null)
    {
        var body = new Dictionary<string, object?> { ["error"] = code, ["message"] = message };
        if (problems is { Count: > 0 })
        {
            body["problems"] = problems;
        }

        if (current is not null)
        {
            body["current"] = current;
        }

        return Results.Json(body, Json, statusCode: status);
    }
}

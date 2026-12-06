using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatBill.Tests.Integration;

/// <summary>
/// The sign-in of a device in the browser (docs/APP-API.md "Signing in a device"): ThixBill starts it without a key, an administrator allows it on
/// /Admin/Api/Link, the app gets the key of a client with the app right once; denied, expired and unknown codes; a new sign-in of the same computer
/// replaces its client; only administrators confirm.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class DeviceSignInTests : IClassFixture<AppFixture>
{
    private readonly AppFixture _app;

    public DeviceSignInTests(AppFixture app) => _app = app;

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private async Task<(string DeviceCode, string UserCode, string Url)> StartAsync(HttpClient http, string device)
    {
        var started = await http.PostAsJsonAsync("/api/app/v1/device/start", new { client = "thixbill", deviceName = device });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var body = await JsonAsync(started);
        Assert.Equal(AppSignInService.Interval, body.GetProperty("interval").GetInt32());
        Assert.Equal(AppSignInService.ExpiresInSeconds, body.GetProperty("expiresIn").GetInt32());
        return (body.GetProperty("deviceCode").GetString()!, body.GetProperty("userCode").GetString()!, body.GetProperty("verificationUrl").GetString()!);
    }

    private static Task<HttpResponseMessage> PollAsync(HttpClient http, string deviceCode)
        => http.PostAsJsonAsync("/api/app/v1/device/poll", new { deviceCode });

    private async Task<HttpClient> AdminAsync()
    {
        await _app.EnsureAdminAsync();
        var admin = _app.NewClient();
        await AppFixture.LoginAsync(admin, "admin@example.com", "Start12345");
        return admin;
    }

    private static Task<HttpResponseMessage> DecideAsync(HttpClient admin, string userCode, string handler)
        => AppFixture.PostFormAsync(admin, "/Admin/Api/Link?code=" + Uri.EscapeDataString(userCode), new Dictionary<string, string> { ["Code"] = userCode },
            "/Admin/Api/Link?handler=" + handler);

    [DatabaseFact]
    public async Task An_allowed_device_gets_a_key_for_the_app_api_once()
    {
        using var admin = await AdminAsync();
        using var app = _app.NewClient();
        var device = "PC-" + Guid.NewGuid().ToString("N")[..6];
        var (deviceCode, userCode, url) = await StartAsync(app, device);
        Assert.Matches("^[A-Z]{4}-[0-9]{4}$", userCode);
        Assert.EndsWith("/Admin/Api/Link?code=" + userCode, url);

        var waiting = await PollAsync(app, deviceCode);
        Assert.Equal((HttpStatusCode)428, waiting.StatusCode);
        Assert.Equal("authorization_pending", (await JsonAsync(waiting)).GetProperty("error").GetString());

        // the confirm page shows what asks; the code may be typed in small letters without the dash
        var page = await AppFixture.TextAsync(admin, "/Admin/Api/Link?code=" + userCode.Replace("-", "").ToLowerInvariant());
        Assert.Contains("ThixBill erlauben?", page);
        Assert.Contains(device, page);
        Assert.Contains(userCode, page);

        var allowed = await DecideAsync(admin, userCode, "Allow");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains($"ThixBill · {device} ist verbunden.", await AppFixture.TextAsync(allowed));

        var granted = await PollAsync(app, deviceCode);
        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        var token = await JsonAsync(granted);
        var key = token.GetProperty("token").GetString()!;
        Assert.StartsWith(ApiClientService.Prefix, key);
        Assert.False(string.IsNullOrEmpty(token.GetProperty("accountName").GetString()));

        // once only
        var again = await PollAsync(app, deviceCode);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Equal("expired_token", (await JsonAsync(again)).GetProperty("error").GetString());

        using var library = _app.NewClient();
        library.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Assert.Equal(HttpStatusCode.OK, (await library.GetAsync("/api/app/v1/info")).StatusCode);

        var client = await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().ApiClient.AsNoTracking().SingleAsync(c => c.DeviceName == device));
        Assert.Equal("thixbill", client.App);
        Assert.Equal($"ThixBill · {device}", client.Name);
        Assert.True(client.CanUseApp);
        Assert.False(client.CanCreate || client.CanRead || client.CanIssue);
        Assert.Contains("Gerät", await AppFixture.TextAsync(admin, "/Admin/Api?q=" + device));
    }

    [DatabaseFact]
    public async Task Signing_in_again_replaces_the_client_of_the_same_computer()
    {
        using var admin = await AdminAsync();
        using var app = _app.NewClient();
        var device = "PC-" + Guid.NewGuid().ToString("N")[..6];
        var keys = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var (deviceCode, userCode, _) = await StartAsync(app, device);
            await DecideAsync(admin, userCode, "Allow");
            keys.Add((await JsonAsync(await PollAsync(app, deviceCode))).GetProperty("token").GetString()!);
        }

        using var old = _app.NewClient();
        old.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", keys[0]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/api/app/v1/info")).StatusCode);
        using var current = _app.NewClient();
        current.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", keys[1]);
        Assert.Equal(HttpStatusCode.OK, (await current.GetAsync("/api/app/v1/info")).StatusCode);

        var active = await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().ApiClient.CountAsync(c => c.DeviceName == device && c.RevokedDate == null));
        Assert.Equal(1, active);
    }

    [DatabaseFact]
    public async Task A_denied_or_unknown_sign_in_gives_no_key()
    {
        using var admin = await AdminAsync();
        using var app = _app.NewClient();
        var (deviceCode, userCode, _) = await StartAsync(app, "PC-NEIN");

        var denied = await DecideAsync(admin, userCode, "Deny");
        Assert.Contains("wurde abgelehnt", await AppFixture.TextAsync(denied));
        var polled = await PollAsync(app, deviceCode);
        Assert.Equal(HttpStatusCode.BadRequest, polled.StatusCode);
        Assert.Equal("access_denied", (await JsonAsync(polled)).GetProperty("error").GetString());

        // decided already: the page asks for a code again
        Assert.Contains("Mit diesem Code wartet kein Gerät", await AppFixture.TextAsync(admin, "/Admin/Api/Link?code=" + userCode));
        Assert.Equal("expired_token", (await JsonAsync(await PollAsync(app, "unbekannt"))).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await app.PostAsync("/api/app/v1/device/poll", new StringContent(""))).StatusCode);
    }

    [DatabaseFact]
    public async Task An_expired_sign_in_is_gone()
    {
        using var admin = await AdminAsync();
        using var app = _app.NewClient();
        var (deviceCode, userCode, _) = await StartAsync(app, "PC-ALT");
        await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().DeviceLink.Where(d => d.UserCode == userCode)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ExpiresDate, DateTime.UtcNow.AddMinutes(-1))));

        Assert.Contains("Mit diesem Code wartet kein Gerät", await AppFixture.TextAsync(admin, "/Admin/Api/Link?code=" + userCode));
        Assert.Equal("expired_token", (await JsonAsync(await PollAsync(app, deviceCode))).GetProperty("error").GetString());
    }

    [DatabaseFact]
    public async Task Only_administrators_confirm_a_device()
    {
        await _app.EnsureAdminAsync();
        var email = $"buero-{Guid.NewGuid():N}"[..14] + "@example.com";
        await _app.CreateUserAsync(email, "Start12345", UserRole.User);
        using var user = _app.NewClient();
        await AppFixture.LoginAsync(user, email, "Start12345");
        using var app = _app.NewClient();
        var (_, userCode, _) = await StartAsync(app, "PC-BUERO");

        var page = await user.GetAsync("/Admin/Api/Link?code=" + userCode);
        Assert.NotEqual(HttpStatusCode.OK, page.StatusCode);

        // signed out: the sign-in comes first and keeps the address with the code
        using var anonymous = _app.NewClient();
        var login = await anonymous.GetAsync("/Admin/Api/Link?code=" + userCode);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Contains("ReturnUrl=" + Uri.EscapeDataString("/Admin/Api/Link?code=" + userCode), login.Headers.Location!.ToString());
    }
}

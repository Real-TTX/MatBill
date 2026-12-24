using System.Security.Cryptography;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Localization;
using Microsoft.EntityFrameworkCore;

namespace MatBill.Services;

/// <summary>What a device gets when it starts its sign-in (the answer of <c>POST /api/app/v1/device/start</c>).</summary>
public sealed record DeviceStartAnswer(string DeviceCode, string UserCode, string VerificationUrl, int Interval, int ExpiresIn);

/// <summary>The body of <c>POST /api/app/v1/device/start</c>.</summary>
public sealed record DeviceStartInput(string? Client, string? DeviceName);

/// <summary>The body of <c>POST /api/app/v1/device/poll</c>.</summary>
public sealed record DevicePollInput(string? DeviceCode);

/// <summary>The answer of <c>POST /api/app/v1/device/poll</c> once an administrator allowed the device: its key (<c>mbk_…</c>) and who allowed it.</summary>
public sealed record DeviceTokenAnswer(string Token, string AccountName);

/// <summary>A sign-in that waits for an administrator, as the confirm page shows it.</summary>
public sealed record DeviceRequest(string UserCode, string App, string AppName, string DeviceName, DateTime ExpiresDate, DeviceScope Scope);

/// <summary>What polling gives: still waiting, the key (once), denied, or nothing more (expired, unknown, fetched already).</summary>
public enum DevicePollState
{
    Waiting,
    Granted,
    Denied,
    Gone,
}

public sealed record DevicePollResult(DevicePollState State, DeviceTokenAnswer? Answer = null);

/// <summary>What became of the decision on the confirm page.</summary>
public enum DeviceDecision
{
    Allowed,
    Denied,

    /// <summary>The code waits for nobody (unknown, expired, decided already).</summary>
    Unknown,

    /// <summary>There are <see cref="AppSignInService.MaxDevices"/> connected devices already.</summary>
    TooMany,
}

/// <summary>
/// The sign-in of a device in the browser (RFC 8628 in short, docs/APP-API.md "Signing in a device"), so that an app such as ThixBill never needs a key
/// copied by hand: the app starts it and shows a code, an administrator opens the confirm page (behind the normal sign-in), compares the code and allows
/// it; the app, polling with its secret device code, then gets the key of a new <see cref="ApiClient"/> once. That client has the app right only
/// (<see cref="ApiClient.CanUseApp"/>), is marked with the app and the device and is listed under Einstellungen › API, where it is revoked like any other.
/// A new sign-in of the same app on the same device revokes the client it had. Only the hashes of the device code and of the key are kept.
/// </summary>
public sealed class AppSignInService(MbDbContext db, ApiClientService clients, PublicUrl urls, ActivityLogger log, TimeProvider clock, ILogger<AppSignInService> logger)
{
    /// <summary>Seconds the app waits between two polls.</summary>
    public const int Interval = 5;

    /// <summary>Seconds a sign-in waits for its administrator.</summary>
    public const int ExpiresInSeconds = 600;

    /// <summary>Devices that may be connected at a time.</summary>
    public const int MaxDevices = 50;

    /// <summary>The address of the confirm page.</summary>
    public const string ConfirmPath = "/Admin/Api/Link";

    // no 0/O, 1/I/L: what a person reads off a screen and types
    private const string Letters = "ABCDEFGHJKMNPQRSTUVWXYZ";

    /// <summary>The names of the apps MatBill knows; any other app is shown as it calls itself.</summary>
    private static readonly Dictionary<string, string> AppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["thixbill"] = "ThixBill",
        ["matbi"] = "MatBi",
    };

    /// <summary>How an app is named on the pages ("thixbill" is "ThixBill").</summary>
    public static string AppName(string? app)
        => string.IsNullOrEmpty(app) ? "" : AppNames.TryGetValue(app, out var name) ? name : app;

    /// <summary>A code as the person may type it (<c>wxyz1234</c>, <c>WXYZ 1234</c>) in its stored form <c>WXYZ-1234</c>.</summary>
    public static string NormalizeUserCode(string? code)
    {
        var clean = new string((code ?? "").Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return clean.Length == 8 ? $"{clean[..4]}-{clean[4..]}" : clean;
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>Starts the sign-in of a device; expired sign-ins are cleared away on the way.</summary>
    public async Task<DeviceStartAnswer> StartAsync(DeviceStartInput input, DeviceScope scope, CancellationToken ct = default)
    {
        var now = Now;
        await db.DeviceLink.Where(d => d.ExpiresDate < now).ExecuteDeleteAsync(ct);

        var deviceCode = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string userCode;
        do
        {
            var letters = new string(Enumerable.Range(0, 4).Select(_ => Letters[RandomNumberGenerator.GetInt32(Letters.Length)]).ToArray());
            userCode = $"{letters}-{RandomNumberGenerator.GetInt32(10000):D4}";
        }
        while (await db.DeviceLink.AnyAsync(d => d.UserCode == userCode, ct));

        db.DeviceLink.Add(new DeviceLink
        {
            DeviceCodeHash = ApiClientService.Hash(deviceCode),
            UserCode = userCode,
            App = Clean(input.Client, 40) is { Length: > 0 } app ? app.ToLowerInvariant() : "app",
            DeviceName = Clean(input.DeviceName, 120) is { Length: > 0 } device ? device : "?",
            ExpiresDate = now.AddSeconds(ExpiresInSeconds),
            State = DeviceLinkState.Pending,
            Scope = scope,
        });
        await db.SaveChangesAsync(ct);

        var url = urls.Absolute($"{ConfirmPath}?code={Uri.EscapeDataString(userCode)}");
        return new DeviceStartAnswer(deviceCode, userCode, url, Interval, ExpiresInSeconds);
    }

    /// <summary>
    /// The app asks whether an administrator decided. Allowed: a client is made and its key given this once (the link is used up in the same step, so two
    /// polls at the same moment cannot both get one). An earlier client of the same app on the same device is revoked: signing in again replaces it.
    /// </summary>
    public async Task<DevicePollResult> PollAsync(string? deviceCode, DeviceScope scope, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(deviceCode) || deviceCode.Length > 200)
        {
            return new DevicePollResult(DevicePollState.Gone);
        }

        var now = Now;
        var hash = ApiClientService.Hash(deviceCode);
        var link = await db.DeviceLink.AsNoTracking().FirstOrDefaultAsync(d => d.DeviceCodeHash == hash && d.Scope == scope, ct);
        if (link is null || link.State == DeviceLinkState.Done || (link.ExpiresDate <= now && link.State != DeviceLinkState.Denied))
        {
            return new DevicePollResult(DevicePollState.Gone);
        }

        switch (link.State)
        {
            case DeviceLinkState.Pending:
                return new DevicePollResult(DevicePollState.Waiting);
            case DeviceLinkState.Denied:
                return new DevicePollResult(DevicePollState.Denied);
        }

        var claimed = await db.DeviceLink.Where(d => d.Id == link.Id && d.State == DeviceLinkState.Approved)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, DeviceLinkState.Done).SetProperty(d => d.UpdateDate, now), ct);
        var admin = claimed == 1 ? await db.User.AsNoTracking().FirstOrDefaultAsync(u => u.Id == link.DecidedByUserId && u.IsActive, ct) : null;
        if (admin is null)
        {
            return new DevicePollResult(DevicePollState.Gone);
        }

        var data = link.Scope == DeviceScope.Data;
        var replaced = await db.ApiClient.Where(c => c.App == link.App && c.DeviceName == link.DeviceName && c.CanReadData == data && c.RevokedDate == null).ToListAsync(ct);
        foreach (var old in replaced)
        {
            old.RevokedDate = now;
        }

        var name = $"{AppName(link.App)} · {link.DeviceName}";
        var (client, key) = await clients.CreateAsync(name.Length > 100 ? name[..100] : name, canCreate: false, canRead: false, canIssue: false,
            numberPattern: null, canUseApp: !data, ct: ct);
        client.App = link.App;
        client.DeviceName = link.DeviceName;
        client.CreateUserId = admin.Id;
        client.AllowedByUserId = admin.Id;
        client.CanReadData = data;
        await db.SaveChangesAsync(ct);

        logger.LogInformation("{App} on {Device} was connected, allowed by user {UserId}", link.App, link.DeviceName, admin.Id);
        return new DevicePollResult(DevicePollState.Granted, new DeviceTokenAnswer(key, string.IsNullOrWhiteSpace(admin.DisplayName) ? admin.Email : admin.DisplayName));
    }

    /// <summary>The sign-in that waits under this code (case and dash do not matter); null when there is none or it expired.</summary>
    public async Task<DeviceRequest?> FindAsync(string? userCode, CancellationToken ct = default)
    {
        var code = NormalizeUserCode(userCode);
        if (code.Length != 9)
        {
            return null;
        }

        var now = Now;
        var link = await db.DeviceLink.AsNoTracking()
            .FirstOrDefaultAsync(d => d.UserCode == code && d.State == DeviceLinkState.Pending && d.ExpiresDate > now, ct);
        return link is null ? null : new DeviceRequest(link.UserCode, link.App, AppName(link.App), link.DeviceName, link.ExpiresDate, link.Scope);
    }

    /// <summary>An administrator allows (or denies) the device that shows this code.</summary>
    public async Task<DeviceDecision> DecideAsync(long userId, string? userCode, bool allow, CancellationToken ct = default)
    {
        var code = NormalizeUserCode(userCode);
        var now = Now;
        var link = code.Length != 9 ? null : await db.DeviceLink
            .FirstOrDefaultAsync(d => d.UserCode == code && d.State == DeviceLinkState.Pending && d.ExpiresDate > now, ct);
        if (link is null)
        {
            return DeviceDecision.Unknown;
        }

        // the same app on the same device replaces its earlier client, so it does not count
        if (allow && await db.ApiClient.CountAsync(c => c.App != null && c.RevokedDate == null
                && !(c.App == link.App && c.DeviceName == link.DeviceName && c.CanReadData == (link.Scope == DeviceScope.Data)), ct) >= MaxDevices)
        {
            return DeviceDecision.TooMany;
        }

        link.State = allow ? DeviceLinkState.Approved : DeviceLinkState.Denied;
        link.DecidedByUserId = userId;
        await db.SaveChangesAsync(ct);
        var name = $"{AppName(link.App)} · {link.DeviceName}";
        await log.LogAsync(Text.T(allow ? "Api.Link.Log.Allowed" : "Api.Link.Log.Denied"), nameof(DeviceLink), link.Id, name);
        return allow ? DeviceDecision.Allowed : DeviceDecision.Denied;
    }

    /// <summary>Without control characters, trimmed and cut to <paramref name="max"/> characters.</summary>
    private static string Clean(string? text, int max)
    {
        var value = new string((text ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return value.Length > max ? value[..max].TrimEnd() : value;
    }
}

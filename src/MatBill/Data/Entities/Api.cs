namespace MatBill.Data.Entities;

/// <summary>
/// Another program that may ask for invoices through the API (<c>/api/v1</c>), for example Matmon.Cloud that bills its partners. It authenticates with a key
/// ("mbk_" and 43 random characters) that is shown once when it is made; the database keeps its SHA-256 only. A client is never deleted, only revoked: its
/// invoices keep pointing to it, so their origin stays visible.
/// </summary>
public class ApiClient : AuditedEntity
{
    /// <summary>Who asks ("Matmon"): shown on the invoices it requested.</summary>
    public string Name { get; set; } = "";

    /// <summary>The first characters of the key, to recognise it in the list ("mbk_Ab3dE…"); never enough to use it.</summary>
    public string KeyPrefix { get; set; } = "";

    /// <summary>The SHA-256 of the key, lower-case hex.</summary>
    public string KeyHash { get; set; } = "";

    /// <summary>May create invoice requests (drafts, or issued invoices with <see cref="CanIssue"/>).</summary>
    public bool CanCreate { get; set; } = true;

    /// <summary>May read the state of its requests and the documents of its issued invoices.</summary>
    public bool CanRead { get; set; } = true;

    /// <summary>
    /// May issue directly ("issue": true in a request). Off: every request lands as a draft that somebody checks and issues in MatBill.
    /// </summary>
    public bool CanIssue { get; set; }

    /// <summary>
    /// May use the app API (<c>/api/app/v1</c>, docs/APP-API.md): read and change everything like a program of the owner (ThixBill opens MatBill as
    /// its library). Independent of the rights of <c>/api/v1</c>.
    /// </summary>
    public bool CanUseApp { get; set; }

    /// <summary>
    /// May read the tables for evaluations (<c>/api/provides/data.tables</c>, docs/DATA-API.md) and nothing else: MatBi. Only the sign-in in the browser gives it, and it
    /// ends when <see cref="AllowedByUserId"/> is no longer an active administrator.
    /// </summary>
    public bool CanReadData { get; set; }

    /// <summary>The administrator who allowed the sign-in that made this client; null for one made under Einstellungen › API or before this was kept.</summary>
    public long? AllowedByUserId { get; set; }

    /// <summary>
    /// The app whose sign-in in the browser made this client ("thixbill", <see cref="DeviceLink"/>); null for a client made under Einstellungen › API.
    /// Such a client has the app right only and is named after the app and the device.
    /// </summary>
    public string? App { get; set; }

    /// <summary>The computer the app runs on ("ANNA-PC"), set with <see cref="App"/>; a new sign-in of the same app on it replaces the client.</summary>
    public string? DeviceName { get; set; }

    /// <summary>
    /// The pattern of the client's own invoice number range ("RE-MAT-{YYYY}-{NNNN}"), counted in the range <c>invoice:client:&lt;id&gt;</c>;
    /// null or empty: its invoices take the normal invoice range.
    /// </summary>
    public string? NumberPattern { get; set; }

    public DateTime? RevokedDate { get; set; }

    public DateTime? LastUsedDate { get; set; }

    public string? LastUsedIp { get; set; }

    public bool IsActive => RevokedDate is null;
}

/// <summary>
/// A sign-in of a device that waits for an administrator (<c>POST /api/app/v1/device/start</c>, docs/APP-API.md "Signing in a device"): the app (ThixBill)
/// shows <see cref="UserCode"/>, an administrator opens the confirm page (Einstellungen › API › Gerät verbinden) and allows or denies it; the app polls with
/// its secret device code and gets the key of a new <see cref="ApiClient"/> with the app right once (<see cref="DeviceLinkState.Done"/>). Only the SHA-256 of
/// the device code is kept. A link lives ten minutes; expired ones are deleted when the next sign-in starts.
/// </summary>
public class DeviceLink : AuditedEntity
{
    /// <summary>The SHA-256 of the device code (the secret only the app knows), lower-case hex.</summary>
    public string DeviceCodeHash { get; set; } = "";

    /// <summary>The code the person reads off the app and compares (<c>WXYZ-1234</c>).</summary>
    public string UserCode { get; set; } = "";

    /// <summary>Which app asks ("thixbill").</summary>
    public string App { get; set; } = "";

    /// <summary>The name of the computer the app runs on ("ANNA-PC").</summary>
    public string DeviceName { get; set; } = "";

    public DateTime ExpiresDate { get; set; }

    public DeviceLinkState State { get; set; }

    /// <summary>What it asks for.</summary>
    public DeviceScope Scope { get; set; }

    /// <summary>The administrator who allowed or denied it (null while it waits).</summary>
    public long? DecidedByUserId { get; set; }
}

/// <summary>What a device may do once it is allowed (<see cref="DeviceLink.Scope"/>).</summary>
public enum DeviceScope
{
    /// <summary>The app API: read and change everything (ThixBill).</summary>
    App,

    /// <summary>Read the tables for evaluations, change nothing (MatBi).</summary>
    Data,
}

/// <summary>Where the sign-in of a device stands (<see cref="DeviceLink"/>).</summary>
public enum DeviceLinkState
{
    /// <summary>Waits for an administrator in the browser.</summary>
    Pending,

    /// <summary>Allowed: the next poll of the app gets its key.</summary>
    Approved,

    /// <summary>The administrator said no.</summary>
    Denied,

    /// <summary>The app fetched its key; the link is used up.</summary>
    Done,
}

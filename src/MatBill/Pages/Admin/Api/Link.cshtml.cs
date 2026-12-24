using MatBill.Data.Entities;
using MatBill.Services;
using Microsoft.AspNetCore.Mvc;

namespace MatBill.Pages.Admin.Api;

/// <summary>
/// Connect a device (Einstellungen › API › Gerät verbinden): the confirm page of the sign-in in the browser (<see cref="AppSignInService"/>). An app such as
/// ThixBill opens it with its code; an administrator compares the code with the one the app shows and allows or denies it. Without a code (or with one
/// that waits for nobody) the page asks for it.
/// </summary>
public sealed class LinkModel(AppSignInService devices, ICurrentUser user) : PageModelBase
{
    [BindProperty(SupportsGet = true)]
    public string? Code { get; set; }

    /// <summary>The sign-in that waits under <see cref="Code"/>.</summary>
    public DeviceRequest? Waiting { get; private set; }

    /// <summary>What the administrator decided right now (shown instead of the question).</summary>
    public DeviceDecision? Decision { get; private set; }

    /// <summary>The app and device that were decided, for the message.</summary>
    public string DecidedName { get; private set; } = "";

    public async Task OnGetAsync()
    {
        Waiting = await devices.FindAsync(Code, HttpContext.RequestAborted);
        Heading(Waiting);
        if (!string.IsNullOrWhiteSpace(Code) && Waiting is null)
        {
            ModelState.AddModelError(nameof(Code), L["Api.Link.Unknown"]);
        }
    }

    public Task<IActionResult> OnPostAllowAsync() => DecideAsync(allow: true);

    public Task<IActionResult> OnPostDenyAsync() => DecideAsync(allow: false);

    private async Task<IActionResult> DecideAsync(bool allow)
    {
        var waiting = await devices.FindAsync(Code, HttpContext.RequestAborted);
        Heading(waiting);
        var decision = user.UserId is { } id ? await devices.DecideAsync(id, Code, allow, HttpContext.RequestAborted) : DeviceDecision.Unknown;
        switch (decision)
        {
            case DeviceDecision.Unknown:
                ModelState.AddModelError(nameof(Code), L["Api.Link.Unknown"]);
                return Page();
            case DeviceDecision.TooMany:
                Waiting = waiting;
                ModelState.AddModelError(nameof(Code), L["Api.Link.TooMany", AppSignInService.MaxDevices]);
                return Page();
        }

        Decision = decision;
        DecidedName = waiting is null ? "" : $"{waiting.AppName} · {waiting.DeviceName}";
        return Page();
    }

    private void Heading(DeviceRequest? waiting)
    {
        var data = waiting is { Scope: DeviceScope.Data };
        string title = L[data ? "Api.Link.Title.Data" : "Api.Link.Title"];
        Head(title, data ? L["Api.Link.Sub.Data", waiting!.AppName] : L["Api.Link.Sub"], (L["Admin.Settings"], null), (L["Api.Title"], "/Admin/Api"), (title, null));
    }
}

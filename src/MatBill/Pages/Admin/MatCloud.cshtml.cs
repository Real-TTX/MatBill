using MatBill.Configuration;
using MatBill.Services;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;

namespace MatBill.Pages.Admin;

/// <summary>
/// The connection with MatCloud (MatDesign docs/CLOUD.md section 4, MatPlatform's <see cref="MatCloudConnection"/>): connect with the sign-in in the browser (a code that an
/// account of MatCloud confirms), what it offers then (mail, backups) and Trennen. Mails go through it by the rule of Settings > Email, backups with a target "MatCloud".
/// </summary>
public sealed class MatCloudModel(MatCloudConnection cloud, ConfigStore config, MailService mail, ActivityLogger log, ILogger<MatCloudModel> logger) : PageModelBase
{
    [BindProperty]
    public string? Server { get; set; }

    public MatCloudStatus Status { get; private set; } = new(MatCloudState.NotConnected);

    public MatCloudMailStatus? Mail { get; private set; }

    public MatCloudBackupList? Backups { get; private set; }

    /// <summary>Why MatCloud could not be asked about mail and backups (it is not reachable, or it refused).</summary>
    public string? Problem { get; private set; }

    public MailWay Way => mail.Way;

    public MailRoute Route => config.Current.Mail.Route;

    public bool Enabled => cloud.Enabled;

    public async Task OnGetAsync()
    {
        Prepare();
        Status = await cloud.GetStatusAsync(HttpContext.RequestAborted);
        Server = Status.Server?.TrimEnd('/') ?? MatCloudOptions.DefaultServer;
        if (Status.IsConnected)
        {
            try
            {
                Mail = await cloud.GetMailStatusAsync(HttpContext.RequestAborted);
                Backups = await cloud.ListBackupsAsync(HttpContext.RequestAborted);
            }
            catch (MatCloudException ex)
            {
                logger.LogInformation("MatCloud could not be asked: {Message}", ex.Message);
                Problem = ex.Message;
                Status = await cloud.GetStatusAsync(HttpContext.RequestAborted);
            }
        }
    }

    public async Task<IActionResult> OnPostConnectAsync()
    {
        if (MatCloudConnection.NormalizeServer(Server) is null)
        {
            ModelState.AddModelError(nameof(Server), L["Admin.MatCloud.Server.Invalid"]);
            await OnGetAsync();
            return Page();
        }

        try
        {
            await cloud.ConnectAsync(Server!, ct: HttpContext.RequestAborted);
        }
        catch (MatCloudException ex)
        {
            ModelState.AddModelError(nameof(Server), ex.Message);
            await OnGetAsync();
            return Page();
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPollAsync()
    {
        var before = (await cloud.GetStatusAsync(HttpContext.RequestAborted)).State;
        var status = await cloud.PollAsync(HttpContext.RequestAborted);
        if (before == MatCloudState.Pending && status.IsConnected)
        {
            await log.LogAsync(L["Admin.MatCloud.Log.Connected", status.UserName ?? "", status.Server ?? ""], "MatCloud");
        }

        return RedirectToPage();
    }

    public IActionResult OnPostCancel()
    {
        cloud.CancelConnect();
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDisconnectAsync()
    {
        var status = await cloud.GetStatusAsync(HttpContext.RequestAborted);
        await cloud.DisconnectAsync(HttpContext.RequestAborted);
        await log.LogAsync(L["Admin.MatCloud.Log.Disconnected", status.UserName ?? "", status.Server ?? ""], "MatCloud");
        Flash(L["Admin.MatCloud.Disconnected"]);
        return RedirectToPage();
    }

    private void Prepare()
    {
        Head(L["Admin.MatCloud.Title"], L["Admin.MatCloud.Sub"], (L["Admin.Settings"], null), (L["Admin.MatCloud.Title"], null));
        ViewData["Width"] = "narrow";
    }
}

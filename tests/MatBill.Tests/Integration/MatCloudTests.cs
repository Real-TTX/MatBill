using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MatBill.Configuration;
using MatBill.Data;
using MatBill.Data.Entities;
using MatBill.Services;
using MatBill.Services.Backup;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatBill.Tests.Integration;

/// <summary>
/// MatBill with MatCloud (MatDesign docs/CLOUD.md section 4, MatPlatform's MatCloudConnection) against a MatCloud in memory: the sign-in as the app <c>matbill</c> on a
/// <c>server</c>, mail through MatCloud when no own mail server is set up (also through the app API, so ThixBill sends through MatBill), backups to a target
/// MatCloud (encrypted, listed, restored) and a connection that MatCloud ended.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class MatCloudTests : IClassFixture<AppFixture>
{
    private readonly AppFixture _app;

    public MatCloudTests(AppFixture app) => _app = app;

    private MatCloudConnection Cloud => _app.Services.GetRequiredService<MatCloudConnection>();

    private async Task ConnectAsync()
    {
        await _app.EnsureAdminAsync();
        _app.Cloud.Reset();
        var cloud = Cloud;
        if ((await cloud.GetStatusAsync()).State != MatCloudState.NotConnected)
        {
            await cloud.DisconnectAsync();
        }

        var start = await cloud.ConnectAsync("https://cloud.test", pollInBackground: false);
        Assert.Equal("WXYZ-1234", start.Code);
        Assert.Equal(MatCloudState.Pending, (await cloud.PollAsync()).State);
        _app.Cloud.Approve();
        Assert.Equal(MatCloudState.Connected, (await cloud.PollAsync()).State);
    }

    private async Task<HttpClient> AppApiAsync()
    {
        var (_, key) = await _app.WithScopeAsync(sp => sp.GetRequiredService<ApiClientService>()
            .CreateAsync("ThixBill " + Guid.NewGuid().ToString("N")[..6], canCreate: false, canRead: false, canIssue: false, numberPattern: null, canUseApp: true));
        var http = _app.NewClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return http;
    }

    private void SetMail(MailRoute route, string host = "")
        => _app.Services.GetRequiredService<ConfigStore>().Update(c =>
        {
            c.Mail.Route = route;
            c.Mail.Host = host;
            c.Mail.FromAddress = host.Length > 0 ? "rechnung@muster.test" : "";
            c.Company.Name = "Muster GmbH";
            c.Company.Email = "info@muster.test";
        });

    [DatabaseFact]
    public async Task MatBill_signs_in_as_its_own_app_on_a_server()
    {
        await ConnectAsync();
        Assert.Equal("matbill", _app.Cloud.App);
        Assert.Equal("server", _app.Cloud.Platform);
        var status = await Cloud.GetStatusAsync();
        Assert.Equal("firma", status.UserName);
        Assert.Equal("https://cloud.test/", status.Server);

        // The settings page shows the connection.
        await _app.EnsureAdminAsync();
        var browser = _app.NewClient();
        await AppFixture.LoginAsync(browser, "admin@example.com", "Start12345");
        var page = WebUtility.HtmlDecode(await browser.GetStringAsync("/Admin/MatCloud"));
        Assert.Contains("Muster GmbH (firma)", page);
        Assert.Contains("Trennen", page);
    }

    [DatabaseFact]
    public async Task The_way_of_a_mail_follows_the_route_and_what_is_set_up()
    {
        Assert.Equal(MailWay.Smtp, MailService.WayOf(MailRoute.Auto, smtpConfigured: true, cloudConnected: true));
        Assert.Equal(MailWay.MatCloud, MailService.WayOf(MailRoute.Auto, smtpConfigured: false, cloudConnected: true));
        Assert.Equal(MailWay.None, MailService.WayOf(MailRoute.Auto, smtpConfigured: false, cloudConnected: false));
        Assert.Equal(MailWay.MatCloud, MailService.WayOf(MailRoute.MatCloud, smtpConfigured: true, cloudConnected: true));
        Assert.Equal(MailWay.None, MailService.WayOf(MailRoute.MatCloud, smtpConfigured: true, cloudConnected: false));
        Assert.Equal(MailWay.None, MailService.WayOf(MailRoute.Smtp, smtpConfigured: false, cloudConnected: true));

        await ConnectAsync();
        SetMail(MailRoute.Auto, host: "smtp.muster.test");
        Assert.Equal(MailWay.Smtp, await _app.WithScopeAsync(sp => Task.FromResult(sp.GetRequiredService<MailService>().Way)));
        SetMail(MailRoute.MatCloud, host: "smtp.muster.test");
        Assert.Equal(MailWay.MatCloud, await _app.WithScopeAsync(sp => Task.FromResult(sp.GetRequiredService<MailService>().Way)));
    }

    [DatabaseFact]
    public async Task ThixBill_sends_an_invoice_through_MatBill_and_MatBill_through_MatCloud()
    {
        await ConnectAsync();
        SetMail(MailRoute.Auto);
        var (_, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Mail " + Guid.NewGuid().ToString("N")[..4]);
        using var http = await AppApiAsync();

        var status = await http.GetFromJsonAsync<JsonElement>("/api/app/v1/mail");
        Assert.True(status.GetProperty("available").GetBoolean());
        Assert.Equal("matcloud", status.GetProperty("via").GetString());

        var response = await http.PostAsJsonAsync($"/api/app/v1/documents/{invoice.AppId}/mail", new { cc = "buchhaltung@kunde.test" });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var mail = Assert.Single(_app.Cloud.Mails);
        Assert.Equal("kunde@example.test", (string?)mail["to"]![0]);
        Assert.Equal("buchhaltung@kunde.test", (string?)mail["cc"]![0]);
        Assert.Equal("Muster GmbH", (string?)mail["senderName"]);
        Assert.Equal("info@muster.test", (string?)mail["replyTo"]);
        Assert.StartsWith($"Rechnung {invoice.Number}", (string?)mail["subject"]);
        var attachment = mail["attachments"]![0]!;
        Assert.Equal("application/pdf", (string?)attachment["contentType"]);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(Convert.FromBase64String((string)attachment["content"]!)[..4]));

        var stored = await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().Invoice.AsNoTracking().FirstAsync(i => i.Id == invoice.Id));
        Assert.Equal(SendState.Sent, stored.SendState);
        Assert.True(await _app.WithScopeAsync(sp => sp.GetRequiredService<MbDbContext>().MailDelivery.AnyAsync(d => d.InvoiceId == invoice.Id && d.Status == MailStatus.Sent)));

        // A refusal of MatCloud is the answer of the route, in words.
        _app.Cloud.MailAvailable = false;
        var refused = await http.PostAsJsonAsync($"/api/app/v1/documents/{invoice.AppId}/mail", new { });
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        Assert.Contains("MatCloud", await refused.Content.ReadAsStringAsync());
    }

    [DatabaseFact]
    public async Task Without_a_way_to_send_and_for_a_draft_the_route_says_why()
    {
        await ConnectAsync();
        SetMail(MailRoute.Auto);
        using var http = await AppApiAsync();
        var draft = await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            var customer = new Customer { Number = "K-D" + Guid.NewGuid().ToString("N")[..5], Name = "Entwurf", Email = "e@example.test" };
            db.Customer.Add(customer);
            await db.SaveChangesAsync();
            var invoice = sp.GetRequiredService<InvoiceService>().NewDraft(customer);
            db.Invoice.Add(invoice);
            await db.SaveChangesAsync();
            return invoice;
        });
        var response = await http.PostAsJsonAsync($"/api/app/v1/documents/{draft.AppId}/mail", new { });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("not_issued", await response.Content.ReadAsStringAsync());

        await Cloud.DisconnectAsync();
        var (_, invoice, _) = await _app.CreateInvoiceWithPdfAsync("Kein Weg");
        Assert.False((await http.GetFromJsonAsync<JsonElement>("/api/app/v1/mail")).GetProperty("available").GetBoolean());
        var none = await http.PostAsJsonAsync($"/api/app/v1/documents/{invoice.AppId}/mail", new { });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, none.StatusCode);
        Assert.Contains("mail_unavailable", await none.Content.ReadAsStringAsync());
    }

    [DatabaseFact]
    public async Task A_plan_backs_up_to_MatCloud_encrypted_and_the_backup_comes_back()
    {
        await ConnectAsync();
        var (target, plan) = await _app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MbDbContext>();
            var target = new BackupTarget { Name = "MatCloud " + Guid.NewGuid().ToString("N")[..4], Kind = BackupTargetKind.MatCloud };
            db.BackupTarget.Add(target);
            await db.SaveChangesAsync();
            var plan = new BackupPlan { Name = "Cloud", TargetId = target.Id, Schedule = ScheduleKind.Daily, KeepLast = 3, PassphraseProtected = sp.GetRequiredService<SecretProtector>().Protect("geheim-123") };
            db.BackupPlan.Add(plan);
            await db.SaveChangesAsync();
            return (target, plan);
        });

        var run = await _app.WithScopeAsync(async sp =>
        {
            var current = await sp.GetRequiredService<MbDbContext>().BackupPlan.Include(p => p.Target).FirstAsync(p => p.Id == plan.Id);
            return await sp.GetRequiredService<BackupService>().RunPlanAsync(current, manual: true);
        });
        Assert.True(run.Status == BackupRunStatus.Success, run.Message);
        Assert.Equal(1, _app.Cloud.BackupCount);

        await _app.WithScopeAsync(async sp =>
        {
            var store = sp.GetRequiredService<BackupStoreFactory>().Create(target);
            var (ok, message) = await store.CheckAsync();
            Assert.True(ok, message);
            Assert.Contains("firma", message);
            var file = Assert.Single(await store.ListAsync());
            Assert.EndsWith(BackupNames.EncryptedExtension, file.Name);
            await using var stream = await store.OpenReadAsync(file.Name);
            var backups = sp.GetRequiredService<BackupService>();
            var staged = await backups.StageAsync(stream, "geheim-123");
            var path = backups.StagedPath(staged)!;
            var manifest = await backups.ReadManifestAsync(path);
            Assert.NotEmpty(manifest.Tables);
            backups.DeleteStaged(path);
        });
    }

    [DatabaseFact]
    public async Task A_device_removed_in_MatCloud_stops_mail_through_it()
    {
        await ConnectAsync();
        SetMail(MailRoute.Auto);
        _app.Cloud.DeviceRemoved = true;
        await Assert.ThrowsAsync<MatCloudException>(() => Cloud.GetMailStatusAsync());
        Assert.Equal(MatCloudState.Lost, (await Cloud.GetStatusAsync()).State);
        Assert.Equal(MailWay.None, await _app.WithScopeAsync(sp => Task.FromResult(sp.GetRequiredService<MailService>().Way)));
    }
}

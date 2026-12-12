using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MatBill.Localization;

namespace MatBill.Services.Paper;

/// <summary>A document of MatPaper as its API (<c>GET /api/v1/documents</c>) answers it: the part MatBill needs.</summary>
public sealed record PaperDocument
{
    public long Id { get; init; }
    public string Title { get; init; } = "";
    public DateOnly? Date { get; init; }
    public DateTime Added { get; init; }
    public DateTime Modified { get; init; }
    public PaperRef? Correspondent { get; init; }
    public PaperRef? DocumentType { get; init; }
    public string FileName { get; init; } = "";
    public string? ContentHash { get; init; }
    public PaperInvoice? Invoice { get; init; }
}

public sealed record PaperRef(long Id, string Name);

/// <summary>The money of a MatPaper document; credit notes are negative.</summary>
public sealed record PaperInvoice
{
    public string? Number { get; init; }
    public decimal? Net { get; init; }
    public decimal? Tax { get; init; }
    public decimal? Gross { get; init; }
    public string? Currency { get; init; }
    public DateOnly? DueDate { get; init; }
    public bool FromEInvoice { get; init; }
    public string? SellerIban { get; init; }
}

public sealed record PaperMe(long Id, string Username, string DisplayName, string Role, bool CanWrite, string KeyName);

/// <summary>What MatBill asks of MatPaper (an interface, so the tests can stand in for it).</summary>
public interface IPaperSource
{
    /// <summary>Who the key belongs to; a <see cref="PaperException"/> when the address or the key is wrong.</summary>
    Task<PaperMe> MeAsync(CancellationToken ct);

    /// <summary>All documents with every one of <paramref name="tags"/> (and of <paramref name="documentType"/>), all pages.</summary>
    Task<IReadOnlyList<PaperDocument>> DocumentsAsync(IReadOnlyList<string> tags, string? documentType, bool onlyConfirmed, CancellationToken ct);

    /// <summary>The file of a document.</summary>
    Task<byte[]> FileAsync(long id, CancellationToken ct);
}

/// <summary>MatPaper did not answer as expected: the message says why, in words for the settings page.</summary>
public sealed class PaperException(string message) : Exception(message);

/// <summary>
/// The API of MatPaper (its docs/API.md) with a personal key: <c>Authorization: Bearer mp_…</c>. Lists come a page of 500 at a time; an answer that is not
/// a success ends the run with the message MatPaper gave (<c>{"errors": {field: message}}</c>), so a half list never counts as the whole.
/// </summary>
public sealed class PaperClient(HttpClient http) : IPaperSource
{
    private const int PageSize = 500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string _url = "";
    private string _key = "";

    /// <summary>Where and with which key (set before each use: the settings may have changed).</summary>
    public PaperClient Use(string url, string key)
    {
        _url = url.TrimEnd('/');
        _key = key;
        return this;
    }

    public async Task<PaperMe> MeAsync(CancellationToken ct)
        => await GetAsync<PaperMe>("/api/v1/me", ct);

    public async Task<IReadOnlyList<PaperDocument>> DocumentsAsync(IReadOnlyList<string> tags, string? documentType, bool onlyConfirmed, CancellationToken ct)
    {
        var query = new List<string> { "tagMatch=all", "sort=oldest", "pageSize=" + PageSize, "review=" + (onlyConfirmed ? "reviewed" : "archive") };
        query.AddRange(tags.Select(t => "tag=" + Uri.EscapeDataString(t)));
        if (!string.IsNullOrWhiteSpace(documentType))
        {
            query.Add("type=" + Uri.EscapeDataString(documentType.Trim()));
        }

        var all = new List<PaperDocument>();
        for (var page = 1; ; page++)
        {
            var answer = await GetAsync<Page>("/api/v1/documents?" + string.Join('&', query) + "&page=" + page, ct);
            all.AddRange(answer.Items);
            if (answer.Items.Count == 0 || all.Count >= answer.Total)
            {
                return all;
            }
        }
    }

    public async Task<byte[]> FileAsync(long id, CancellationToken ct)
    {
        using var response = await SendAsync($"/api/v1/documents/{id}/file", ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        using var response = await SendAsync(path, ct);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new PaperException(Text.T("Admin.Paper.Error.Empty"));
        }
        catch (JsonException)
        {
            throw new PaperException(Text.T("Admin.Paper.Error.NotApi"));
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_url) || string.IsNullOrWhiteSpace(_key))
        {
            throw new PaperException(Text.T("Admin.Paper.Error.Missing"));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, _url + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new PaperException(Text.T("Admin.Paper.Error.Unreachable", _url, ex.Message));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PaperException(Text.T("Admin.Paper.Error.Timeout", _url));
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var message = await ErrorAsync(response, ct);
        response.Dispose();
        throw new PaperException(message);
    }

    private static async Task<string> ErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode + " " + response.ReasonPhrase;
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                var texts = errors.EnumerateObject().Select(e => e.Value.GetString()).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
                if (texts.Count > 0)
                {
                    return Text.T("Admin.Paper.Error.Said", string.Join(" ", texts), status);
                }
            }
        }
        catch (JsonException)
        {
        }

        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => Text.T("Admin.Paper.Error.Key", status),
            HttpStatusCode.NotFound => Text.T("Admin.Paper.Error.NoApi", status),
            _ => Text.T("Admin.Paper.Error.Status", status),
        };
    }

    private sealed record Page(List<PaperDocument> Items, int Total);
}

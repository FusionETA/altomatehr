using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

using AltomateHR.Api.Modules.Xero.Dtos;

namespace AltomateHR.Api.Modules.Xero;

public class XeroClient : IXeroClient
{
    private const string AuthorizeUrl = "https://login.xero.com/identity/connect/authorize";
    private const string TokenUrl = "https://identity.xero.com/connect/token";
    private const string ConnectionsUrl = "https://api.xero.com/connections";
    private const string AccountsUrl = "https://api.xero.com/api.xro/2.0/Accounts";
    private const string CurrenciesUrl = "https://api.xero.com/api.xro/2.0/Currencies";
    private const string ProjectsUrl = "https://api.xero.com/projects.xro/2.0/Projects";
    private const string FilesUrl = "https://api.xero.com/files.xro/1.0/Files";
    private const string FoldersUrl = "https://api.xero.com/files.xro/1.0/Folders";
    private const string InvoicesUrl = "https://api.xero.com/api.xro/2.0/Invoices";
    private const string BankTransactionsUrl = "https://api.xero.com/api.xro/2.0/BankTransactions";
    private const string ManualJournalsUrl = "https://api.xero.com/api.xro/2.0/ManualJournals";
    private const string TrackingCategoriesUrl = "https://api.xero.com/api.xro/2.0/TrackingCategories";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    // Sends names exactly as Xero documents them, rather than camelCased.
    private static readonly JsonSerializerOptions PropertyNamesAsWritten = new();

    private readonly HttpClient _http;
    private readonly XeroOptions _options;

    public XeroClient(HttpClient http, IOptions<XeroOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    public string BuildAuthorizationUrl(XeroAppCredentials app, string state)
    {
        EnsureConfigured(app);

        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = app.ClientId,
            ["redirect_uri"] = _options.RedirectUri,
            ["scope"] = _options.Scopes,
            ["state"] = state,
        };

        return $"{AuthorizeUrl}?{string.Join("&", query.Select(kvp => $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value ?? string.Empty)}"))}";
    }

    public Task<XeroTokenResponse> ExchangeCodeAsync(XeroAppCredentials app, string code) =>
        RequestTokenAsync(app, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = _options.RedirectUri,
        });

    public Task<XeroTokenResponse> RefreshTokenAsync(XeroAppCredentials app, string refreshToken) =>
        RequestTokenAsync(app, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        });

    public async Task DeleteConnectionAsync(string accessToken, string connectionId)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete, $"{ConnectionsUrl}/{Uri.EscapeDataString(connectionId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Xero refused to remove the connection.");
    }

    public async Task<List<XeroTenantResponse>> GetTenantsAsync(string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ConnectionsUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Xero tenant lookup failed.");

        var payload = await response.Content.ReadFromJsonAsync<List<XeroTenantPayload>>(JsonOptions);
        return payload?
            .Where(t => !string.IsNullOrWhiteSpace(t.TenantId))
            .Select(t => new XeroTenantResponse(
                t.Id ?? string.Empty,
                t.TenantId ?? string.Empty,
                t.TenantName ?? string.Empty,
                t.TenantType,
                t.AuthEventId))
            .ToList() ?? [];
    }

    public async Task<XeroFileContent?> GetFileContentAsync(
        string accessToken, string tenantId, string fileId)
    {
        // Metadata first — it carries the real name and MIME type, which the
        // content endpoint doesn't reliably return.
        using var metaRequest = new HttpRequestMessage(HttpMethod.Get, $"{FilesUrl}/{fileId}");
        metaRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        metaRequest.Headers.Add("xero-tenant-id", tenantId);
        metaRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var metaResponse = await _http.SendAsync(metaRequest);
        if (metaResponse.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(metaResponse, "Xero file lookup failed.");
        var meta = await metaResponse.Content.ReadFromJsonAsync<XeroFilePayload>(JsonOptions);

        using var contentRequest = new HttpRequestMessage(HttpMethod.Get, $"{FilesUrl}/{fileId}/Content");
        contentRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        contentRequest.Headers.Add("xero-tenant-id", tenantId);

        using var contentResponse = await _http.SendAsync(contentRequest);
        if (contentResponse.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(contentResponse, "Xero file download failed.");

        return new XeroFileContent(
            await contentResponse.Content.ReadAsByteArrayAsync(),
            meta?.MimeType ?? "application/octet-stream",
            meta?.Name ?? fileId);
    }

    // Xero Files stores everything flat unless a folder is named, so each kind
    // of attachment gets its own — "Claims", "Leave Attachments" — and an
    // accountant opening Files sees the same grouping the app uses.
    public async Task<string?> EnsureFolderAsync(
        string accessToken, string tenantId, string folderName)
    {
        using var listRequest = new HttpRequestMessage(HttpMethod.Get, FoldersUrl);
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        listRequest.Headers.Add("xero-tenant-id", tenantId);
        listRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var listResponse = await _http.SendAsync(listRequest);

        // The tenant never granted the `files` scope. Not an error: the caller
        // falls back to the inbox, and if THAT is refused too, to local disk.
        if (listResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return null;

        await EnsureSuccessAsync(listResponse, "Xero folder lookup failed.");

        var folders = await listResponse.Content.ReadFromJsonAsync<List<XeroFolderPayload>>(JsonOptions);
        var existing = folders?.FirstOrDefault(f =>
            string.Equals(f.Name, folderName, StringComparison.OrdinalIgnoreCase));
        if (existing?.Id is { Length: > 0 }) return existing.Id;

        using var createResponse = await _http.SendAsync(NewFolderRequest(accessToken, tenantId, folderName));
        if (createResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return null;

        await EnsureSuccessAsync(createResponse, "Xero folder creation failed.");
        var created = await createResponse.Content.ReadFromJsonAsync<XeroFolderPayload>(JsonOptions);
        return created?.Id;
    }

    private static HttpRequestMessage NewFolderRequest(
        string accessToken, string tenantId, string folderName)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, FoldersUrl)
        {
            Content = JsonContent.Create(new { Name = folderName }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("xero-tenant-id", tenantId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    public async Task<XeroUploadedFile> UploadFileAsync(
        string accessToken, string tenantId, string? folderId,
        byte[] content, string fileName, string contentType)
    {
        var safeName = SafeFileName(fileName);

        // Multipart, with the FIELD NAME set to the filename — Xero's Files API
        // reads the name off the part, not off a separate field, and a part
        // named anything else uploads as "blob".
        using var body = new MultipartFormDataContent();
        var part = new ByteArrayContent(content);
        part.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        body.Add(part, safeName, safeName);

        var url = string.IsNullOrEmpty(folderId) ? FilesUrl : $"{FilesUrl}/{folderId}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("xero-tenant-id", tenantId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Xero file upload failed.");

        var uploaded = await response.Content.ReadFromJsonAsync<XeroFilePayload>(JsonOptions);
        if (string.IsNullOrEmpty(uploaded?.Id))
            throw new XeroConnectionException("Xero accepted the upload but returned no file id.");

        return new XeroUploadedFile(uploaded.Id, uploaded.Name ?? safeName);
    }

    public async Task AssociateFileAsync(
        string accessToken, string tenantId, string fileId, string objectId, XeroAttachTarget target)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"{FilesUrl}/{Uri.EscapeDataString(fileId)}/Associations")
        {
            Content = JsonContent.Create(new { ObjectId = objectId, ObjectGroup = target.ToString() }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("xero-tenant-id", tenantId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Xero couldn't attach the file.");
    }

    public async Task AddNoteAsync(
        string accessToken, string tenantId, string objectId, XeroAttachTarget target, string note)
    {
        var records = target == XeroAttachTarget.Invoice ? InvoicesUrl : BankTransactionsUrl;
        using var request = new HttpRequestMessage(
            HttpMethod.Put, $"{records}/{Uri.EscapeDataString(objectId)}/History")
        {
            Content = JsonContent.Create(
                new { HistoryRecords = new[] { new { Details = note } } }, options: PropertyNamesAsWritten),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("xero-tenant-id", tenantId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Xero couldn't add the note.");
    }

    // Xero rejects a name carrying a path separator, and the name is the one
    // thing an employee controls here.
    private static string SafeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName ?? string.Empty).Trim();
        foreach (var bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '-');
        return name.Length == 0 ? "attachment" : name;
    }

    private sealed class XeroFolderPayload
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
    }

    private sealed class XeroFilePayload
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? MimeType { get; set; }
    }

    // A bill is an Invoice of Type ACCPAY — Xero has one endpoint for both
    // directions and the type is what separates money owed from money due.
    //
    // The caller chooses DRAFT or AUTHORISED. Xero shows AUTHORISED as
    // "Awaiting payment": a live liability in aged payables. DRAFT is the
    // reviewable version, which is what a cautious finance team wants.
    public async Task<XeroBillResponse> CreateBillAsync(
        string accessToken, string tenantId, XeroBillRequest bill)
    {
        var payload = new
        {
            Invoices = new[]
            {
                new
                {
                    Type = "ACCPAY",
                    Contact = new { Name = bill.ContactName },
                    // Xero wants dates as yyyy-MM-dd; sending an ISO instant
                    // makes it guess, and it guesses in its own timezone.
                    Date = bill.Date.ToString("yyyy-MM-dd"),
                    DueDate = bill.DueDate.ToString("yyyy-MM-dd"),
                    Reference = bill.Reference,
                    CurrencyCode = bill.CurrencyCode,
                    Status = bill.Status == XeroBillStatus.Draft ? "DRAFT" : "AUTHORISED",
                    LineItems = bill.Lines.Select(line => new
                    {
                        line.Description,
                        Quantity = 1,
                        UnitAmount = line.Amount,
                        AccountCode = line.AccountCode,
                        // At most two per line — Xero's limit, as on journals.
                        Tracking = (line.Tracking ?? [])
                            .Take(2)
                            .Select(t => new { t.Name, t.Option })
                            .ToArray(),
                    }).ToArray(),
                },
            },
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, InvoicesUrl)
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("xero-tenant-id", tenantId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Xero bill creation failed.");

        var result = await response.Content.ReadFromJsonAsync<XeroInvoicesPayload>(JsonOptions);
        var created = result?.Invoices?.FirstOrDefault();

        // A 200 with no invoice back means Xero accepted the call but created
        // nothing — treated as a failure so the claim is never marked SYNCED
        // against a bill that does not exist.
        if (created is null || string.IsNullOrWhiteSpace(created.InvoiceID))
            throw new XeroConnectionException("Xero accepted the bill but returned no invoice.");

        return new XeroBillResponse(created.InvoiceID, created.InvoiceNumber ?? bill.Reference);
    }

    // Company-paid spend. Always AUTHORISED: unlike a bill, this records money
    // that has ALREADY moved, so there is no meaningful draft state — the
    // bank statement will show it either way.
    public async Task<XeroSpendResponse> CreateSpendAsync(
        string accessToken, string tenantId, XeroSpendRequest spend)
    {
        var payload = new
        {
            BankTransactions = new[]
            {
                new
                {
                    Type = "SPEND",
                    Contact = new { Name = spend.ContactName },
                    // By AccountID, not Code: a Xero bank account often has no
                    // code at all, so the code is not a usable identifier.
                    BankAccount = new { AccountID = spend.BankAccountId },
                    Date = spend.Date.ToString("yyyy-MM-dd"),
                    Reference = spend.Reference,
                    CurrencyCode = spend.CurrencyCode,
                    Status = "AUTHORISED",
                    // Bank transactions require an explicit tax treatment —
                    // unlike invoices, Xero will not infer one from the account
                    // and rejects the whole document without it.
                    //
                    // NoTax/NONE because a claim carries a single amount and no
                    // tax breakdown. Inventing INPUT would assert a tax figure
                    // nobody entered; declaring none is the honest reading, and
                    // an accountant can recode it in Xero.
                    LineAmountTypes = "NoTax",
                    LineItems = spend.Lines.Select(line => new
                    {
                        line.Description,
                        Quantity = 1,
                        UnitAmount = line.Amount,
                        AccountCode = line.AccountCode,
                        TaxType = "NONE",
                        Tracking = (line.Tracking ?? [])
                            .Take(2)
                            .Select(t => new { t.Name, t.Option })
                            .ToArray(),
                    }).ToArray(),
                },
            },
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, BankTransactionsUrl)
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("xero-tenant-id", tenantId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Xero spend-money failed.");

        var result = await response.Content.ReadFromJsonAsync<XeroBankTransactionsPayload>(JsonOptions);
        var created = result?.BankTransactions?.FirstOrDefault();

        if (created is null || string.IsNullOrWhiteSpace(created.BankTransactionID))
            throw new XeroConnectionException("Xero accepted the spend but returned no transaction.");

        return new XeroSpendResponse(created.BankTransactionID);
    }

    public async Task<List<XeroCurrencyResponse>> GetCurrenciesAsync(string accessToken, string tenantId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CurrenciesUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("xero-tenant-id", tenantId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Could not read the currencies from Xero.");

        var payload = await response.Content.ReadFromJsonAsync<XeroCurrenciesPayload>(JsonOptions);
        return payload?.Currencies?
            .Where(c => !string.IsNullOrWhiteSpace(c.Code))
            .Select(c => new XeroCurrencyResponse(
                c.Code!.ToUpperInvariant(),
                c.Description ?? c.Code!))
            .ToList() ?? [];
    }

    public async Task<List<XeroAccountResponse>> GetAccountsAsync(string accessToken, string tenantId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AccountsUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("xero-tenant-id", tenantId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Xero account sync failed.");

        var payload = await response.Content.ReadFromJsonAsync<XeroAccountsPayload>(JsonOptions);
        // Code is NOT required. Xero bank accounts routinely have none, and
        // demanding one silently dropped every bank account before the sync
        // could see it — which is why company-paid claims had nothing to spend
        // from. Identity comes from AccountId; Code is a display nicety.
        return payload?.Accounts?
            .Where(a =>
                !string.IsNullOrWhiteSpace(a.AccountId) &&
                !string.IsNullOrWhiteSpace(a.Name))
            .Select(a => new XeroAccountResponse(
                a.AccountId ?? string.Empty,
                a.Code ?? string.Empty,
                a.Name ?? string.Empty,
                a.Type ?? string.Empty,
                a.Status ?? string.Empty,
                a.EnablePaymentsToAccount,
                !string.IsNullOrWhiteSpace(a.SystemAccount)))
            .ToList() ?? [];
    }

    public async Task<List<XeroProjectResponse>> GetProjectsAsync(string accessToken, string tenantId)
    {
        var projects = new List<XeroProjectResponse>();
        var page = 1;

        while (true)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{ProjectsUrl}?page={page}&pageSize=100");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Add("xero-tenant-id", tenantId);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _http.SendAsync(request);
            await EnsureSuccessAsync(response, "Xero project sync failed.");

            var payload = await response.Content.ReadFromJsonAsync<XeroProjectsPayload>(JsonOptions);
            var pageProjects = payload?.Items ?? payload?.Projects ?? [];
            projects.AddRange(pageProjects
                .Where(p =>
                    !string.IsNullOrWhiteSpace(p.ProjectId) &&
                    !string.IsNullOrWhiteSpace(p.Name))
                .Select(p => new XeroProjectResponse(
                    p.ProjectId ?? string.Empty,
                    p.Name ?? string.Empty,
                    p.Status ?? p.State ?? string.Empty)));

            if (pageProjects.Count < 100)
                break;

            page++;
        }

        return projects;
    }

    private async Task<XeroTokenResponse> RequestTokenAsync(XeroAppCredentials app, Dictionary<string, string> form)
    {
        EnsureConfigured(app);

        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{app.ClientId}:{app.ClientSecret}")));
        request.Content = new FormUrlEncodedContent(form);

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Xero token exchange failed.");

        var payload = await response.Content.ReadFromJsonAsync<XeroTokenPayload>(JsonOptions)
            ?? throw new XeroConnectionException("Xero token response was empty.");

        if (string.IsNullOrWhiteSpace(payload.AccessToken) || string.IsNullOrWhiteSpace(payload.RefreshToken))
            throw new XeroConnectionException("Xero token response did not include the required tokens.");

        return new XeroTokenResponse(
            payload.AccessToken,
            payload.RefreshToken,
            payload.ExpiresIn,
            payload.TokenType ?? "Bearer",
            payload.Scope ?? string.Empty);
    }

    private void EnsureConfigured(XeroAppCredentials app)
    {
        if (string.IsNullOrWhiteSpace(app.ClientId) ||
            string.IsNullOrWhiteSpace(app.ClientSecret) ||
            string.IsNullOrWhiteSpace(_options.RedirectUri))
        {
            throw new XeroConfigurationException(app.AppId is null
                ? "Xero is not configured. Set Xero:ClientId, Xero:ClientSecret and Xero:RedirectUri."
                : "This Xero app is missing its client id or secret, or Xero:RedirectUri is not set.");
        }
    }

    // ---- Manual journals ----

    public async Task<XeroManualJournalResponse> CreateManualJournalAsync(
        string accessToken, string tenantId, XeroManualJournalRequest journal)
    {
        var payload = new
        {
            ManualJournals = new[]
            {
                new
                {
                    journal.Narration,
                    // Same reason as a bill: an ISO instant makes Xero guess a
                    // date, and it guesses in its own timezone.
                    Date = journal.Date.ToString("yyyy-MM-dd"),
                    Status = "POSTED",
                    // Payroll figures are already net of tax; letting Xero
                    // apply a tax treatment would restate them.
                    LineAmountTypes = "NoTax",
                    JournalLines = journal.Lines.Select(line => new
                    {
                        LineAmount = line.Amount,
                        line.AccountCode,
                        line.Description,
                        // Xero accepts at most two tracking refs per line and
                        // rejects the whole journal for a third. Dropping the
                        // extras costs a reporting dimension; failing the post
                        // costs the month.
                        Tracking = (line.Tracking ?? [])
                            .Take(2)
                            .Select(t => new { t.Name, t.Option })
                            .ToArray(),
                    }).ToArray(),
                },
            },
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, ManualJournalsUrl)
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("xero-tenant-id", tenantId);
        // A retry after a timeout re-sends this key, and Xero returns the
        // journal it already created rather than posting the month twice.
        request.Headers.Add("Idempotency-Key", journal.IdempotencyKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request);

        // Xero answers 401 AuthorizationUnsuccessful when the connected user
        // lacks the Xero role for journals — even though the same token posts
        // bills without complaint. Without this the admin goes hunting through
        // OAuth scopes, which are not the problem.
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            throw new XeroConnectionException(
                "Xero rejected the payroll journal (401). Manual journals need the connected Xero "
                + "user to hold the 'Adviser' role (or 'Standard + reports') on a plan that supports "
                + "journals — Cashbook and Ledger plans do not. Fix the role in Xero → Settings → "
                + "Users, then disconnect and reconnect Xero here.");
        }

        await EnsureSuccessAsync(response, "Xero payroll journal failed.");

        var result = await response.Content.ReadFromJsonAsync<XeroManualJournalsPayload>(JsonOptions);
        var created = result?.ManualJournals?.FirstOrDefault();

        // A 200 with nothing back means Xero accepted the call and created
        // nothing. Treated as a failure so the run is never marked SYNCED
        // against a journal that does not exist.
        if (created is null || string.IsNullOrWhiteSpace(created.ManualJournalID))
            throw new XeroConnectionException("Xero accepted the payroll journal but returned no journal.");

        return new XeroManualJournalResponse(created.ManualJournalID, created.Narration);
    }

    // ---- Tracking categories ----

    public async Task<List<XeroTrackingCategoryResponse>> GetTrackingCategoriesAsync(
        string accessToken, string tenantId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, TrackingCategoriesUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("xero-tenant-id", tenantId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(request);
        await EnsureSuccessAsync(response, "Could not read the tracking categories from Xero.");

        var result = await response.Content.ReadFromJsonAsync<XeroTrackingCategoriesPayload>(JsonOptions);

        return [.. (result?.TrackingCategories ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c.TrackingCategoryID))
            .Select(c => new XeroTrackingCategoryResponse(
                c.TrackingCategoryID!,
                c.Name ?? string.Empty,
                c.Status ?? "ACTIVE",
                [.. (c.Options ?? [])
                    .Where(o => !string.IsNullOrWhiteSpace(o.TrackingOptionID))
                    .Select(o => new XeroTrackingOptionResponse(
                        o.TrackingOptionID!, o.Name ?? string.Empty, o.Status ?? "ACTIVE"))]))];
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string message)
    {
        if (response.IsSuccessStatusCode) return;

        var body = await response.Content.ReadAsStringAsync();
        // Carry the status: the service needs it to tell a dead refresh token
        // (400/401 — reconnect) from a transient Xero fault (429/5xx — retry).
        throw new XeroConnectionException(
            $"{message} {XeroErrorSummary.Describe(body, (int)response.StatusCode)}",
            (int)response.StatusCode);
    }


    private sealed class XeroManualJournalsPayload
    {
        [JsonPropertyName("ManualJournals")]
        public List<XeroManualJournalPayload>? ManualJournals { get; set; }
    }

    private sealed class XeroManualJournalPayload
    {
        [JsonPropertyName("ManualJournalID")]
        public string? ManualJournalID { get; set; }

        [JsonPropertyName("Narration")]
        public string? Narration { get; set; }
    }

    private sealed class XeroTrackingCategoriesPayload
    {
        [JsonPropertyName("TrackingCategories")]
        public List<XeroTrackingCategoryPayload>? TrackingCategories { get; set; }
    }

    private sealed class XeroTrackingCategoryPayload
    {
        [JsonPropertyName("TrackingCategoryID")]
        public string? TrackingCategoryID { get; set; }

        [JsonPropertyName("Name")]
        public string? Name { get; set; }

        [JsonPropertyName("Status")]
        public string? Status { get; set; }

        [JsonPropertyName("Options")]
        public List<XeroTrackingOptionPayload>? Options { get; set; }
    }

    private sealed class XeroTrackingOptionPayload
    {
        [JsonPropertyName("TrackingOptionID")]
        public string? TrackingOptionID { get; set; }

        [JsonPropertyName("Name")]
        public string? Name { get; set; }

        [JsonPropertyName("Status")]
        public string? Status { get; set; }
    }

    private sealed class XeroCurrenciesPayload
    {
        [JsonPropertyName("Currencies")]
        public List<XeroCurrencyPayload>? Currencies { get; set; }
    }

    private sealed class XeroCurrencyPayload
    {
        [JsonPropertyName("Code")]
        public string? Code { get; set; }

        [JsonPropertyName("Description")]
        public string? Description { get; set; }
    }

    private sealed class XeroTokenPayload
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }

        [JsonPropertyName("token_type")]
        public string? TokenType { get; set; }

        [JsonPropertyName("scope")]
        public string? Scope { get; set; }
    }

    private sealed class XeroTenantPayload
    {
        public string? Id { get; set; }
        public string? TenantId { get; set; }
        public string? TenantName { get; set; }
        public string? TenantType { get; set; }
        public string? AuthEventId { get; set; }
    }

    private sealed class XeroBankTransactionsPayload
    {
        [JsonPropertyName("BankTransactions")]
        public List<XeroBankTransactionPayload>? BankTransactions { get; set; }
    }

    private sealed class XeroBankTransactionPayload
    {
        public string? BankTransactionID { get; set; }
    }

    private sealed class XeroInvoicesPayload
    {
        [JsonPropertyName("Invoices")]
        public List<XeroInvoicePayload>? Invoices { get; set; }
    }

    private sealed class XeroInvoicePayload
    {
        public string? InvoiceID { get; set; }
        public string? InvoiceNumber { get; set; }
    }

    private sealed class XeroAccountsPayload
    {
        public List<XeroAccountPayload>? Accounts { get; set; }
    }

    private sealed class XeroAccountPayload
    {
        public string? AccountId { get; set; }
        public string? Code { get; set; }
        public string? Name { get; set; }
        public string? Type { get; set; }
        public string? Status { get; set; }
        public bool? EnablePaymentsToAccount { get; set; }
        // A code such as "BANKCURRENCYGAIN" on Xero's own accounts; absent on
        // every account the org created.
        public string? SystemAccount { get; set; }
    }

    private sealed class XeroProjectsPayload
    {
        public List<XeroProjectPayload>? Items { get; set; }
        public List<XeroProjectPayload>? Projects { get; set; }
    }

    private sealed class XeroProjectPayload
    {
        public string? ProjectId { get; set; }
        public string? Name { get; set; }
        public string? Status { get; set; }
        public string? State { get; set; }
    }
}

using AltomateHR.Api.Modules.Xero.Dtos;

namespace AltomateHR.Api.Modules.Xero;

public interface IXeroClient
{
    // The three calls that identify the APP rather than a connection take its
    // credentials: which app depends on the company (see IXeroAppResolver).
    // Everything else only needs the connection's access token.
    string BuildAuthorizationUrl(XeroAppCredentials app, string state);
    Task<XeroTokenResponse> ExchangeCodeAsync(XeroAppCredentials app, string code);
    Task<XeroTokenResponse> RefreshTokenAsync(XeroAppCredentials app, string refreshToken);
    Task<List<XeroTenantResponse>> GetTenantsAsync(string accessToken);

    // Removes this app's access to one Xero org — it disappears from the org's
    // "Connected apps" in Xero and the tokens stop working. Takes Xero's
    // CONNECTION id (the `id` from /connections), not the tenant id.
    Task DeleteConnectionAsync(string accessToken, string connectionId);
    Task<List<XeroAccountResponse>> GetAccountsAsync(string accessToken, string tenantId);

    // The currencies the Xero org is subscribed to. Anything else is refused
    // when a bill is pushed, so this is what a claim may legally be filed in.
    Task<List<XeroCurrencyResponse>> GetCurrenciesAsync(string accessToken, string tenantId);
    Task<List<XeroProjectResponse>> GetProjectsAsync(string accessToken, string tenantId);

    // Raw bytes of a file in Xero Files. Used to PROXY attachments to the
    // browser so the OAuth token never leaves the server. Null when Xero
    // reports the file is missing.
    Task<XeroFileContent?> GetFileContentAsync(string accessToken, string tenantId, string fileId);

    // The id of a named folder in Xero Files, creating it if it isn't there.
    //
    // Null when the tenant did not grant the `files` scope: the caller uploads
    // to the inbox instead of failing, which is what Xero does with a file that
    // names no folder.
    Task<string?> EnsureFolderAsync(string accessToken, string tenantId, string folderName);

    // Upload bytes to Xero Files. `folderId` null puts it in the inbox.
    Task<XeroUploadedFile> UploadFileAsync(
        string accessToken, string tenantId, string? folderId,
        byte[] content, string fileName, string contentType);

    // Attach a file already in Xero Files to a bill or a spend money
    // transaction, so it shows in that record's Files panel.
    Task AssociateFileAsync(
        string accessToken, string tenantId, string fileId, string objectId, XeroAttachTarget target);

    // Add a note to a bill's or spend money transaction's History & Notes.
    // Xero has no way to edit or remove one afterwards.
    Task AddNoteAsync(
        string accessToken, string tenantId, string objectId, XeroAttachTarget target, string note) =>
        throw new NotSupportedException();   // default for test doubles

    // Creates an accounts-payable bill (Xero calls it an ACCPAY Invoice).
    // Returns the bill's id and human reference so the caller can link to it.
    Task<XeroBillResponse> CreateBillAsync(string accessToken, string tenantId, XeroBillRequest bill);

    // Records money that already left a company bank account (Xero: a SPEND
    // bank transaction). The company-paid counterpart to CreateBillAsync.
    Task<XeroSpendResponse> CreateSpendAsync(string accessToken, string tenantId, XeroSpendRequest spend);

    // Post a payroll run as a manual journal. Gated behind a different Xero
    // permission from invoices — the same token that posts bills can be
    // refused here, so the client re-packs that 401 with the actual fix.
    Task<XeroManualJournalResponse> CreateManualJournalAsync(
        string accessToken, string tenantId, XeroManualJournalRequest journal);

    // The org's tracking categories and their options, so payroll can map its
    // project dimension onto every journal line.
    Task<List<XeroTrackingCategoryResponse>> GetTrackingCategoriesAsync(
        string accessToken, string tenantId);
}

public sealed record XeroFileContent(byte[] Content, string ContentType, string FileName);

// Which kind of Xero record a file or note goes on: a bill is an Invoice
// (ACCPAY), a company-paid spend is a BankTransaction. The names are Xero's own
// "ObjectGroup" for a file association.
public enum XeroAttachTarget { Invoice, BankTransaction }

public sealed record XeroTokenResponse(
    string AccessToken,
    string RefreshToken,
    int ExpiresIn,
    string TokenType,
    string Scope);

public sealed record XeroTenantResponse(
    string Id,
    string TenantId,
    string TenantName,
    string? TenantType,
    // The sign-in that created or last re-authorised this connection. Xero's
    // /connections returns EVERY org this app has ever been connected to, so
    // this is what identifies the one(s) the admin just chose — matched
    // against the access token's authentication_event_id.
    string? AuthEventId = null);

public sealed record XeroAccountResponse(
    string AccountId,
    string Code,
    string Name,
    string Type,
    string Status,
    bool? EnablePaymentsToAccount,
    // Xero's own accounts (Bank Revaluations, Rounding, Unrealised Currency
    // Gains…). Some carry an expense type, but a manual journal line coded to
    // one is rejected, and nobody files a claim against them.
    bool SystemAccount = false);

public sealed record XeroProjectResponse(
    string ProjectId,
    string Name,
    string Status);

public record XeroUploadedFile(string FileId, string FileName);

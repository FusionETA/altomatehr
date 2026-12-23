using AltomateHR.Api.Modules.Xero.Dtos;

namespace AltomateHR.Api.Modules.Xero;

// Just the upload, for the storage classes.
//
// Narrow on purpose: somewhere that saves an MC has no business being able to
// disconnect the org's Xero, and a test of it should not have to stub twenty
// methods it never calls.
public interface IXeroFileUploader
{
    // Put an uploaded file in Xero Files, under `folderName`.
    //
    // Null when this org has no usable Xero connection, or when Xero refuses —
    // NEVER throws. An attachment is a side effect of filing a claim or a leave
    // request, and a Xero outage must not stop someone submitting one. The
    // caller writes to local disk instead.
    Task<XeroUploadedFile?> TryUploadFileAsync(
        string folderName, byte[] content, string fileName, string contentType);
}

// Just the read, for callers that only ever proxy a stored file back.
//
// Narrow for the same reason as IXeroFileUploader: attendance serving a clock
// photo has no business being able to disconnect the org's Xero, and its tests
// should not have to stub twenty methods they never call.
public interface IXeroFileReader
{
    // Raw bytes of a file in Xero Files, for the CURRENT org's connection.
    // Modules go through here rather than IXeroClient so connection lookup
    // and token refresh stay in one place. Null when this org has no usable
    // connection, or Xero reports the file is gone.
    Task<XeroFileContent?> GetFileContentAsync(string fileId);
}

public interface IXeroService : IXeroFileUploader, IXeroFileReader
{
    Task<XeroConnectUrlDto> CreateConnectUrlAsync(string? returnUrl);
    Task<string> CompleteCallbackAsync(string code, string state);
    Task<XeroStatusDto> GetStatusAsync();
    Task DisconnectAsync();

    // A sign-in that came back with several Xero orgs: connect the one picked
    // (from XeroStatusDto.PendingChoice), or drop the sign-in. False when there
    // is no such sign-in any more, or the org isn't one of its choices.
    Task<bool> ChooseTenantAsync(string tenantId) => Task.FromResult(false);   // default for test doubles
    Task CancelPendingChoiceAsync() => Task.CompletedTask;
    Task<XeroSyncAccountsResultDto> SyncAccountsAsync();

    // The currencies the connected Xero org is subscribed to. Empty when there
    // is no connection.
    Task<IReadOnlyList<XeroCurrencyResponse>> GetCurrenciesAsync();
    Task<XeroSyncProjectsResultDto> SyncProjectsAsync();


    // Push a bill for the CURRENT org. Throws XeroConnectionException when the
    // org has no Xero connection — callers surface that as "connect Xero first"
    // rather than as a claim-level failure, because it is neither.
    Task<XeroBillResponse> CreateBillAsync(XeroBillRequest bill);

    Task<XeroSpendResponse> CreateSpendAsync(XeroSpendRequest spend);

    // Attach a Xero Files file to a bill or spend money just created, so the
    // receipt sits in its Files panel. False when it couldn't — NEVER throws:
    // the record already exists in Xero, and a missing attachment must not
    // turn a successful sync into a failed one.
    Task<bool> TryAttachFileAsync(string fileId, string objectId, XeroAttachTarget target);

    // Add a note to that bill's or spend's History & Notes. False when it
    // couldn't — NEVER throws, for the same reason as the attachment above.
    Task<bool> TryAddNoteAsync(string objectId, XeroAttachTarget target, string note) =>
        Task.FromResult(false);   // default for test doubles

    // Whether the current org could sync at all, so a UI can say "connect Xero"
    // instead of offering a button that can only fail.
    // Post a payroll run's journal. See IXeroClient for the permission Xero
    // requires here that a bill does not.
    Task<XeroManualJournalResponse> CreateManualJournalAsync(XeroManualJournalRequest journal);

    // The org's tracking categories, for mapping the payroll project dimension.
    Task<IReadOnlyList<XeroTrackingCategoryResponse>> GetTrackingCategoriesAsync();
    Task<XeroProjectTrackingDto> GetProjectTrackingAsync();
    // Choosing (or switching) the category also syncs it straight away, so the
    // project list flips to the new category's options without a second step
    // nobody would know to take. Null result when the choice was cleared.
    Task<XeroSyncProjectsResultDto?> SetProjectTrackingCategoryAsync(string? categoryId);

    Task<bool> IsConnectedAsync();
}

using AltomateHR.Api.Modules.Claims.Entities;

namespace AltomateHR.Api.Modules.Claims;

public interface IClaimsRepository
{
    Task<List<Claim>> GetAllAsync();
    Task<List<Claim>> GetByEmployeeIdAsync(string employeeId);
    Task<Claim?> GetByIdAsync(string id);
    Task<Claim?> GetByReceiptUrlAsync(string receiptUrl);
    Task<Claim> AddAsync(Claim claim);
    Task UpdateAsync(Claim claim);

    // Saves an edit of a claim — the fields the claim form fills in, nothing
    // else — but only while no approver has decided it: still pending, at step
    // 0. False when one acted between the edit's read and this save; the stored
    // row is then left untouched. UpdateAsync writes every column, so it would
    // put the claim back to step 0 and wipe that approval.
    Task<bool> SaveEditIfUntouchedAsync(Claim edited);
    Task<bool> DeleteAsync(string id);
}

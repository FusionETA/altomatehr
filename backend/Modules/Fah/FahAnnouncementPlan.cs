namespace AltomateHR.Api.Modules.Fah;

// An announcement the admin asked FAH to send, held with its card until they
// press Confirm. Exactly these people get it — Confirm re-checks each is still
// current staff the admin may reach, and never adds anyone.
//
// Email: the admin chose bell + email (asked every time). A person in two of
// the companies gets a bell entry in each but one email (Person.Email marks
// where). NoEmail: email was chosen but there's no address to send to.
public sealed record FahAnnouncementPlan(
    string GroupId,
    string Title,
    string Message,
    bool Email,
    string FilterJson,
    IReadOnlyList<FahAnnouncementCompany> Companies)
{
    public int People => Companies.SelectMany(c => c.People).Select(p => p.UserId).Distinct(StringComparer.Ordinal).Count();
    public int Emails => Companies.Sum(c => c.People.Count(p => p.Email));
}

public sealed record FahAnnouncementCompany(
    string OrganizationId,
    string Company,
    IReadOnlyList<FahAnnouncementPerson> People,
    IReadOnlyList<string> Notes);

public sealed record FahAnnouncementPerson(string UserId, string Name, bool Email, bool NoEmail);

namespace AltomateHR.Api.Modules.Payroll;

// The coded choices on Form E's Basic Particulars (C.P.8 - Pin. 2025, items 3,
// 4, 5 and 13), as LHDN numbers them now.
//
// Company profiles carried over from the previous system hold an OLDER
// numbering — "6 - Company" is 4 today, "03 - C" kept its number but "04 - D"
// is 02 — so a stored value is recognised by its words and never by its digit.
// One with no counterpart today (receivership, the paper CP8D) is left as it
// is, so the screen can show what needs choosing again.
public static class FormECodes
{
    public static readonly IReadOnlyList<string> Categories =
    [
        "1 - Government",
        "2 - Statutory Body",
        "3 - Local Authority",
        "4 - Private Sector (Company)",
        "5 - Private Sector (Other than Company)",
        "6 - Special Class Employer",
    ];

    public static readonly IReadOnlyList<string> Statuses =
    [
        "1 - In Operation",
        "2 - Dormant",
        "3 - In the Process of Winding Up",
    ];

    // Item 5's codes. LHDN folded SG and OG into IG.
    public static readonly IReadOnlyList<string> TinTypes =
    [
        "01 - IG", "02 - D", "03 - C", "04 - J", "05 - F", "06 - TP", "07 - TA",
        "08 - TC", "09 - CS", "10 - TR", "11 - PT", "12 - TN", "13 - LE",
    ];

    public static readonly IReadOnlyList<string> Cp8dFurnishing =
    [
        "1 - Via e-Data Praisi / e-CP8D",
        "2 - Exempted",
    ];

    private static readonly IReadOnlyDictionary<string, string> Renamed =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["1 - Statutory Body"] = "2 - Statutory Body",
            ["2 - Government Department"] = "1 - Government",
            ["6 - Company"] = "4 - Private Sector (Company)",
            ["4 - In Liquidation"] = "3 - In the Process of Winding Up",
            ["01 - SG"] = "01 - IG",
            ["02 - OG"] = "01 - IG",
            ["04 - D"] = "02 - D",
            ["06 - TR"] = "10 - TR",
            ["07 - LE"] = "13 - LE",
        };

    // The stored choice in today's numbering. Unchanged when it is current
    // already, or when nothing on today's form matches it.
    public static string? Current(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        var value = stored.Trim();
        return Renamed.GetValueOrDefault(value, value);
    }

    // The same, for printing: null unless today's form has that choice.
    public static string? OnForm(string? stored, IReadOnlyList<string> choices) =>
        Current(stored) is { } value && choices.Contains(value, StringComparer.OrdinalIgnoreCase) ? value : null;
}

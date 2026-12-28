// Choices for the Form E / CP8D employer fields, in LHDN's present numbering
// (C.P.8 - Pin. 2025). The same strings are in the server's FormECodes, which
// also turns the previous system's older numbering into these as it is read.
export const REFERENCE_TYPE_OPTIONS = [
  { value: "01 - IG", label: "01 - IG (Individual)" },
  { value: "02 - D", label: "02 - D (Partnership)" },
  { value: "03 - C", label: "03 - C (Company)" },
  { value: "04 - J", label: "04 - J" },
  { value: "05 - F", label: "05 - F (Co-operative society)" },
  { value: "06 - TP", label: "06 - TP" },
  { value: "07 - TA", label: "07 - TA" },
  { value: "08 - TC", label: "08 - TC" },
  { value: "09 - CS", label: "09 - CS" },
  { value: "10 - TR", label: "10 - TR (Trust body)" },
  { value: "11 - PT", label: "11 - PT" },
  { value: "12 - TN", label: "12 - TN" },
  { value: "13 - LE", label: "13 - LE (Limited liability partnership)" },
];

export const EMPLOYER_CATEGORY_OPTIONS = [
  "1 - Government",
  "2 - Statutory Body",
  "3 - Local Authority",
  "4 - Private Sector (Company)",
  "5 - Private Sector (Other than Company)",
  "6 - Special Class Employer",
].map((value) => ({ value, label: value }));

export const EMPLOYER_STATUS_OPTIONS = [
  "1 - In Operation",
  "2 - Dormant",
  "3 - In the Process of Winding Up",
].map((value) => ({ value, label: value }));

export const CP8D_FURNISH_TYPE_OPTIONS = [
  "1 - Via e-Data Praisi / e-CP8D",
  "2 - Exempted",
].map((value) => ({ value, label: value }));

/**
 * The options, plus a saved choice LHDN no longer offers (such as "2 - Via
 * paper form"), so the field shows it as needing a new pick, not as empty.
 */
export function withSaved<T extends { value: string; label: string }>(
  options: T[],
  saved: string | null,
) {
  if (!saved || options.some((option) => option.value === saved)) return options;
  return [
    ...options,
    { value: saved, label: `${saved} (no longer on Form E, choose again)`, disabled: true },
  ];
}

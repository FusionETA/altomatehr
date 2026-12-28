namespace AltomateHR.Api.Modules.LhdnForms;

// Per-employee LHDN statutory PDFs, one per event: a new hire (CP22), a
// cessation (CP22A), leaving Malaysia (CP21), a handover to the next employer
// (TP3), an on-request MTD statement (PCB 2(II)), or the year's statement of
// remuneration (EA).
//
// EA, PCB 2(II) and TP3 are drawn in LHDN's own layout. CP22, CP22A and CP21
// are AltomateHR summaries of the fields: HR copies them into LHDN's online
// form (e-CP22, e-SPC), and the PDF itself is not accepted.
public enum LhdnFormKind
{
    PCB2II,
    CP22,
    CP22A,
    CP21,
    TP3,
    EA,
}

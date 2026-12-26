using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Pdf;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace AltomateHR.Api.Modules.LhdnForms.Pdf;

// Borang PCB/TP3 (1/2026) — what an employee earned, and what was deducted, at
// their previous employers this year, so the next employer's PCB carries on
// from it. In LHDN's layout and wording (the form is Malay only), drawn like
// Borang TP1, whose items Bahagian D shares.
//
// We are "Majikan Terdahulu 1". An employer before us this year (A3 / A4) and
// the declaration are the employee's to complete: the form is theirs, and must
// not assert a signature nobody gave.
public static class Tp3Pdf
{
    public static byte[] Render(LhdnFormPayload p) => Build(p).GeneratePdf();

    // The document itself, for rasterising in a visual check.
    public static IDocument Build(LhdnFormPayload p) =>
        Document.Create(doc => doc.Page(page =>
        {
            PayrollPdfShared.Frame(page);
            page.MarginHorizontal(34);
            page.Header().Element(Header);
            page.Content().Element(c => Body(c, p, Tp3Form.From(p.Ytd)));
            page.Footer().Element(c => PayrollPdfShared.Footer(c,
                $"Borang PCB/TP3 (1/2026) · {p.Employee.Name} · {p.Year} · "
                + $"dijana {PayrollPdfShared.Date(p.GeneratedAt)}"));
        }));

    private static void Header(IContainer container) =>
        container.PaddingBottom(6).Column(col =>
        {
            col.Item().AlignRight().Text("BORANG PCB/TP3 (1/2026)").FontSize(10).Bold();
            col.Item().PaddingTop(4).AlignCenter().Text("LEMBAGA HASIL DALAM NEGERI MALAYSIA").FontSize(9).Bold();
            col.Item().AlignCenter().Text(
                "BORANG MAKLUMAT BERKAITAN PENGGAJIAN DENGAN MAJIKAN-MAJIKAN TERDAHULU").FontSize(8).SemiBold();
            col.Item().AlignCenter().Text(
                "DALAM TAHUN SEMASA BAGI TUJUAN POTONGAN CUKAI BULANAN (PCB)").FontSize(8).SemiBold();
            col.Item().AlignCenter().Text(
                "KAEDAH-KAEDAH CUKAI PENDAPATAN (POTONGAN DARIPADA SARAAN) 1994").FontSize(8).SemiBold();
            col.Item().AlignCenter().Text(
                "Borang ini ditetapkan di bawah seksyen 152 Akta Cukai Pendapatan (ACP) 1967")
                .FontSize(7).FontColor(PayrollPdfShared.Muted);
        });

    private static void Body(IContainer container, LhdnFormPayload p, Tp3Form form) =>
        container.Column(col =>
        {
            if (!p.HasPayrollHistory) col.Item().Element(LhdnPdfShared.PayrollHistoryDisclaimer);

            Tp1FormPdf.Band(col, "BAHAGIAN A: MAKLUMAT MAJIKAN");
            Tp1FormPdf.Kv(col, "A1", "Nama Majikan Terdahulu 1", p.Employer.EmployerName ?? p.OrganizationName);
            Tp1FormPdf.Kv(col, "A2", "No. Pengenalan Cukai (TIN)", p.Employer.EmployerTin);
            Tp1FormPdf.Kv(col, "A3", "Nama Majikan Terdahulu 2", null);
            Tp1FormPdf.Kv(col, "A4", "No. Pengenalan Cukai (TIN)", null);
            Note(col, "*Sila gunakan lampiran tambahan bagi majikan seterusnya");

            Tp1FormPdf.Band(col, "BAHAGIAN B: MAKLUMAT INDIVIDU");
            Tp1FormPdf.Kv(col, "B1", "Nama", p.Employee.Name);
            Tp1FormPdf.Kv(col, "B2", "No. Kad Pengenalan / Pasport", p.Employee.IdNumber);
            Tp1FormPdf.Kv(col, "B3", "No. Pengenalan Cukai (TIN)", p.Employee.IncomeTaxNumber);

            Tp1FormPdf.Band(col,
                "BAHAGIAN C: MAKLUMAT SARAAN / KWSP / ZAKAT / PCB (Jumlah keseluruhan daripada majikan-majikan terdahulu)");
            // LHDN asks for every previous employer's total; we only know ours.
            Note(col, $"Amaun di bawah ialah bagi Majikan Terdahulu 1 sahaja, tahun {p.Year}. "
                      + "Tambah amaun Majikan Terdahulu 2 jika ada.");
            Amounts(col,
            [
                new("C1", "Jumlah saraan kasar bulanan dan saraan tambahan termasuk elaun / perkuisit / pemberian / "
                          + "manfaat yang dikenakan cukai", null, 0m, form.Remuneration, false),
                new("C2", "Jumlah elaun / perkuisit / pemberian / manfaat yang dikecualikan cukai:", null, 0m, 0m, false),
                new("i", "Elaun perjalanan, kad petrol atau elaun petrol dan fi tol atas urusan rasmi",
                    null, 0m, form.ExemptTravel, true),
                new("ii", "Elaun penjagaan anak", null, 0m, form.ExemptChildcare, true),
                // Payroll has no category for the employer's own products.
                new("iii", "Produk yang dikeluarkan oleh perniagaan majikan yang diberi secara percuma atau diberi "
                           + "pada harga diskaun", null, 0m, 0m, true),
                new("iv", "Perkuisit dalam bentuk tunai / barangan berkaitan dengan pencapaian perkhidmatan lalu, "
                          + "anugerah khidmat cemerlang, anugerah inovasi atau anugerah produktiviti atau perkhidmatan "
                          + "lama dengan syarat pekerja tersebut telah berkhidmat lebih daripada 10 tahun",
                    null, 0m, form.ExemptAwards, true),
                new("v", "Lain-lain elaun / perkuisit / pemberian / manfaat yang dikecualikan cukai",
                    null, 0m, form.ExemptOther, true),
                new("C3", "Jumlah caruman KWSP atau Kumpulan Wang Lain Yang Diluluskan ke atas semua saraan "
                          + "(saraan bulanan dan saraan tambahan)", null, 0m, form.Epf, false),
                new("C4", "Zakat dan levi:", null, 0m, 0m, false),
                new("i", "Jumlah Zakat", null, 0m, form.Zakat, true),
                new("ii", "Levi pelepasan bagi perjalanan umrah / perjalanan tujuan keagamaan agama lain "
                          + "(Terhad 2 kali tuntutan seumur hidup)", null, 0m, form.DepartureLevy, true),
                new("C5", "Jumlah PCB (tidak termasuk CP38)", null, 0m, form.Pcb, false),
            ], withLimit: false, "AMAUN TERKUMPUL (RM)");

            Tp1FormPdf.Band(col,
                "BAHAGIAN D: MAKLUMAT POTONGAN (Jumlah keseluruhan daripada majikan-majikan terdahulu)");
            Amounts(col, form.Reliefs, withLimit: true, "POTONGAN TERKUMPUL (RM)");

            // The declaration stays with its signature.
            col.Item().ShowEntire().Column(e =>
            {
                Tp1FormPdf.Band(e, "BAHAGIAN E: AKUAN PEKERJA");
                e.Item().PaddingVertical(3).Text(
                    "Saya mengakui bahawa semua maklumat yang dinyatakan dalam borang ini adalah benar, betul dan lengkap. "
                    + "Sekiranya maklumat yang diberikan tidak benar, tindakan mahkamah boleh diambil ke atas saya di bawah "
                    + "perenggan 113(1)(b) Akta Cukai Pendapatan 1967.").FontSize(7.5f);
                e.Item().PaddingTop(14).Row(row =>
                {
                    row.RelativeItem().Text("Tarikh: ______________________").FontSize(8);
                    row.RelativeItem().AlignRight().Text("Tandatangan: ______________________").FontSize(8);
                });

                e.Item().PaddingTop(12).Text("NOTA:").FontSize(7.5f).Bold();
                Note(e, "Borang ini hendaklah diisi oleh pekerja dan satu salinan diserahkan kepada majikan tanpa resit "
                        + "atau dokumen sokongan untuk tujuan pelarasan pengiraan PCB.");
                Note(e, "Majikan hendaklah meminta pekerja mengemukakan borang ini sekiranya pekerja pernah bekerja "
                        + "dengan majikan-majikan lain dalam tahun semasa.");
                Note(e, "Majikan hanya perlu menyimpan borang ini untuk tempoh 7 tahun. Borang ini perlu dikemukakan "
                        + "sekiranya diminta oleh HASiL.");
            });
        });

    private static void Note(ColumnDescriptor col, string text) =>
        col.Item().PaddingVertical(1.5f).Text(text).FontSize(7).FontColor(PayrollPdfShared.Muted);

    private static void Amounts(
        ColumnDescriptor col, IReadOnlyList<Tp1Form.Row> rows, bool withLimit, string heading) =>
        col.Item().Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                c.ConstantColumn(34);
                c.RelativeColumn();
                if (withLimit) c.ConstantColumn(62);
                c.ConstantColumn(100);
            });

            table.Header(h =>
            {
                h.Cell().Element(Tp1FormPdf.HeadCell).Text("");
                h.Cell().Element(Tp1FormPdf.HeadCell).Text("");
                if (withLimit) h.Cell().Element(Tp1FormPdf.HeadCell).AlignRight().Text("HAD TAHUNAN (RM)");
                h.Cell().Element(Tp1FormPdf.HeadCell).AlignRight().Text(heading);
            });

            foreach (var r in rows)
            {
                var indent = r.IsPart ? 12f : 0f;
                table.Cell().Element(Tp1FormPdf.BodyCell).PaddingLeft(indent)
                    .Text(r.IsPart ? $"{r.Ref})" : r.Ref).FontSize(7.5f).Strong(!r.IsPart);
                table.Cell().Element(Tp1FormPdf.BodyCell).PaddingLeft(indent).Text(r.Label).FontSize(7.5f);
                if (withLimit)
                {
                    table.Cell().Element(Tp1FormPdf.BodyCell).AlignRight()
                        .Text(r.Limit is { } l ? PayrollPdfShared.Rm(l) : "").FontSize(7.5f)
                        .FontColor(r.IsPart ? PayrollPdfShared.Muted : PayrollPdfShared.Ink);
                }
                table.Cell().Element(Tp1FormPdf.BodyCell).AlignRight()
                    .Text(Tp1FormPdf.Amount(r.Cumulative)).FontSize(7.5f).Strong(!r.IsPart);
            }
        });
}

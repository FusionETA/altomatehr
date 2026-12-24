using AltomateHR.Api.Modules.Payroll.Entities;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace AltomateHR.Api.Modules.Payroll.Pdf;

// The page after the payslip: what the person still owes on each loan and
// salary advance once this month is paid. Everything is from the snapshot on
// the payslip, so a reprint shows the balance as it was.
internal static class LoanStatementPdf
{
    public static void Body(IContainer container, PayslipPdfModel model)
    {
        var p = model.Payslip;

        container.Column(col =>
        {
            col.Item().PaddingBottom(6).Row(row =>
            {
                row.RelativeItem().Text(model.OrganizationName).FontSize(13).Bold();
                row.ConstantItem(200).AlignRight().Column(right =>
                {
                    right.Item().AlignRight().Text("Loan & advance statement").FontSize(9).SemiBold();
                    right.Item().AlignRight().Text($"After {model.PeriodLabel} payroll")
                        .FontSize(8).FontColor(PayrollPdfShared.Muted);
                });
            });
            col.Item().BorderBottom(1.5f).BorderColor(PayrollPdfShared.Accent).PaddingBottom(2);

            col.Item().PaddingTop(10).Column(who =>
            {
                PayrollPdfShared.Field(who, "Employee",
                    AltomateHR.Api.Common.PersonName.WithNickname(p.SnapshotName, model.Nickname));
                PayrollPdfShared.Field(who, "Employee ID", p.SnapshotEmployeeNumber);
            });

            col.Item().PaddingTop(12).Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.RelativeColumn(2.4f);
                    for (var i = 0; i < 5; i++) c.RelativeColumn(1.35f);
                    c.RelativeColumn(1.1f);
                });

                table.Header(h =>
                {
                    Head(h.Cell(), "Loan or advance", right: false);
                    Head(h.Cell(), "Amount (RM)");
                    Head(h.Cell(), $"Paid in {model.PeriodLabel}");
                    Head(h.Cell(), "Paid from salary so far");
                    Head(h.Cell(), "Paid another way");
                    Head(h.Cell(), "Balance (RM)");
                    Head(h.Cell(), "Payments left");
                });

                foreach (var loan in model.Loans)
                {
                    Cell(table.Cell()).Column(c =>
                    {
                        c.Item().Text(loan.Type == EmployeeLoanType.ADVANCE ? "Salary advance" : "Staff loan")
                            .FontSize(8.5f).SemiBold();
                        if (loan.PaidOutOn is { } on)
                            c.Item().Text($"Received {PayrollPdfShared.Date(on.ToDateTime(TimeOnly.MinValue))}")
                                .FontSize(7.5f).FontColor(PayrollPdfShared.Muted);
                        if (loan.NotPlanned > 0m)
                            c.Item().Text($"RM {PayrollPdfShared.Rm(loan.NotPlanned)} not planned for any month yet")
                                .FontSize(7.5f).FontColor(PayrollPdfShared.Muted);
                    });
                    Amount(table.Cell(), loan.Principal);
                    Amount(table.Cell(), loan.PaidThisMonth);
                    Amount(table.Cell(), loan.Principal - loan.RepaidOutside - loan.Balance);
                    Amount(table.Cell(), loan.RepaidOutside);
                    Amount(table.Cell(), loan.Balance, bold: true);
                    Cell(table.Cell()).AlignRight().Text(
                        loan.Balance == 0m ? "Finished"
                        : loan.Stopped ? "Stopped"
                        : loan.Paused ? $"{loan.PaymentsLeft} (paused)"
                        : loan.PaymentsLeft.ToString()).FontSize(8.5f);
                }

                if (model.Loans.Count > 1)
                {
                    Cell(table.Cell()).Text("Total").FontSize(8.5f).SemiBold();
                    Amount(table.Cell(), model.Loans.Sum(l => l.Principal), bold: true);
                    Amount(table.Cell(), model.Loans.Sum(l => l.PaidThisMonth), bold: true);
                    Amount(table.Cell(), model.Loans.Sum(l => l.Principal - l.RepaidOutside - l.Balance), bold: true);
                    Amount(table.Cell(), model.Loans.Sum(l => l.RepaidOutside), bold: true);
                    Amount(table.Cell(), model.Loans.Sum(l => l.Balance), bold: true);
                    Cell(table.Cell()).Text(string.Empty);
                }
            });

            col.Item().PaddingTop(12).Text(
                    $"“Paid another way” is money repaid in cash or by transfer by {PayrollPdfShared.Date(MonthEnd(p))} "
                    + $"and recorded before this statement was prepared on {PayrollPdfShared.Date(p.CreatedAt.AddHours(8))}. "
                    + "This statement is separate from your payslip: you can leave it out when you give your payslip to someone else.")
                .FontSize(7.5f).FontColor(PayrollPdfShared.Muted);
        });
    }

    private static DateTime MonthEnd(Payslip p) =>
        new DateTime(p.PeriodYear, p.PeriodMonth, 1).AddMonths(1).AddDays(-1);

    private static IContainer Cell(IContainer cell) =>
        cell.BorderBottom(0.5f).BorderColor(PayrollPdfShared.Rule).PaddingVertical(5).PaddingHorizontal(3);

    private static void Head(IContainer cell, string text, bool right = true)
    {
        var box = cell.Background(PayrollPdfShared.PanelBg).BorderBottom(1).BorderColor(PayrollPdfShared.Rule)
            .PaddingVertical(5).PaddingHorizontal(3).AlignBottom();
        (right ? box.AlignRight() : box).Text(t =>
        {
            if (right) t.AlignRight();
            t.Span(text).FontSize(7.5f).SemiBold().FontColor(PayrollPdfShared.Muted);
        });
    }

    private static void Amount(IContainer cell, decimal value, bool bold = false)
    {
        var text = Cell(cell).AlignRight().Text(PayrollPdfShared.Rm(value)).FontSize(8.5f);
        if (bold) text.SemiBold();
    }
}

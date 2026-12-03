// What a WhatsApp group can be sent — the server's WhatsAppNotifications keys,
// in picker order, grouped for the "Choose notifications" pop-up.

export type WhatsAppNotificationOption = { key: string; label: string; hint: string };

export const WHATSAPP_NOTIFICATION_SECTIONS: { title: string; items: WhatsAppNotificationOption[] }[] = [
  {
    title: "Payroll",
    items: [
      { key: "payroll-approved", label: "Payroll approved", hint: "A run approved, with headcount and net pay." },
      { key: "payroll-deleted-reverted", label: "Payroll deleted or reverted", hint: "A draft run deleted, or an approved run sent back to draft." },
      { key: "payslip-emails-failed", label: "Payslip emails failed", hint: "Some payslip emails couldn't be sent, with the reasons." },
    ],
  },
  {
    title: "Decisions",
    items: [
      { key: "leave-decided", label: "Leave approved or rejected", hint: "Who, which leave, the dates, and who decided." },
      { key: "claim-decided", label: "Claim approved or rejected", hint: "Who, what for, and the amount." },
      { key: "attendance-rejected", label: "Attendance rejected", hint: "A clock-in or break refused, with the reason." },
    ],
  },
  {
    // Day-to-day: can be a lot of messages in a big company (every clock-in).
    title: "Activity",
    items: [
      { key: "sign-in", label: "Sign-ins", hint: "Who signed in and how. Busy companies sign in a lot." },
      { key: "leave-applied", label: "Leave applied", hint: "Who, which leave and the dates, when they apply." },
      { key: "claim-submitted", label: "Claim submitted", hint: "Who, what for and the amount, when they submit." },
      {
        key: "clock-in-out",
        label: "Clock in / clock out",
        hint: "Every clock-in (with minutes late) and clock-out — one message each, so many a day.",
      },
    ],
  },
  {
    title: "Other",
    items: [
      { key: "xero-reconnect", label: "Xero needs reconnecting", hint: "Xero disconnected; nothing syncs until an admin reconnects." },
      { key: "daily-summary", label: "6pm daily summary", hint: "The day's sign-ins, payroll, leave, claims and clock-ins — one message for the whole group." },
    ],
  },
];

export const WHATSAPP_NOTIFICATIONS = WHATSAPP_NOTIFICATION_SECTIONS.flatMap((s) => s.items);

// What a new group starts with — what groups got before the choice existed.
export const DEFAULT_WHATSAPP_NOTIFICATIONS = [
  "payroll-approved",
  "leave-decided",
  "claim-decided",
  "attendance-rejected",
  "daily-summary",
];

export const notificationLabel = (key: string) =>
  WHATSAPP_NOTIFICATIONS.find((n) => n.key === key)?.label ?? key;

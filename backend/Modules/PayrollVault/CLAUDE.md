# Modules/PayrollVault — context for Claude

Per-company encryption of payroll figures at rest. Opt-in, **off by default**,
and offered at all only where `PayrollVault:Available` is true (false in
production `appsettings.json` until it is launched). Design and decisions:
`PLAN.md` → "Payroll Vault".

## How it fits together

| Piece | What it does |
|---|---|
| `VaultCrypto` | Pure crypto: AES-256-GCM `Seal/Open`, X25519 `SealTo/OpenWith`, Argon2id `DeriveFromPassword`, recovery code. Every sealed value carries a context (`VaultContexts`) naming what and whose it is. |
| `VaultCompanyKey` / `VaultUserKey` | The company key exists only sealed: to each admin's public key (`WrappedCompanyKey`) and to the recovery code. Each person's private key is sealed by their password. |
| `VaultKeyStore` | Unlocked keys, in process memory, per sign-in session (company key + the person's own key). 30 min idle / 12 h max; wiped on sign-out, lock, lost access. Each is also kept **sealed** (`VaultSessionKey`, written by `VaultKeyBackupWriter`) under a per-session secret held only in memory and in the browser's httpOnly `ahr_vault_session` cookie (Path=/auth), so a restart (every deploy) costs nobody a password: the next `/auth/refresh` restores them (`VaultSessionOpener.SessionResumedAsync`, which re-checks access first). |
| `VaultSessionOpener` | The ONE place a password opens keys: at sign-in (`IPasswordSignInHook` — every company the person is in, so a later company switch, which has no password, finds them open), the Unlock box, an employee's "open my payslips". Re-locks on password change; renews the key pair (and makes the employee's copies at once, if any admin is unlocked) when an admin sets someone's password. |
| `AppDbContext.Vault.cs` | EF hooks: unseal `[VaultSealed]` properties as rows load, seal them as rows save. Above the repositories nothing knows. |
| `VaultJobRunner` | Background: seal a company's existing rows (turn on), unseal them (turn off), make employees' own copies. Resumes on the next unlock. |
| `[RequiresUnlockedVault]` | On payroll controllers: 423 `payroll_vault_locked` while the caller hasn't unlocked. Support gets 403 `payroll_support_view_only` instead — except on reads marked `[SupportCanView]`. |
| `[SupportCanView]` | On the payroll READS support may see in a vault company: they run with the figures still sealed (0s / nulls), and the frontend's support view (`payroll-vault/lib/support-view.ts`) shows every amount as hidden and offers no buttons. |
| `IPayrollSupportView` | `IsActiveAsync()` — support, vault on and locked, not turning off. For the few money/bank fields that are NOT sealed: loan amounts and warnings (`EmployeeLoanService`) and the payroll debit account (`GetSettingsAsync`) are blanked through it. |

## Rules for code elsewhere

- **A new money / bank / salary field** on a protected entity → `[VaultSealed]`
  it, or it is stored in the clear for vault companies. A new protected
  ENTITY → implement `IVaultSealedEntity`, add a `VaultSealed` column, add it
  to `VaultMigrationRepository` (count + resave) — and `IVaultEmployeeCopy` if
  it belongs to one employee.
- **Never sum, filter or project a `[VaultSealed]` property in SQL** (an
  IQueryable `Sum`, `Where`, `Select(new { p.GrossPay })`). For a vault company
  the column is 0. Load the rows, then work in memory. (`PayslipRepository.
  ComputeYtdAsync` was the one such place; it now loads whole rows.)
- **A row loaded while locked carries empties, not figures.** Anything that
  copies or prints protected values must check (`IEmployeeProfileRepository.
  IsPayrollLocked`, `IPayslipRepository.IsVaultLocked`) and refuse with
  `VaultLockedException` — see the employee transfer, letters and export.
  Saving a locked row's protected fields is refused by the hook itself.
- **Background code has no current company**, so the tenant filter does
  nothing: filter on `OrganizationId` explicitly (as every method in
  `VaultMigrationRepository` does).
- **EF + .NET 10:** `array.Contains(x)` inside a query binds to the span
  overload, which EF can't translate — use a `List<T>`.

## Known limits

- **Transfers / duplicates INTO a vault company where the person already has a
  sealed profile** are refused (423): the key only works in the caller's own
  current company, and resetting or copying over a locked profile would keep
  the old figures sealed inside it. A scheduled transfer of that kind fails
  each run until it is done by hand by an unlocked admin of the target.
- **The background jobs and a request can touch the same row**: `VaultSealed`
  is a concurrency token, so the loser gets a conflict — a request answers 409
  "try again", a job skips the row and does it next time.
- **One API process**: unlocked keys and the turn-on lock are in-process. A
  second instance behind a load balancer would need both moved (never to a
  shared store that keeps keys).

## What support can and can't do for a vault company

- **Can't** see any payroll figure, salary, bank account or payslip — not in
  the app (support mode can never unlock), not in the database (the columns
  hold 0s; the blobs need a key only the company's admins hold), not via an
  API key or FAH.
- **Can** open Payroll read-only ("Support view: amounts hidden"): the runs,
  their status and who is in them, days worked, loans, the annual-forms
  progress and the settings — every amount shown as ••••••. No changes, no
  downloads, no payslip PDFs or passwords, no portal logins, no Xero.
- **A new payroll read** support should see → `[SupportCanView]` it, and only
  if it returns screen data: never a file (it would be built from 0s), a
  password, a portal login, or anything that works figures out (readiness,
  salary-change hints — they'd call every salary missing). If it returns a
  money or bank field that isn't `[VaultSealed]`, blank it when
  `IPayrollSupportView.IsActiveAsync()`. On the frontend,
  money goes through `rm()` (hidden automatically); a new button that
  changes or downloads checks `usePayrollSupportView()`.
- **Can't** restore anyone's access or recover a lost key. Only an owner
  restores an admin (Payroll → Settings → Payslip password → Payroll Vault →
  Give access); an owner who is locked out uses the company's recovery kit. If
  every owner is locked out and the kit is lost, the figures are gone — for
  everyone, including us.
- **Can** see everything else (employees, attendance, leave, claims, run
  status, the audit log of who unlocked / gave access).
- **Can't** run database fixes on figures (reconciliation scripts, bulk
  corrections): those must be done in the app by an unlocked admin.
- Before a company turns it on, tell them: integrations that read payroll
  (ABPay — refused outright while its key is active — and anything else with
  an API key) stop working for payroll; payslip passwords go on and stay on;
  they must store the recovery kit offline.

## Don't

- Don't log, return or persist a key, password, recovery code or decrypted
  blob. Wipe key bytes (`CryptographicOperations.ZeroMemory`) when done.
- Don't add a way for a password RESET (forgot-password, admin set-password)
  to restore vault access. Access comes back only from an owner or the kit.
- Don't put a key in Redis, a cookie, the database or a background job's
  queue beyond the job's own lifetime. The one exception is deliberate:
  `VaultSessionKey` stores keys SEALED under a secret only the browser's
  cookie holds — the database alone opens nothing. Never store that secret
  server-side, never send it on paths other than `/auth`, and keep every
  removal (`Remove*` on the store) deleting the sealed copies too.

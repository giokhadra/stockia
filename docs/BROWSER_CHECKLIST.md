# Browser checklist (SR-41, item 24)

**Requirement (BRD v1.0, SR-41):** the system runs in common web browsers. Serves BR-6 (be easy to adopt).
**Acceptance criterion:** latest Chrome, Edge and Firefox; screens of at least 1366 × 768.

## 1. Automatic smoke test (d3)

`tests/Stockia.Tests/BrowserSmokeTests.cs` starts the app on a local HTTPS port and, in **Chromium**, **Firefox**
and **Microsoft Edge**, with a **1366 × 768** window:

1. signs in as the administrator;
2. opens every main page of the menu (home, chart of accounts, new journal entry, ledgers, exchange rates, items,
   warehouses, suppliers, purchase invoices, customers, sales invoices, receipts, financial statements, audit log,
   companies, users);
3. saves a journal entry (125.50 debit cash, 125.50 credit sales) and opens it;
4. fails on any page answering 400 or more, any script or console error, or any page wider than the window
   (horizontal scroll).

It runs on every pull request in the **Browser smoke** workflow (`.github/workflows/browser-smoke.yml`).

### Run it on your own computer (Windows, PowerShell)

```powershell
dotnet build -c Release
powershell -ExecutionPolicy Bypass -File tests\Stockia.Tests\bin\Release\net8.0\playwright.ps1 install chromium firefox
$env:STOCKIA_BROWSER_TESTS = "1"
dotnet test -c Release --no-build --filter "FullyQualifiedName~BrowserSmokeTests"
Remove-Item Env:STOCKIA_BROWSER_TESTS
```

Edge is already installed on Windows, so it is not downloaded. Without `STOCKIA_BROWSER_TESTS` the test is skipped,
like the SQL Server tests without `STOCKIA_TEST_CONNECTION`.

## 2. Results

| Browser | Version | Screen | Sign in | Main pages | Save an entry | No horizontal scroll | No errors | Result |
|---|---|---|---|---|---|---|---|---|
| Chrome (Chromium) | | 1366 × 768 | | | | | | |
| Microsoft Edge | | 1366 × 768 | | | | | | |
| Mozilla Firefox | | 1366 × 768 | | | | | | |

Fill the versions from the **Browser smoke** run (or `chrome://version`, `edge://version`, `about:support`).

## 3. Acceptance session with Team ARCS (d4)

Team ARCS uses **their own** browser and screen. For each browser they use:

- [ ] Open the site over HTTPS; the browser shows no certificate warning.
- [ ] Sign in, choose the company.
- [ ] Open the home menu and each page from it; nothing is cut off and there is no sideways scrolling at 1366 × 768.
- [ ] Save a journal entry with two lines; it opens on its own page with the right amounts.
- [ ] Save a purchase invoice and a sales invoice; both open with their totals.
- [ ] Open the financial statements.
- [ ] Sign out.

| Tester | Browser and version | Screen size | All steps passed? | Notes |
|---|---|---|---|---|
| | | | | |

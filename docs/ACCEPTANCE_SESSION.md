# Acceptance session with Team ARCS (SR-36, item 26)

**Requirement (BRD SR-36, Must):** a new accountant shall use the core functions with minimal training.
**Measure:** after a one-hour demo, at least **90%** of test users record an invoice and a payment **unaided**.

## Result (3 December 2026)

**SR-36 accepted by Team ARCS on review.** Team ARCS reviewed the one-hour demo and this session sheet and accepted
SR-36. The timed unaided task of Part C (90% of test users) was **not run**, so no success rate was measured; the
requirement is closed on the client's acceptance, and the missing measure is listed in the known defects.

---

This sheet is for the session with our client, Team ARCS. It holds:

- **Part A**: how to prepare the room and the product (15 minutes before).
- **Part B**: the one-hour demo, minute by minute.
- **Part C**: the unaided task and the observation sheet that measures SR-36.
- **Part D**: the acceptance tests of every Must requirement, for ARCS to pass and sign (DoD d4).

The results of Parts C and D go into the final test report.

---

## Part A. Preparation (15 minutes before)

**Product**

1. SQL Server running (`Get-Service MSSQLSERVER`); every script in `db/` run in order, 001 to the last.
2. `dotnet run --project src/Stockia.Web --launch-profile https`, then open https://localhost:7180.
3. Posting accounts in Demo Company: 311, 401, 411, 4456, 4457, 512, 531, 601, 701 (`stockia_demo_accounts.sql`).
4. Signed in as `admin`, in **Users and roles**: one account per test user (`tester1`, `tester2`…), role
   **Accountant** in Demo Company. Write each login on a card.
5. Ready data:
   - one warehouse;
   - one stock item (*Flour 50 kg*, sale price 15.00, VAT 11%) with stock from a purchase;
   - one service (*Delivery*, 20.00, VAT 0%);
   - one customer (*Byblos Bakery*) and one supplier;
   - one EUR rate in **Exchange rates**.

**Room**

- One computer per test user; a stopwatch; one printed copy of Part C and Part D.
- One team member leads the demo; one observes and fills in Part C; nobody helps during the task.

---

## Part B. The one-hour demo (script)

| Time | Topic | What the presenter does and says | Requirement |
|---|---|---|---|
| 0–5 | What Stockia is | One account, several client companies; each transaction typed once, the entry posted automatically. Sign in, choose the company; the company and role are always shown. | SR-18, SR-33 |
| 5–10 | Chart of accounts | **Chart of accounts**: the posting accounts (411 customers, 701 sales, 531 cash, 512 bank…). A code is unique; an account is deactivated, never deleted. | SR-1 |
| 10–20 | Sales invoice | **Customers**: add a customer. **Sales invoices → New**: customer, one stock line and one service line; leave the number and the price blank (filled in). Save: the totals with VAT, then the customer's balance. | SR-10, SR-4 |
| 20–25 | Stock short | Sell more than the stock: the invoice waits for approval; sign in as `admin` (or a chief accountant) and approve it. | SR-15 |
| 25–35 | Payment received | **Customer receipts → New**: choose the customer; the open invoices and what is due appear; type the amount, choose Cash or Bank, save. The invoice is paid and the balance falls. | SR-11, SR-4 |
| 35–42 | Purchases and supplier payment | **Purchase invoices → New**, then **Supplier payments → New**: a partial payment leaves the rest due. **Stock**: the quantity rose. | SR-7, SR-14, SR-8, SR-16 |
| 42–48 | The books | **Ledgers**: every document already has its entry. **Financial statements**: trial balance and balance sheet both balance. | SR-2, SR-21 |
| 48–53 | Safety | A wrong entry is reversed, never deleted (**Audit log**); a closed month refuses new entries. | SR-6, SR-5 |
| 53–60 | Questions | Answer questions. Then hand each test user their login card for Part C. | — |

---

## Part C. The unaided task (SR-36 measure)

**Instructions read to every test user, word for word:**

> "Sign in with the login on your card. Record a sales invoice to **Byblos Bakery** for **10 bags of Flour 50 kg**
> and **1 Delivery**. Then record that Byblos Bakery **paid the whole invoice by bank**. Tell us when you have
> finished. We cannot help you during the task."

**Rules for the observer**

- No hints, no pointing at the screen. If the test user asks for help, answer "Do what you think is right" and note
  it. A user who needed help **did not succeed**.
- Time limit: 10 minutes.
- Check afterwards, as `admin`:
  - the invoice exists: **Sales invoices**, total 186.50, status Posted;
  - it is fully paid: **Customer receipts**, a receipt of 186.50 for that invoice.

**Success** = both documents saved correctly, within 10 minutes, without help.

**Result** = successes ÷ test users. SR-36 passes at **90% or more**. With fewer than 10 test users, 90% means
**all of them**: 9 out of 10 is 90%, but 4 out of 5 is only 80%.

### Observation sheet

Date: ____________   Observer: ____________________   Presenter: ____________________

| # | Test user (ARCS) | Login | Start | End | Invoice correct (186.50)? | Receipt correct? | Help asked? | Success? | Notes (where they hesitated) |
|---|---|---|---|---|---|---|---|---|---|
| 1 | | tester1 | | | Yes / No | Yes / No | Yes / No | Yes / No | |
| 2 | | tester2 | | | Yes / No | Yes / No | Yes / No | Yes / No | |
| 3 | | tester3 | | | Yes / No | Yes / No | Yes / No | Yes / No | |
| 4 | | tester4 | | | Yes / No | Yes / No | Yes / No | Yes / No | |
| 5 | | tester5 | | | Yes / No | Yes / No | Yes / No | Yes / No | |
| 6 | | tester6 | | | Yes / No | Yes / No | Yes / No | Yes / No | |
| 7 | | tester7 | | | Yes / No | Yes / No | Yes / No | Yes / No | |
| 8 | | tester8 | | | Yes / No | Yes / No | Yes / No | Yes / No | |
| 9 | | tester9 | | | Yes / No | Yes / No | Yes / No | Yes / No | |
| 10 | | tester10 | | | Yes / No | Yes / No | Yes / No | Yes / No | |

**Successes:** ____ out of ____ = ____ %    **SR-36:** Pass (≥ 90%) / Fail

Where test users hesitated (feeds the known-defects list and the Retrospective): ______________________________

---

## Part D. Acceptance tests of the Must requirements (DoD d4)

ARCS runs or watches each check in the product and marks it. The criteria are those of BRD v1.0.

| SR | Acceptance criterion (BRD) | How to check it in Stockia | Pass / Fail | ARCS initials |
|---|---|---|---|---|
| SR-1 | A duplicate account code is rejected; an account with postings cannot be deleted, only deactivated. | **Chart of accounts**: add an existing code (refused); an account offers Deactivate, never Delete. | | |
| SR-2 | An entry with 3 or more lines is saved and appears in the ledger of each account used. | **New journal entry** with 3 lines; open **Ledgers** of each account. | | |
| SR-3 | Posting an unbalanced entry is blocked and a message shows the difference. | Debits 100, credits 90: refused, difference 10.00 shown. | | |
| SR-4 | Saving a sales invoice creates a balanced entry linked to the invoice. | Save a sales invoice; its entry (Dr 411, Cr 701, Cr 4457) is in the ledgers. | | |
| SR-5 | After a month is closed, an entry dated in it is refused; reopening is recorded with its reason. | **Fiscal periods**: close November; post a November entry; reopen with a reason; **Audit log**. | | |
| SR-6 | Each entry shows its history; posted entries have no delete option. | Open an entry: its history; only **Reverse**, no delete. | | |
| SR-7 | A saved purchase invoice appears in the supplier's balance and in accounts payable. | **Purchase invoices → New**; **Suppliers** balance; ledger 401. | | |
| SR-8 | After a partial payment, the invoice shows the remaining amount due. | **Supplier payments → New**, pay part; the invoice shows what is still due. | | |
| SR-10 | A saved sales invoice appears in the customer's balance and in accounts receivable. | **Sales invoices → New**; **Customers** balance; ledger 411. | | |
| SR-11 | A receipt covering two invoices marks both as paid. | **Customer receipts → New**, pay two invoices; no open invoice left. | | |
| SR-13 | A duplicate item code is rejected; an invoice line takes its item's VAT rate. | **Items**: add an existing code; an invoice line shows the item's VAT. | | |
| SR-14 | Recording a purchase of 10 units raises stock by 10 immediately. | Purchase 10 units; **Stock**. | | |
| SR-15 | Selling 12 units with 10 in stock shows a warning and needs confirmation by an authorized role. | Sell 12 with 10 in stock: waiting for approval; an accountant cannot approve; `admin` approves. | | |
| SR-16 | A new purchase or sale is reflected on the stock screen as soon as it is saved. | **Stock** after each document. | | |
| SR-18 | An entry in Company A never appears in Company B's reports. | Switch company: the other company's entries are not there. | | |
| SR-19 | A USD 100 invoice at rate R is posted as 100 × R in base currency and shows both amounts. | A line in EUR at a typed rate; the entry shows both amounts. | | |
| SR-20 | A user sees only assigned companies and only the functions their role allows. | Sign in as `viewer`: read only; **New journal entry** refused. | | |
| SR-21 | Trial balance debits equal credits; the balance sheet balances. | **Financial statements** for the month. | | |
| SR-32 | ≤ 2 s for 95% of saves with 50 concurrent users. | CI run summary: SR-32 load test (95th percentile). | | |
| SR-33 | Every screen and API checks role and company; role-based tests pass with 0 failures. | CI: RoleAccessTests passed; viewer refused live. | | |
| SR-34 | Passwords hashed (bcrypt); all traffic over HTTPS (TLS 1.2+). | Database: password column holds `$2…` hashes; http:// redirects to https://. | | |
| SR-36 | 90% of test users record an invoice and a payment unaided after a one-hour demo. | Part C of this sheet. | | |
| SR-37 | Automatic daily backup; restore tested; data loss ≤ 24 h. | `docs/BACKUP.md`: scheduled task and restore-test log. | | |
| SR-39 | Fixed-point decimal storage; report totals match entries to 0.01. | Statements total = sum of the entries; amounts are DECIMAL(18,2). | | |
| SR-41 | Latest Chrome, Edge and Firefox; screens ≥ 1366 × 768. | Open Stockia in the browser of the test user; `docs/BROWSER_CHECKLIST.md`. | | |

### Sign-off

We, Team ARCS, ran or watched the acceptance tests above on the date below. The results are as marked.

| | Name | Signature | Date |
|---|---|---|---|
| Client representative (Team ARCS) | | | |
| Product Owner (Team Stockia) | Joy Bou Semaan | | |

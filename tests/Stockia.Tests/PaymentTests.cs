using Microsoft.EntityFrameworkCore;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Services;
using Xunit;

namespace Stockia.Tests;

/// <summary>Item 19, SR-8 / UC-4, task 19.1 (d2, written first): a supplier payment is allocated to the supplier's
/// open purchase invoices; a partial payment leaves the rest due on the invoice, nothing can be allocated beyond an
/// invoice's open amount, and saving posts Dr Accounts payable, Cr Cash or Bank (SR-4) and lowers the supplier's balance.</summary>
public class PaymentTests
{
    private record Setup(PaymentService Payments, PurchaseInvoiceService Purchases, StockiaDbContext Db, int A, int B,
        int User, int SupplierId, int OtherSupplierId, PurchaseInvoice Inv1, PurchaseInvoice Inv2, PurchaseInvoice OtherInv,
        PurchaseInvoice InvOfB);

    private static readonly DateTime Nov20 = new(2026, 11, 20), Dec2 = new(2026, 12, 2);

    private static async Task<Setup> Build()
    {
        var db = new StockiaDbContext(new DbContextOptionsBuilder<StockiaDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var a = new Company { Name = "Cedar Foods SARL", BaseCurrency = "USD" };
        var b = new Company { Name = "Byblos Pharma SAL", BaseCurrency = "USD" };
        db.Companies.AddRange(a, b);
        await db.SaveChangesAsync();
        var user = new AppUser { CompanyId = a.Id, Username = "kamal", PasswordHash = "x", DisplayName = "Kamal" };
        db.AppUsers.Add(user);
        foreach (var role in Enum.GetValues<PostingAccount>())
            foreach (var company in new[] { a, b })
                db.Accounts.Add(new Account { CompanyId = company.Id, Code = PostingAccountCodes.CodeOf(role), Name = role.ToString(), Type = "Asset" });
        foreach (var company in new[] { a, b })
            db.Items.Add(new Item { CompanyId = company.Id, Code = "TR", Name = "Transport", Unit = "trip", Cost = 100m, VatRate = 11m, IsStock = false });
        await db.SaveChangesAsync();

        var rates = new ExchangeRateService(db);
        var posting = new PostingService(new JournalService(new EfJournalRepository(db), rates), new EfPostedDocuments(db),
            new IPostingRule[] { new PurchaseInvoiceRule(), new PaymentRule() }, new AuditService(db, TimeProvider.System));
        var purchases = new PurchaseInvoiceService(db, posting, rates);
        var payments = new PaymentService(db, posting);

        async Task<PurchaseInvoice> MakeInvoice(int companyId, int supplierId, string number, decimal quantity)
        {
            var item = db.Items.Single(i => i.CompanyId == companyId).Id;
            var (invoice, errors) = await purchases.CreateAsync(companyId, user.Id, new PurchaseInvoiceForm(
                supplierId, number, Nov20, Nov20.AddDays(30), null, null, new[] { new PurchaseLineForm(item, quantity, 100m) }));
            Assert.True(invoice is not null, string.Join("; ", errors));
            return invoice!;
        }

        var (mills, _) = await purchases.CreateSupplierAsync(a.Id, new SupplierForm("Beirut Mills", null, null));
        var (libnor, _) = await purchases.CreateSupplierAsync(a.Id, new SupplierForm("Libnor Packaging", null, null));
        var (supplierOfB, _) = await purchases.CreateSupplierAsync(b.Id, new SupplierForm("B supplier", null, null));
        var inv1 = await MakeInvoice(a.Id, mills!.Id, "BM-101", 1m);         // 100 + 11 VAT = 111.00
        var inv2 = await MakeInvoice(a.Id, mills.Id, "BM-102", 0.5m);        //  50 + 5.50 VAT = 55.50
        var other = await MakeInvoice(a.Id, libnor!.Id, "LP-1", 2m);         // 222.00, another supplier
        var ofB = await MakeInvoice(b.Id, supplierOfB!.Id, "B-1", 1m);
        return new Setup(payments, purchases, db, a.Id, b.Id, user.Id, mills.Id, libnor.Id, inv1, inv2, other, ofB);
    }

    private static PaymentForm Pay(Setup s, string method = ReceiptMethods.Bank, params (int Invoice, decimal? Amount)[] parts) =>
        new(s.SupplierId, null, Dec2, method, null, parts.Select(p => new PaymentAllocationForm(p.Invoice, p.Amount)).ToList());

    private static async Task<decimal> Balance(Setup s) => (await s.Purchases.FindSupplierAsync(s.A, s.SupplierId))!.Balance;

    // ---- a partial payment leaves the remaining amount due on the invoice (BRD acceptance) ----

    [Fact]
    public async Task A_partial_payment_leaves_the_remaining_amount_due_on_the_invoice()
    {
        var s = await Build();

        var (payment, errors) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 40.00m)));

        Assert.Empty(errors);
        Assert.Equal(40.00m, payment!.Amount);
        var due = await s.Payments.AmountDueAsync(s.A, s.Inv1.Id);
        Assert.Equal(40.00m, due!.Paid);
        Assert.Equal(71.00m, due.Open);                                // 111.00 − 40.00
        var open = await s.Payments.OpenInvoicesAsync(s.A, s.SupplierId);
        Assert.Equal(71.00m, open.Single(o => o.Invoice.Id == s.Inv1.Id).Open);
    }

    [Fact]
    public async Task Two_partial_payments_add_up_and_the_last_one_closes_the_invoice()
    {
        var s = await Build();
        await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Cash, (s.Inv1.Id, 11.00m)));
        await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 100.00m)));

        Assert.Equal(0.00m, (await s.Payments.AmountDueAsync(s.A, s.Inv1.Id))!.Open);
        Assert.DoesNotContain(await s.Payments.OpenInvoicesAsync(s.A, s.SupplierId), o => o.Invoice.Id == s.Inv1.Id);
    }

    [Fact]
    public async Task One_payment_can_settle_two_invoices_and_brings_the_balance_to_zero()
    {
        var s = await Build();
        Assert.Equal(166.50m, await Balance(s));

        var (payment, errors) = await s.Payments.CreateAsync(s.A, s.User,
            Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 111.00m), (s.Inv2.Id, 55.50m)));

        Assert.Empty(errors);
        Assert.Equal(166.50m, payment!.Amount);
        Assert.Equal(2, payment.Allocations.Count);
        Assert.Empty(await s.Payments.OpenInvoicesAsync(s.A, s.SupplierId));
        Assert.Equal(0.00m, await Balance(s));
    }

    // ---- never beyond an invoice's open amount ----

    [Fact]
    public async Task A_payment_cannot_be_allocated_beyond_an_invoices_open_amount()
    {
        var s = await Build();

        var (payment, errors) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 111.01m)));

        Assert.Null(payment);
        Assert.Contains(errors, e => e.Contains("BM-101") && e.Contains("111.00"));
        Assert.Empty(s.Db.SupplierPayments);
        Assert.False(s.Db.JournalEntries.Any(e => e.SourceType == DocumentTypes.Payment));
        Assert.Equal(166.50m, await Balance(s));
    }

    [Fact]
    public async Task After_a_partial_payment_only_the_rest_can_be_paid()
    {
        var s = await Build();
        await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 40.00m)));

        var (refused, errors) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 80.00m)));

        Assert.Null(refused);
        Assert.Contains(errors, e => e.Contains("71.00"));
        Assert.Equal(71.00m, (await s.Payments.AmountDueAsync(s.A, s.Inv1.Id))!.Open);
    }

    [Fact]
    public async Task A_negative_amount_or_no_amount_at_all_is_refused()
    {
        var s = await Build();

        var (negative, e1) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, -5m)));
        var (blank, e2) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, null), (s.Inv2.Id, 0m)));

        Assert.Null(negative);
        Assert.Contains(e1, e => e.Contains("negative"));
        Assert.Null(blank);
        Assert.Contains(e2, e => e.Contains("at least one invoice"));
    }

    [Fact]
    public async Task An_invoice_of_another_supplier_or_another_company_cannot_be_paid()
    {
        var s = await Build();

        var (p1, e1) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.OtherInv.Id, 10m)));
        var (p2, e2) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.InvOfB.Id, 10m)));
        var (p3, e3) = await s.Payments.CreateAsync(s.B, s.User,
            new PaymentForm(s.SupplierId, null, Dec2, ReceiptMethods.Bank, null, new[] { new PaymentAllocationForm(s.Inv1.Id, 10m) }));

        Assert.Null(p1);
        Assert.Contains(e1, e => e.Contains("not an open invoice"));
        Assert.Null(p2);
        Assert.Null(p3);
        Assert.Contains(e3, e => e.Contains("supplier of this company"));
        Assert.Null(await s.Payments.AmountDueAsync(s.B, s.Inv1.Id));
        Assert.Empty(s.Db.SupplierPayments);
    }

    // ---- the automatic entry (SR-4) and the supplier's balance ----

    [Theory]
    [InlineData(ReceiptMethods.Bank, "512")]
    [InlineData(ReceiptMethods.Cash, "531")]
    public async Task Saving_posts_Dr_accounts_payable_Cr_cash_or_bank(string method, string cashCode)
    {
        var s = await Build();
        var (payment, _) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, method, (s.Inv1.Id, 40.00m)));

        var entry = await s.Db.JournalEntries.Include(e => e.Lines).ThenInclude(l => l.Account)
            .SingleAsync(e => e.SourceType == DocumentTypes.Payment && e.SourceId == payment!.Id);
        Assert.Equal(payment!.Number, entry.Reference);
        Assert.Equal(Dec2, entry.Date);
        var payable = entry.Lines.Single(l => l.Account!.Code == "401");
        var cash = entry.Lines.Single(l => l.Account!.Code == cashCode);
        Assert.Equal((40.00m, 0m), (payable.Debit, payable.Credit));
        Assert.Equal((0m, 40.00m), (cash.Debit, cash.Credit));
        Assert.Equal(2, entry.Lines.Count);
    }

    [Fact]
    public async Task The_suppliers_balance_falls_by_the_payment()
    {
        var s = await Build();
        Assert.Equal(166.50m, await Balance(s));

        await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 40.00m), (s.Inv2.Id, 5.50m)));

        Assert.Equal(121.00m, await Balance(s));
        Assert.Equal(222.00m, (await s.Purchases.FindSupplierAsync(s.A, s.OtherSupplierId))!.Balance);   // untouched
    }

    [Fact]
    public async Task A_payment_that_cannot_be_posted_is_not_kept()
    {
        var s = await Build();
        var bank = s.Db.Accounts.Single(a => a.CompanyId == s.A && a.Code == "512");
        bank.IsActive = false;                         // the entry is refused (SR-1)
        await s.Db.SaveChangesAsync();

        var (payment, errors) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 40m)));

        Assert.Null(payment);
        Assert.NotEmpty(errors);
        Assert.Empty(s.Db.SupplierPayments);
        Assert.Equal(166.50m, await Balance(s));
        Assert.Equal(111.00m, (await s.Payments.AmountDueAsync(s.A, s.Inv1.Id))!.Open);
    }

    // ---- numbers and d6 ----

    [Fact]
    public async Task A_blank_number_takes_the_next_one_and_a_number_is_unique_in_the_company()
    {
        var s = await Build();
        var (first, _) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 1m)));
        var (second, _) = await s.Payments.CreateAsync(s.A, s.User, Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 1m)));
        var (dup, errors) = await s.Payments.CreateAsync(s.A, s.User,
            Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 1m)) with { Number = second!.Number });

        Assert.Equal("P-0001", first!.Number);
        Assert.Equal("P-0002", second.Number);
        Assert.Null(dup);
        Assert.Contains(errors, e => e.Contains("already exists"));
    }

    [Fact]
    public async Task Amounts_are_rounded_to_the_cent_and_the_payment_total_is_the_sum_of_its_allocations()
    {
        var s = await Build();

        var (payment, _) = await s.Payments.CreateAsync(s.A, s.User,
            Pay(s, ReceiptMethods.Bank, (s.Inv1.Id, 10.005m), (s.Inv2.Id, 0.104m)));

        Assert.Equal(new[] { 10.01m, 0.10m }, payment!.Allocations.Select(a => a.Amount).ToArray());
        Assert.Equal(10.11m, payment.Amount);
        Assert.Equal(payment.Amount, payment.BaseAmount);
    }
}

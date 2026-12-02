USE StockiaDb;
GO
SET QUOTED_IDENTIFIER ON;
GO
-- Item 19, SR-8 / UC-4: supplier payments. They live in dbo.Settlement with Kind = 'Payment' (script 015 already
-- allows that kind) and are allocated to purchase invoices in dbo.SettlementAllocation. This script adds what the
-- payment pages need: finding the payments of a supplier, and what has been paid on an invoice, without a scan.
-- Rules: CompanyId on both tables (SR-33); amounts DECIMAL(18,2) (SR-39).
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Settlement_CompanyId_Kind_PartnerId' AND object_id = OBJECT_ID('dbo.Settlement'))
CREATE INDEX IX_Settlement_CompanyId_Kind_PartnerId ON dbo.Settlement (CompanyId, Kind, PartnerId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SettlementAllocation_CompanyId_InvoiceId' AND object_id = OBJECT_ID('dbo.SettlementAllocation'))
CREATE INDEX IX_SettlementAllocation_CompanyId_InvoiceId ON dbo.SettlementAllocation (CompanyId, InvoiceId) INCLUDE (Amount, BaseAmount);
GO
-- An allocation can never be more than its share: a payment is above zero, and so is each allocation (script 015).

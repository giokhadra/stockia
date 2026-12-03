USE StockiaDb;
GO
SET QUOTED_IDENTIFIER ON;
GO
-- Administration: an administrator adds roles of their own ("Cashier", "External auditor"). Each added role has the
-- rights of one of the four built-in roles, named in BasedOn; the built-in roles have BasedOn NULL.
-- Idempotent: safe to run again.
IF COL_LENGTH('dbo.Role', 'BasedOn') IS NULL
    ALTER TABLE dbo.Role ADD BasedOn NVARCHAR(30) NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_Role_BasedOn')
    ALTER TABLE dbo.Role ADD CONSTRAINT CK_Role_BasedOn
        CHECK (BasedOn IS NULL OR BasedOn IN (N'Administrator', N'Chief accountant', N'Accountant', N'Viewer'));
GO

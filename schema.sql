IF DB_ID('Accounts') IS NULL CREATE DATABASE Accounts;
GO
USE Accounts;
GO
IF OBJECT_ID('dbo.Bank_Master') IS NULL
CREATE TABLE dbo.Bank_Master (
    Bank_ID     INT IDENTITY(1,1) PRIMARY KEY,
    Bank_Name   NVARCHAR(100) NOT NULL,
    Account_No  VARCHAR(30)   NOT NULL UNIQUE
);
GO
IF COL_LENGTH('dbo.Bank_Master','Account_Code') IS NULL
    ALTER TABLE dbo.Bank_Master ADD Account_Code VARCHAR(25) NULL;
IF COL_LENGTH('dbo.Bank_Master','Account_Name') IS NULL
    ALTER TABLE dbo.Bank_Master ADD Account_Name VARCHAR(200) NULL;
GO
IF OBJECT_ID('dbo.Bank_Transactions') IS NULL
CREATE TABLE dbo.Bank_Transactions (
    Txn_ID             BIGINT IDENTITY(1,1) PRIMARY KEY,
    Bank_ID            INT NOT NULL REFERENCES dbo.Bank_Master(Bank_ID),
    Book_Date          DATE NOT NULL,
    Description        NVARCHAR(500) NULL,
    Ledger_Balance     DECIMAL(18,2) NULL,
    Credit             DECIMAL(18,2) NULL,
    Debit              DECIMAL(18,2) NULL,
    Value_Date         DATE NULL,
    Reference_No       VARCHAR(50) NULL,
    Transaction_Branch NVARCHAR(100) NULL,
    Source_File        NVARCHAR(260) NULL
);
GO
-- Reference numbers already written to an R/P CSV; hidden from the Report afterwards
IF OBJECT_ID('dbo.Exported_Refs') IS NULL
CREATE TABLE dbo.Exported_Refs (
    Reference_No VARCHAR(50) NOT NULL PRIMARY KEY,
    Exported_At  DATETIME2   NOT NULL DEFAULT SYSDATETIME()
);
GO
-- Rows moved out of Bank_Transactions once written to an R/P CSV
IF OBJECT_ID('dbo.Exported_Transactions') IS NULL
CREATE TABLE dbo.Exported_Transactions (
    Archive_ID         BIGINT IDENTITY(1,1) PRIMARY KEY,
    Txn_ID             BIGINT NULL,
    Bank_ID            INT NOT NULL,
    Book_Date          DATE NOT NULL,
    Description        NVARCHAR(500) NULL,
    Ledger_Balance     DECIMAL(18,2) NULL,
    Credit             DECIMAL(18,2) NULL,
    Debit              DECIMAL(18,2) NULL,
    Value_Date         DATE NULL,
    Reference_No       VARCHAR(50) NULL,
    Transaction_Branch NVARCHAR(100) NULL,
    Source_File        NVARCHAR(260) NULL,
    Exported_At        DATETIME2 NOT NULL DEFAULT SYSDATETIME()
);
GO

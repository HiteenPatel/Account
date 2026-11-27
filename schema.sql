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

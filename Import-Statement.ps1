param(
    [Parameter(Mandatory)][string]$File,
    [string]$Bank = 'HDFC',
    [string]$Server = '.',
    [string]$User,
    [string]$Password
)
$ErrorActionPreference = 'Stop'
$auth = if ($User) { "User ID=$User;Password=$Password" } else { "Integrated Security=True" }
$cs = "Server=$Server;Database=Accounts;$auth;TrustServerCertificate=True"
$conn = New-Object System.Data.SqlClient.SqlConnection $cs
$conn.Open()
$fileName = Split-Path $File -Leaf

function Invoke-Sql($sql, $params) {
    $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql
    foreach ($k in $params.Keys) {
        $v = $params[$k]; if ($null -eq $v -or $v -eq '') { $v = [DBNull]::Value }
        [void]$cmd.Parameters.AddWithValue($k, $v)
    }
    $cmd.ExecuteScalar()
}
function To-Date($s) { if ($s) { [datetime]::ParseExact($s, 'dd-MM-yyyy', $null) } }
function To-Dec($s)  { if ($s) { [decimal]$s } }

# Avoid double import of the same file
[void](Invoke-Sql "DELETE FROM dbo.Bank_Transactions WHERE Source_File=@f" @{ '@f' = $fileName })

$bankId = $null; $count = 0
foreach ($line in Get-Content $File) {
    if ($line -match 'Statement of Account for :\s*(\d+)') {
        $acct = $Matches[1]
        $bankId = Invoke-Sql @"
IF NOT EXISTS (SELECT 1 FROM dbo.Bank_Master WHERE Account_No=@a)
    INSERT dbo.Bank_Master(Bank_Name, Account_No) VALUES(@b, @a);
SELECT Bank_ID FROM dbo.Bank_Master WHERE Account_No=@a;
"@ @{ '@a' = $acct; '@b' = $Bank }
        continue
    }
    if (-not $bankId -or $line -notmatch '^\d{2}-\d{2}-\d{4},') { continue }
    $c = ($line | ConvertFrom-Csv -Header 'BD','Desc','Bal','Cr','Dr','VD','Ref','Br','X')
    [void](Invoke-Sql @"
INSERT dbo.Bank_Transactions(Bank_ID,Book_Date,Description,Ledger_Balance,Credit,Debit,Value_Date,Reference_No,Transaction_Branch,Source_File)
VALUES(@id,@bd,@d,@bal,@cr,@dr,@vd,@ref,@br,@f)
"@ @{ '@id'=$bankId; '@bd'=(To-Date $c.BD); '@d'=$c.Desc; '@bal'=(To-Dec $c.Bal);
       '@cr'=(To-Dec $c.Cr); '@dr'=(To-Dec $c.Dr); '@vd'=(To-Date $c.VD);
       '@ref'=$c.Ref; '@br'=$c.Br; '@f'=$fileName })
    $count++
}
$conn.Close()
"Imported $count rows from $fileName"

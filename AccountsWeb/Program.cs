using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
string cs = builder.Configuration.GetConnectionString("Accounts")!;

// Create the exported-references table if the database predates it
await using (var c0 = new SqlConnection(cs))
{
    await c0.OpenAsync();
    await new SqlCommand(@"IF OBJECT_ID('dbo.Exported_Refs') IS NULL
        CREATE TABLE dbo.Exported_Refs (Reference_No VARCHAR(50) NOT NULL PRIMARY KEY,
                                        Exported_At DATETIME2 NOT NULL DEFAULT SYSDATETIME());
        IF OBJECT_ID('dbo.Exported_Transactions') IS NULL
        CREATE TABLE dbo.Exported_Transactions (
            Archive_ID BIGINT IDENTITY(1,1) PRIMARY KEY, Txn_ID BIGINT NULL, Bank_ID INT NOT NULL,
            Book_Date DATE NOT NULL, Description NVARCHAR(500) NULL, Ledger_Balance DECIMAL(18,2) NULL,
            Credit DECIMAL(18,2) NULL, Debit DECIMAL(18,2) NULL, Value_Date DATE NULL,
            Reference_No VARCHAR(50) NULL, Transaction_Branch NVARCHAR(100) NULL, Source_File NVARCHAR(260) NULL,
            Exported_At DATETIME2 NOT NULL DEFAULT SYSDATETIME())", c0).ExecuteNonQueryAsync();
}

app.UseDefaultFiles();
app.UseStaticFiles();

async Task<SqlConnection> Open()
{
    var c = new SqlConnection(cs);
    await c.OpenAsync();
    return c;
}

// ---------- Banks ----------
app.MapGet("/api/banks", async () =>
{
    await using var c = await Open();
    var cmd = new SqlCommand(@"
        SELECT m.Bank_ID, m.Bank_Name, m.Account_No,
               COUNT(t.Txn_ID) AS Txns, MAX(t.Book_Date) AS LastDate,
               m.Account_Code, m.Account_Name
        FROM dbo.Bank_Master m
        LEFT JOIN dbo.Bank_Transactions t ON t.Bank_ID = m.Bank_ID
        GROUP BY m.Bank_ID, m.Bank_Name, m.Account_No, m.Account_Code, m.Account_Name
        ORDER BY m.Bank_Name, m.Account_No", c);
    var list = new List<object>();
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
        list.Add(new
        {
            bankId = r.GetInt32(0),
            bankName = r.GetString(1),
            accountNo = r.GetString(2),
            txns = r.GetInt32(3),
            lastDate = r.IsDBNull(4) ? null : r.GetDateTime(4).ToString("dd-MM-yyyy"),
            accountCode = r.IsDBNull(5) ? null : r.GetString(5),
            accountName = r.IsDBNull(6) ? null : r.GetString(6)
        });
    return Results.Ok(list);
});

app.MapPut("/api/banks/{id:int}", async (int id, BankInput b) =>
{
    var name = b.BankName?.Trim();
    if (string.IsNullOrEmpty(name))
        return Results.BadRequest(new { error = "Bank name is required." });
    await using var c = await Open();
    var cmd = new SqlCommand(@"UPDATE dbo.Bank_Master
        SET Bank_Name=@n, Account_Code=@code, Account_Name=@an WHERE Bank_ID=@id", c);
    cmd.Parameters.AddWithValue("@id", id);
    cmd.Parameters.AddWithValue("@n", name);
    Db.AddMasterParams(cmd, b);
    return await cmd.ExecuteNonQueryAsync() == 0
        ? Results.NotFound(new { error = $"Bank ID {id} not found." })
        : Results.Ok(new { bankId = id });
});

app.MapPost("/api/banks", async (BankInput b) =>
{
    var name = b.BankName?.Trim();
    var acct = b.AccountNo?.Trim();
    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(acct))
        return Results.BadRequest(new { error = "Bank name and account number are required." });
    if (!acct.All(char.IsDigit))
        return Results.BadRequest(new { error = "Account number must contain digits only." });

    await using var c = await Open();
    var exists = new SqlCommand("SELECT COUNT(*) FROM dbo.Bank_Master WHERE Account_No=@a", c);
    exists.Parameters.AddWithValue("@a", acct);
    if ((int)(await exists.ExecuteScalarAsync())! > 0)
        return Results.Conflict(new { error = $"Account {acct} already exists." });

    var ins = new SqlCommand(
        @"INSERT dbo.Bank_Master(Bank_Name, Account_No, Account_Code, Account_Name)
          OUTPUT INSERTED.Bank_ID VALUES(@n,@a,@code,@an)", c);
    ins.Parameters.AddWithValue("@n", name);
    ins.Parameters.AddWithValue("@a", acct);
    Db.AddMasterParams(ins, b);
    var id = (int)(await ins.ExecuteScalarAsync())!;
    return Results.Ok(new { bankId = id });
});

// ---------- Report: entries containing each account's last 4 digits ----------
app.MapGet("/api/report/last4", async () =>
{
    await using var c = await Open();
    var cmd = new SqlCommand(@"
        SELECT m.Bank_ID, m.Bank_Name, m.Account_No, s.Account_No,
               t.Book_Date, t.Description, t.Ledger_Balance, t.Credit, t.Debit,
               t.Value_Date, t.Reference_No, t.Transaction_Branch,
               CASE WHEN t.Description LIKE '%'+m.Account_No+'%' OR s.Bank_ID=m.Bank_ID THEN 1 ELSE 0 END
        FROM dbo.Bank_Master m
        JOIN dbo.Bank_Transactions t ON t.Description LIKE '%'+RIGHT(m.Account_No,4)+'%'
        JOIN dbo.Bank_Master s ON s.Bank_ID=t.Bank_ID
        WHERE NOT EXISTS (SELECT 1 FROM dbo.Exported_Refs e WHERE e.Reference_No = t.Reference_No)
        ORDER BY m.Bank_Name, m.Account_No, t.Book_Date, t.Txn_ID", c);
    var groups = new Dictionary<int, (string bank, string acct, List<object> rows)>();
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        int id = r.GetInt32(0);
        if (!groups.TryGetValue(id, out var g)) groups[id] = g = (r.GetString(1), r.GetString(2), new());
        decimal? Dec(int i) => r.IsDBNull(i) ? null : r.GetDecimal(i);
        string? Str(int i) => r.IsDBNull(i) ? null : r.GetValue(i).ToString();
        string? Dt(int i) => r.IsDBNull(i) ? null : r.GetDateTime(i).ToString("dd-MM-yyyy");
        g.rows.Add(new
        {
            stmtAccount = r.GetString(3), bookDate = Dt(4), description = Str(5),
            ledgerBalance = Dec(6), credit = Dec(7), debit = Dec(8), valueDate = Dt(9),
            referenceNo = Str(10), branch = Str(11), exact = r.GetInt32(12) == 1
        });
    }
    return Results.Ok(groups.Values.Select(g => new { bankName = g.bank, accountNo = g.acct, rows = g.rows }));
});

// ---------- Mark references as exported (they stop appearing in the Report) ----------
app.MapPost("/api/exported", async (List<string> refs) =>
{
    await using var c = await Open();
    await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
    int moved = 0;
    try
    {
        foreach (var rf in refs.Select(x => x?.Trim()).Where(x => !string.IsNullOrEmpty(x)).Distinct())
        {
            // Remember the reference, move its rows to the archive, and remove them from the main table
            var cmd = new SqlCommand(@"
                IF NOT EXISTS (SELECT 1 FROM dbo.Exported_Refs WHERE Reference_No=@r)
                    INSERT dbo.Exported_Refs(Reference_No) VALUES(@r);
                INSERT dbo.Exported_Transactions(Txn_ID,Bank_ID,Book_Date,Description,Ledger_Balance,Credit,Debit,
                    Value_Date,Reference_No,Transaction_Branch,Source_File)
                SELECT Txn_ID,Bank_ID,Book_Date,Description,Ledger_Balance,Credit,Debit,
                    Value_Date,Reference_No,Transaction_Branch,Source_File
                FROM dbo.Bank_Transactions WHERE Reference_No=@r;
                DELETE FROM dbo.Bank_Transactions WHERE Reference_No=@r;", c, tx);
            cmd.Parameters.AddWithValue("@r", rf!);
            await cmd.ExecuteNonQueryAsync();
            moved++;
        }
        await tx.CommitAsync();
        return Results.Ok(new { moved });
    }
    catch (Exception ex)
    {
        await tx.RollbackAsync();
        return Results.Problem(ex.Message);
    }
});

// ---------- Preview (no writes) ----------
app.MapPost("/api/preview", async (IFormFile file) =>
{
    using var reader = new StreamReader(file.OpenReadStream());
    var parsed = HdfcParser.Parse(await reader.ReadToEndAsync());
    if (parsed.Count == 0)
        return Results.BadRequest(new { error = "No HDFC account statements found in this file." });

    await using var c = await Open();
    var result = new List<object>();
    foreach (var acc in parsed)
    {
        var idCmd = new SqlCommand("SELECT Bank_ID, Bank_Name FROM dbo.Bank_Master WHERE Account_No=@a", c);
        idCmd.Parameters.AddWithValue("@a", acc.AccountNo);
        int? bankId = null; string? bankName = null;
        await using (var r = await idCmd.ExecuteReaderAsync())
            if (await r.ReadAsync()) { bankId = r.GetInt32(0); bankName = r.GetString(1); }

        var rows = new List<object>();
        foreach (var t in acc.Rows)
        {
            // Import replaces all existing transactions, so nothing in the file counts as a duplicate
            const bool dup = false;
            rows.Add(new { t.BookDate, t.Description, t.LedgerBalance, t.Credit, t.Debit,
                           t.ValueDate, t.ReferenceNo, t.Branch, duplicate = dup });
        }
        result.Add(new { accountNo = acc.AccountNo, bankId, bankName, rows });
    }
    return Results.Ok(new { fileName = file.FileName, accounts = result });
}).DisableAntiforgery();

// ---------- Import (writes, in one transaction) ----------
app.MapPost("/api/import", async (ImportRequest req) =>
{
    await using var c = await Open();
    await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
    int inserted = 0, skipped = 0, exported = 0, deleted;
    try
    {
        // Each upload replaces the previous data: clear all transactions first (rolled back if the import fails)
        deleted = await new SqlCommand("DELETE FROM dbo.Bank_Transactions", c, tx).ExecuteNonQueryAsync();

        foreach (var acc in req.Accounts)
        {
            var idCmd = new SqlCommand("SELECT Bank_ID FROM dbo.Bank_Master WHERE Account_No=@a", c, tx);
            idCmd.Parameters.AddWithValue("@a", acc.AccountNo);
            var idObj = await idCmd.ExecuteScalarAsync();
            int bankId;
            if (idObj is int i) bankId = i;
            else if (req.AddMissingAccounts)
            {
                var ins = new SqlCommand(
                    "INSERT dbo.Bank_Master(Bank_Name, Account_No) OUTPUT INSERTED.Bank_ID VALUES(@n,@a)", c, tx);
                ins.Parameters.AddWithValue("@n", string.IsNullOrWhiteSpace(req.BankName) ? "HDFC" : req.BankName);
                ins.Parameters.AddWithValue("@a", acc.AccountNo);
                bankId = (int)(await ins.ExecuteScalarAsync())!;
            }
            else { skipped += acc.Rows.Count; continue; }

            foreach (var t in acc.Rows)
            {
                if (await Db.IsDuplicate(c, bankId, t, tx)) { skipped++; continue; }
                if (await Db.IsExported(c, t.ReferenceNo, tx)) { exported++; continue; }
                var cmd = new SqlCommand(@"
                    INSERT dbo.Bank_Transactions(Bank_ID,Book_Date,Description,Ledger_Balance,Credit,Debit,
                        Value_Date,Reference_No,Transaction_Branch,Source_File)
                    VALUES(@id,@bd,@d,@bal,@cr,@dr,@vd,@ref,@br,@f)", c, tx);
                Db.AddTxnParams(cmd, bankId, t);
                cmd.Parameters.AddWithValue("@f", (object?)req.FileName ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync();
                inserted++;
            }
        }
        await tx.CommitAsync();
        return Results.Ok(new { inserted, skipped, exported, deleted });
    }
    catch (Exception ex)
    {
        await tx.RollbackAsync();
        return Results.Problem(ex.Message);
    }
});

app.Run();

// ---------- Types ----------
record BankInput(string? BankName, string? AccountNo, string? AccountCode = null, string? AccountName = null);
record ImportRequest(string? FileName, string? BankName, bool AddMissingAccounts, List<AccountRows> Accounts);
record AccountRows(string AccountNo, List<Txn> Rows);
record Txn(string BookDate, string? Description, decimal? LedgerBalance, decimal? Credit, decimal? Debit,
           string? ValueDate, string? ReferenceNo, string? Branch);

static class Db
{
    static object N(object? v) => v ?? DBNull.Value;
    static object D(string? s) => string.IsNullOrEmpty(s) ? DBNull.Value
        : DateTime.ParseExact(s, "dd-MM-yyyy", CultureInfo.InvariantCulture);

    static object Opt(string? s) => string.IsNullOrWhiteSpace(s) ? DBNull.Value : s.Trim();

    public static void AddMasterParams(SqlCommand cmd, BankInput b)
    {
        cmd.Parameters.AddWithValue("@code", Opt(b.AccountCode));
        cmd.Parameters.AddWithValue("@an", Opt(b.AccountName));
    }

    public static void AddTxnParams(SqlCommand cmd, int bankId, Txn t)
    {
        cmd.Parameters.AddWithValue("@id", bankId);
        cmd.Parameters.AddWithValue("@bd", D(t.BookDate));
        cmd.Parameters.AddWithValue("@d", N(t.Description));
        cmd.Parameters.AddWithValue("@bal", N(t.LedgerBalance));
        cmd.Parameters.AddWithValue("@cr", N(t.Credit));
        cmd.Parameters.AddWithValue("@dr", N(t.Debit));
        cmd.Parameters.AddWithValue("@vd", D(t.ValueDate));
        cmd.Parameters.AddWithValue("@ref", N(t.ReferenceNo));
        cmd.Parameters.AddWithValue("@br", N(t.Branch));
    }

    // Reference already written to an R/P file earlier = don't import it again
    public static async Task<bool> IsExported(SqlConnection c, string? reference, SqlTransaction? tx = null)
    {
        if (string.IsNullOrWhiteSpace(reference)) return false;
        var cmd = new SqlCommand("SELECT COUNT(*) FROM dbo.Exported_Refs WHERE Reference_No=@r", c, tx);
        cmd.Parameters.AddWithValue("@r", reference.Trim());
        return (int)(await cmd.ExecuteScalarAsync())! > 0;
    }

    // Same account + date + description + amounts + reference = already imported
    public static async Task<bool> IsDuplicate(SqlConnection c, int bankId, Txn t, SqlTransaction? tx = null)
    {
        var cmd = new SqlCommand(@"
            SELECT COUNT(*) FROM dbo.Bank_Transactions
            WHERE Bank_ID=@id AND Book_Date=@bd
              AND ISNULL(Description,'')=ISNULL(@d,'')
              AND ISNULL(Ledger_Balance,0)=ISNULL(@bal,0)
              AND ISNULL(Credit,0)=ISNULL(@cr,0) AND ISNULL(Debit,0)=ISNULL(@dr,0)
              AND ISNULL(Reference_No,'')=ISNULL(@ref,'')", c, tx);
        AddTxnParams(cmd, bankId, t);
        return (int)(await cmd.ExecuteScalarAsync())! > 0;
    }
}

static class HdfcParser
{
    public record Account(string AccountNo, List<Txn> Rows);

    public static List<Account> Parse(string text)
    {
        var accounts = new List<Account>();
        Account? cur = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var m = System.Text.RegularExpressions.Regex.Match(line, @"Statement of Account for :\s*(\d+)");
            if (m.Success) { cur = new Account(m.Groups[1].Value, new()); accounts.Add(cur); continue; }
            if (cur == null || !System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d{2}-\d{2}-\d{4},")) continue;

            var f = SplitCsv(line);
            string? S(int i) => i < f.Count && f[i].Trim() != "" ? f[i].Trim() : null;
            decimal? Dec(int i) => S(i) is string s ? decimal.Parse(s, CultureInfo.InvariantCulture) : null;
            cur.Rows.Add(new Txn(S(0)!, S(1), Dec(2), Dec(3), Dec(4), S(5), S(6), S(7)));
        }
        return accounts.Where(a => a.Rows.Count > 0).ToList();
    }

    static List<string> SplitCsv(string line)
    {
        var res = new List<string>(); var sb = new StringBuilder(); bool q = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"') { if (q && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else q = !q; }
            else if (ch == ',' && !q) { res.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        res.Add(sb.ToString());
        return res;
    }
}

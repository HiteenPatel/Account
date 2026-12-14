using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
string cs = builder.Configuration.GetConnectionString("Accounts")!;

// UAT: same code, own port, own database (<live name>_UAT). Start it with start-uat.bat.
bool isUat = app.Environment.IsEnvironment("UAT");
string liveDb = new SqlConnectionStringBuilder(cs).InitialCatalog;
string uatDb = liveDb + "_UAT";
if (isUat)
{
    cs = new SqlConnectionStringBuilder(cs) { InitialCatalog = uatDb }.ConnectionString;
    // First UAT start: make the UAT database as a copy of live
    await using var m = new SqlConnection(new SqlConnectionStringBuilder(cs) { InitialCatalog = "master" }.ConnectionString);
    await m.OpenAsync();
    var exists = await new SqlCommand($"SELECT DB_ID(N'{uatDb.Replace("'", "''")}')", m).ExecuteScalarAsync();
    if (exists is DBNull or null) await Uat.CopyLive(cs, liveDb, uatDb);
}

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
            Reference_No VARCHAR(50) NULL, Transaction_Branch NVARCHAR(100) NULL, Source_File NVARCHAR(MAX) NULL,
            Exported_At DATETIME2 NOT NULL DEFAULT SYSDATETIME());
        IF OBJECT_ID('dbo.Export_Batches') IS NULL
        CREATE TABLE dbo.Export_Batches (Batch_No INT IDENTITY(1,1) PRIMARY KEY,
            File_Name NVARCHAR(260) NULL, Created_At DATETIME2 NOT NULL DEFAULT SYSDATETIME());
        IF COL_LENGTH('dbo.Exported_Refs','Batch_No') IS NULL
            ALTER TABLE dbo.Exported_Refs ADD Batch_No INT NULL;
        IF COL_LENGTH('dbo.Exported_Transactions','Batch_No') IS NULL
            ALTER TABLE dbo.Exported_Transactions ADD Batch_No INT NULL;
        IF COL_LENGTH('dbo.Exported_Refs','Segment') IS NULL
            ALTER TABLE dbo.Exported_Refs ADD Segment VARCHAR(20) NULL;
        -- Source_File holds every uploaded file name joined together, which can exceed 260 characters
        IF COL_LENGTH('dbo.Bank_Transactions','Source_File') <> -1
            ALTER TABLE dbo.Bank_Transactions ALTER COLUMN Source_File NVARCHAR(MAX) NULL;
        IF COL_LENGTH('dbo.Exported_Transactions','Source_File') <> -1
            ALTER TABLE dbo.Exported_Transactions ALTER COLUMN Source_File NVARCHAR(MAX) NULL;", c0).ExecuteNonQueryAsync();
    // Internal transfers already in the database get their reference (with same-day counter)
    await Db.FixTransferRefs(c0);
    await Db.FixIftRefs(c0);
    // Entries now skipped on import are removed if they were imported earlier
    await new SqlCommand(@"DELETE FROM dbo.Bank_Transactions WHERE Description LIKE '%Outward Chq RTN Charges%'
        OR LTRIM(Description) LIKE 'TAX RECOVERED%' OR LTRIM(Description) LIKE 'INTEREST CREDIT%'", c0).ExecuteNonQueryAsync();
    // Batches made before the exchange was saved default to BSE_CASH
    await new SqlCommand("UPDATE dbo.Exported_Refs SET Segment='BSE_CASH' WHERE Segment IS NULL", c0).ExecuteNonQueryAsync();

    // Give earlier exports (made before batches existed) a batch each: entries exported
    // in the same minute came from one generated file. Runs only while unbatched rows remain.
    await new SqlCommand(@"
        DECLARE @m DATETIME2, @b INT;
        DECLARE mins CURSOR LOCAL FAST_FORWARD FOR
            SELECT DISTINCT DATEADD(MINUTE, DATEDIFF(MINUTE, 0, Exported_At), 0) FROM (
                SELECT Exported_At FROM dbo.Exported_Transactions WHERE Batch_No IS NULL
                UNION ALL
                SELECT r.Exported_At FROM dbo.Exported_Refs r WHERE r.Batch_No IS NULL
                    AND NOT EXISTS (SELECT 1 FROM dbo.Exported_Transactions t WHERE t.Reference_No=r.Reference_No)) x
            ORDER BY 1;
        OPEN mins; FETCH NEXT FROM mins INTO @m;
        WHILE @@FETCH_STATUS = 0
        BEGIN
            INSERT dbo.Export_Batches(File_Name, Created_At)
                VALUES('RP ' + CONVERT(CHAR(10), @m, 23), @m);
            SET @b = SCOPE_IDENTITY();
            UPDATE dbo.Exported_Transactions SET Batch_No=@b
                WHERE Batch_No IS NULL AND Exported_At >= @m AND Exported_At < DATEADD(MINUTE,1,@m);
            UPDATE dbo.Exported_Refs SET Batch_No=@b
                WHERE Batch_No IS NULL AND Exported_At >= @m AND Exported_At < DATEADD(MINUTE,1,@m);
            FETCH NEXT FROM mins INTO @m;
        END
        CLOSE mins; DEALLOCATE mins;
        -- A reference keeps the batch its entries went out in
        UPDATE r SET Batch_No = t.Batch_No FROM dbo.Exported_Refs r
            CROSS APPLY (SELECT TOP 1 Batch_No FROM dbo.Exported_Transactions t
                         WHERE t.Reference_No=r.Reference_No AND t.Batch_No IS NOT NULL ORDER BY Archive_ID) t
            WHERE r.Batch_No IS NULL;
        -- Older batch names carried an ' (earlier export)' suffix: drop it
        UPDATE dbo.Export_Batches SET File_Name = REPLACE(File_Name, ' (earlier export)', '')
            WHERE File_Name LIKE '% (earlier export)';", c0).ExecuteNonQueryAsync();
}

// Which site is this: LIVE or UAT (the page shows a banner for UAT)
// Build stamp: when this version was built (shows which version LIVE and UAT are running)
string build = File.GetLastWriteTime(System.Reflection.Assembly.GetEntryAssembly()!.Location).ToString("dd-MM-yyyy HH:mm");
app.MapGet("/api/env", () => Results.Ok(new { env = isUat ? "UAT" : "LIVE", db = isUat ? uatDb : liveDb, build }));

// UAT only: choose which saved changes go to LIVE (see Deploy.cs)
string repoRoot = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, ".."));
app.MapGet("/api/uat/changes", () => isUat ? Results.Ok(Deploy.List(repoRoot)) : Results.NotFound());
app.MapPost("/api/uat/deploy-changes", async (DeployRequest req) =>
{
    if (!isUat) return Results.NotFound();
    var (error, log) = await Task.Run(() => Deploy.Ship(repoRoot, req.Shas ?? new()));
    return error == null ? Results.Ok(new { started = true, log }) : Results.BadRequest(new { error, log });
});

// UAT only: is LIVE up, and which version is it running?
app.MapGet("/api/uat/live-status", async () =>
{
    if (!isUat) return Results.NotFound();
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var res = await http.GetAsync("http://127.0.0.1:7579/api/env");
        // An older live version has no /api/env: it is running, just without a build stamp
        if (!res.IsSuccessStatusCode) return Results.Ok(new { env = "LIVE", build = (string?)null });
        return Results.Content(await res.Content.ReadAsStringAsync(), "application/json");
    }
    catch { return Results.Ok(new { env = "DOWN" }); }
});

// UAT only: throw away UAT data and copy the live database over it again
app.MapPost("/api/uat/refresh", async () =>
{
    if (!isUat) return Results.NotFound();
    await Uat.CopyLive(cs, liveDb, uatDb);
    return Results.Ok(new { ok = true });
});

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
        ORDER BY m.Bank_ID", c);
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

// ---------- Report 1: transactions whose reference occurs more than once ----------
// Rows are matched on a key: the number after "INFT/" in the description (e.g. "INF/INFT/046904917721/...")
// when present, otherwise the Reference_No. So both sides of a transfer meet even when one side's
// Reference_No is different.
app.MapGet("/api/report/repeated-refs", async () =>
{
    await using var c = await Open();
    var cmd = new SqlCommand(@"
        SELECT LTRIM(RTRIM(ISNULL(t.Reference_No,''))), m.Bank_Name, m.Account_No, t.Book_Date, t.Description,
               t.Credit, t.Debit, t.Ledger_Balance, t.Value_Date, t.Transaction_Branch, t.Source_File
        FROM dbo.Bank_Transactions t
        JOIN dbo.Bank_Master m ON m.Bank_ID = t.Bank_ID
        -- Deposit tax/interest entries never go into a generated file
        WHERE LTRIM(ISNULL(t.Description,'')) NOT LIKE 'TAX RECOVERED%'
          AND LTRIM(ISNULL(t.Description,'')) NOT LIKE 'INTEREST CREDIT%'
        ORDER BY t.Book_Date, t.Txn_ID", c);
    var raw = new List<(string? reference, string? description, object row)>();
    await using (var r = await cmd.ExecuteReaderAsync())
        while (await r.ReadAsync())
        {
            decimal? Dec(int i) => r.IsDBNull(i) ? null : r.GetDecimal(i);
            string? Str(int i) => r.IsDBNull(i) ? null : r.GetValue(i).ToString();
            string? Dt(int i) => r.IsDBNull(i) ? null : r.GetDateTime(i).ToString("dd-MM-yyyy");
            raw.Add((r.GetString(0), Str(4), new
            {
                referenceNo = r.GetString(0), bankName = Str(1), accountNo = Str(2), bookDate = Dt(3), description = Str(4),
                credit = Dec(5), debit = Dec(6), ledgerBalance = Dec(7), valueDate = Dt(8),
                branch = Str(9), sourceFile = Str(10)
            }));
        }
    // Axis internal transfers ("Transfer-<account>" or "-<account>"): when only one side is imported,
    // add the other account's opposite entry so the pair still makes a P and an R line.
    var names = new Dictionary<string, string>();
    await using (var r = await new SqlCommand("SELECT Account_No, Bank_Name FROM dbo.Bank_Master", c).ExecuteReaderAsync())
        while (await r.ReadAsync()) names[r.GetString(0)] = r.GetString(1);
    foreach (var one in raw.Where(x => System.Text.RegularExpressions.Regex.IsMatch(x.description ?? "", Db.TransferPattern)).GroupBy(x => x.reference).Where(g => g.Count() == 1).ToList())
    {
        dynamic t = one.First().row;
        var to = System.Text.RegularExpressions.Regex.Match((string?)t.description ?? "", Db.TransferPattern).Groups[1].Value;
        if (to == "") continue;
        decimal? cr = t.credit, dr = t.debit;
        raw.Add((one.Key, (string?)t.description, new
        {
            referenceNo = (string)one.Key!, bankName = (string?)names.GetValueOrDefault(to), accountNo = (string?)to,
            bookDate = (string?)t.bookDate, description = (string?)t.description,
            credit = dr is decimal d ? Math.Abs(d) : (decimal?)null, debit = cr is decimal k ? -Math.Abs(k) : (decimal?)null,
            ledgerBalance = (decimal?)null, valueDate = (string?)t.valueDate, branch = (string?)null,
            sourceFile = (string?)"(other side of transfer)"
        }));
    }
    var gk = Db.GroupKeys(raw.Select(x => (x.reference, x.description)).ToList());
    var rows = raw.Select((x, i) => (key: gk[i], x.row)).Where(x => x.key != "");
    var groups = rows.GroupBy(x => x.key).Where(g => g.Count() > 1).OrderBy(g => g.Key)
        .Select(g => new { referenceNo = g.Key, count = g.Count(), rows = g.Select(x => x.row).ToList() });
    return Results.Ok(groups);
});

// ---------- Mark references as exported (they stop appearing in the Report) ----------
// Each generated file is one batch: the batch number is returned and goes into the file name.
app.MapPost("/api/exported", async (ExportRequest req) =>
{
    await using var c = await Open();
    await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
    int moved = 0;
    try
    {
        var bc = new SqlCommand("INSERT dbo.Export_Batches(File_Name) OUTPUT INSERTED.Batch_No VALUES(@f)", c, tx);
        bc.Parameters.AddWithValue("@f", (object?)req.FileName ?? DBNull.Value);
        int batchNo = (int)(await bc.ExecuteScalarAsync())!;
        foreach (var rf in req.Refs.Select(x => x?.Trim()).Where(x => !string.IsNullOrEmpty(x)).Distinct())
        {
            // Remember the reference, move its rows to the archive, and remove them from the main table
            var cmd = new SqlCommand(@"
                IF NOT EXISTS (SELECT 1 FROM dbo.Exported_Refs WHERE Reference_No=@r)
                    INSERT dbo.Exported_Refs(Reference_No,Batch_No,Segment) VALUES(@r,@b,@s);
                INSERT dbo.Exported_Transactions(Txn_ID,Bank_ID,Book_Date,Description,Ledger_Balance,Credit,Debit,
                    Value_Date,Reference_No,Transaction_Branch,Source_File,Batch_No)
                SELECT Txn_ID,Bank_ID,Book_Date,Description,Ledger_Balance,Credit,Debit,
                    Value_Date,Reference_No,Transaction_Branch,Source_File,@b
                FROM dbo.Bank_Transactions WHERE Reference_No=@r;
                DELETE FROM dbo.Bank_Transactions WHERE Reference_No=@r;", c, tx);
            cmd.Parameters.AddWithValue("@r", rf!);
            cmd.Parameters.AddWithValue("@b", batchNo);
            cmd.Parameters.AddWithValue("@s", (object?)req.Segments?.GetValueOrDefault(rf!) ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
            moved++;
        }
        if (req.FileName != null)
        {
            var fn = new SqlCommand("UPDATE dbo.Export_Batches SET File_Name=@f WHERE Batch_No=@b", c, tx);
            fn.Parameters.AddWithValue("@f", req.FileName.Replace("{batch}", batchNo.ToString()));
            fn.Parameters.AddWithValue("@b", batchNo);
            await fn.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        return Results.Ok(new { moved, batchNo });
    }
    catch (Exception ex)
    {
        await tx.RollbackAsync();
        return Results.Problem(ex.Message);
    }
});

// ---------- Any-format upload: what the smart reader sees in each file (no writes) ----------
app.MapPost("/api/smart/detect", async (HttpRequest http) =>
{
    var form = await http.ReadFormAsync();
    var overrides = ReadOverrides(form["smart"].FirstOrDefault());
    var list = new List<object>();
    for (int fi = 0; fi < form.Files.Count; fi++)
    {
        var f = form.Files[fi];
        var bytes = await ReadAll(f);
        var ov = fi < overrides.Count ? overrides[fi] : null;
        int known = 0;
        if (ov == null)
            try { known = StatementParser.Parse(f.FileName, new MemoryStream(bytes)).Sum(a => a.Rows.Count); } catch { }
        try { list.Add(new { known, detected = SmartParser.Detect(f.FileName, bytes, ov) }); }
        catch (Exception ex) { list.Add(new { known, error = $"{f.FileName}: {ex.Message}" }); }
    }
    return Results.Ok(list);
});

static async Task<byte[]> ReadAll(IFormFile f)
{
    using var ms = new MemoryStream();
    await f.CopyToAsync(ms);
    return ms.ToArray();
}

static List<SmartParser.Override?> ReadOverrides(string? json)
{
    if (string.IsNullOrWhiteSpace(json)) return new();
    return System.Text.Json.JsonSerializer.Deserialize<List<SmartParser.Override?>>(json,
        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
}

// ---------- Preview (no writes) ----------
// Accepts one or more files (any supported format). Rows that appear in more than one file
// (same account + date + reference + amounts + balance) are kept only once.
app.MapPost("/api/preview", async (HttpRequest http) =>
{
    var form = await http.ReadFormAsync();
    if (form.Files.Count == 0) return Results.BadRequest(new { error = "No file selected." });
    string? chosenAcct = form["accountNo"].FirstOrDefault()?.Trim();

    var merged = new List<HdfcParser.Account>();
    var seen = new HashSet<string>();
    var needAccount = new List<string>();
    int repeated = 0;
    var emptyFiles = new List<string>();

    // Parse files that carry an account number first, so a file without one can borrow it
    var parsedFiles = new List<(string name, List<HdfcParser.Account> accts)>();
    // Optional per-file column mapping from the any-format page: JSON array in file order (null = automatic)
    var overrides = ReadOverrides(form["smart"].FirstOrDefault());
    for (int fi = 0; fi < form.Files.Count; fi++)
    {
        var f = form.Files[fi];
        var bytes = await ReadAll(f);
        var ov = fi < overrides.Count ? overrides[fi] : null;
        // Known formats use their exact reader; anything else (or a mapping set on the page) uses the smart reader
        var accts = ov != null ? SmartParser.Parse(f.FileName, bytes, ov)
                               : StatementParser.Parse(f.FileName, new MemoryStream(bytes));
        if (accts.Count == 0 && ov == null) accts = SmartParser.Parse(f.FileName, bytes);
        // A statement with no entries (e.g. a quiet day) is skipped, not an error for the whole upload
        if (accts.Count == 0) { emptyFiles.Add(f.FileName); continue; }
        parsedFiles.Add((f.FileName, accts));
    }
    if (parsedFiles.Count == 0)
        return Results.BadRequest(new { error = $"No transactions found in {string.Join(", ", emptyFiles)}." });
    var knownAccts = parsedFiles.SelectMany(p => p.accts).Select(a => a.AccountNo).Where(a => a != "").Distinct().ToList();

    foreach (var (name, accts) in parsedFiles.OrderBy(p => p.accts.Any(a => a.AccountNo == "")))
        foreach (var acc in accts)
        {
            var acctNo = acc.AccountNo;
            if (acctNo == "")
            {
                if (!string.IsNullOrEmpty(chosenAcct)) acctNo = chosenAcct;
                else if (knownAccts.Count == 1) acctNo = knownAccts[0];
                else { needAccount.Add(name); continue; }
            }
            var target = merged.FirstOrDefault(m => m.AccountNo == acctNo);
            if (target == null) { target = new HdfcParser.Account(acctNo, new(), acc.BankHint); merged.Add(target); }
            foreach (var t0 in acc.Rows)
            {
                // A reference like "046895588141/BWY/ARVINDMA" is stored as "046895588141" (the part before the first '/')
                var t = t0.ReferenceNo?.Contains('/') == true
                    ? t0 with { ReferenceNo = t0.ReferenceNo.Split('/')[0].Trim() is var head && head != "" ? head : t0.ReferenceNo }
                    : t0;
                // Skip cheque deposits and quarterly tax/interest entries
                var desc = t.Description ?? "";
                if (new[] { "CHQ DEP", "QUARTERLY TAX RECOVERED", "QUARTERLY INTEREST CREDIT", "CMS-ARMRCOSBSE", "CGST-Cheque Book",
                            "ARHAM SHARE PRIVATE LIMITED-CBX Internet", "Outward Chq RTN Charges" }
                        .Any(x => desc.Contains(x, StringComparison.OrdinalIgnoreCase))) continue;
                // Entries whose description starts with these
                // "TAX RECOVERED <a/c>" / "INTEREST CREDIT <a/c>": TDS and interest on a linked deposit account
                if (new[] { "FT-", "A2AINT01 -", "NEFT RETURN", "TAX RECOVERED", "INTEREST CREDIT" }
                        .Any(x => desc.TrimStart().StartsWith(x, StringComparison.OrdinalIgnoreCase))) continue;
                var key = string.Join("|", acctNo, t.BookDate, t.ReferenceNo?.Trim() ?? t.Description?.Trim(),
                                      t.Credit ?? 0, t.Debit ?? 0, t.LedgerBalance ?? 0);
                if (seen.Add(key)) target.Rows.Add(t); else repeated++;
            }
        }

    // A bounced RTGS ("RTGS-RETURN-/RETURN/<ref>...-<ref>") nets to zero with its original "RTGS Dr-...-<ref>-..." debit:
    // drop the return credit and the matching debit (same reference, same amount) so neither reaches the ledger.
    foreach (var acc in merged)
    {
        var returns = acc.Rows.Where(r => (r.Description ?? "").TrimStart()
                              .StartsWith("RTGS-RETURN", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var ret in returns)
        {
            var retRef = (ret.Description ?? "").Split('-', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                                                .LastOrDefault() ?? "";
            if (retRef.Length < 8) continue;   // no usable reference: leave both rows for the user to see
            var orig = acc.Rows.FirstOrDefault(r => r != ret && (r.Debit ?? 0) != 0
                && Math.Abs(r.Debit ?? 0) == Math.Abs(ret.Credit ?? 0)
                && (string.Equals(r.ReferenceNo?.Trim(), retRef, StringComparison.OrdinalIgnoreCase)
                    || (r.Description ?? "").Contains(retRef, StringComparison.OrdinalIgnoreCase)));
            if (orig == null) continue;
            // Bank-to-bank (contra): if this reference also appears in another of our accounts, keep both rows
            bool contra = merged.Any(o => o != acc && o.Rows.Any(r =>
                string.Equals(r.ReferenceNo?.Trim(), retRef, StringComparison.OrdinalIgnoreCase)
                || (r.Description ?? "").Contains(retRef, StringComparison.OrdinalIgnoreCase)));
            if (contra) continue;
            acc.Rows.Remove(orig);
            acc.Rows.Remove(ret);
            app.Logger.LogInformation("Dropped returned RTGS {Ref} ({Amount}) on {Account}", retRef, ret.Credit, acc.AccountNo);
        }
    }

    if (needAccount.Count > 0)
        return Results.BadRequest(new { error = $"{string.Join(", ", needAccount)} has no account number. Select the account and upload again.", needAccount = true });

    await using var c = await Open();
    var result = new List<object>();
    foreach (var acc in merged)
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
        result.Add(new { accountNo = acc.AccountNo, bankId, bankName, bankHint = acc.BankHint, rows });
    }
    return Results.Ok(new { fileName = string.Join(", ", form.Files.Select(f => f.FileName)),
                            fileCount = form.Files.Count, repeated, emptyFiles, accounts = result });
}).DisableAntiforgery();

// ---------- Import (writes, in one transaction) ----------
app.MapPost("/api/import", async (ImportRequest req) =>
{
    await using var c = await Open();
    await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
    int inserted = 0, skipped = 0, exported = 0, added = 0, deleted;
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
            else   // a new account: always added to Bank Master
            {
                var ins = new SqlCommand(
                    "INSERT dbo.Bank_Master(Bank_Name, Account_No) OUTPUT INSERTED.Bank_ID VALUES(@n,@a)", c, tx);
                ins.Parameters.AddWithValue("@n", !string.IsNullOrWhiteSpace(acc.BankName) ? acc.BankName
                    : string.IsNullOrWhiteSpace(req.BankName) ? "HDFC" : req.BankName);
                ins.Parameters.AddWithValue("@a", acc.AccountNo);
                bankId = (int)(await ins.ExecuteScalarAsync())!;
                added++;
            }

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
        await Db.FixIftRefs(c, tx);         // INB/IFT pairs matched by date + amount
        await Db.FixTransferRefs(c, tx);   // same-day transfer counters need both sides imported
        await tx.CommitAsync();
        return Results.Ok(new { inserted, skipped, exported, deleted, added });
    }
    catch (Exception ex)
    {
        await tx.RollbackAsync();
        return Results.Problem(ex.Message);
    }
});

// ---------- Batches: which generated file contains which entries ----------
app.MapGet("/api/batches", async () =>
{
    await using var c = await Open();
    var cmd = new SqlCommand(@"
        SELECT b.Batch_No, b.File_Name, b.Created_At,
               (SELECT COUNT(*) FROM dbo.Exported_Refs r WHERE r.Batch_No=b.Batch_No),
               (SELECT COUNT(*) FROM dbo.Exported_Transactions t WHERE t.Batch_No=b.Batch_No),
               STUFF((SELECT DISTINCT ', ' + ISNULL(r.Segment,'BSE_CASH') FROM dbo.Exported_Refs r
                      WHERE r.Batch_No=b.Batch_No FOR XML PATH('')), 1, 2, '')
        FROM dbo.Export_Batches b ORDER BY b.Batch_No DESC", c);
    var list = new List<object>();
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
        list.Add(new { batchNo = r.GetInt32(0), fileName = r.IsDBNull(1) ? null : r.GetString(1),
                       createdAt = r.GetDateTime(2).ToString("dd-MM-yyyy HH:mm"), refs = r.GetInt32(3), entries = r.GetInt32(4),
                       exchange = r.IsDBNull(5) ? null : r.GetString(5) });
    return Results.Ok(list);
});

// Entries of one batch, or (with ref=) the batch(es) holding a reference number
app.MapGet("/api/batch-entries", async (int? batch, string? @ref) =>
{
    await using var c = await Open();
    var cmd = new SqlCommand(@"
        SELECT t.Batch_No, LTRIM(RTRIM(t.Reference_No)), m.Bank_Name, m.Account_No, t.Book_Date, t.Description,
               t.Credit, t.Debit, t.Exported_At, e.Segment
        FROM dbo.Exported_Transactions t LEFT JOIN dbo.Bank_Master m ON m.Bank_ID=t.Bank_ID
        LEFT JOIN dbo.Exported_Refs e ON e.Reference_No=t.Reference_No
        WHERE (@b IS NULL OR t.Batch_No=@b) AND (@r IS NULL OR t.Reference_No LIKE '%'+@r+'%')
        ORDER BY t.Batch_No DESC, t.Reference_No, t.Book_Date", c);
    cmd.Parameters.AddWithValue("@b", (object?)batch ?? DBNull.Value);
    cmd.Parameters.AddWithValue("@r", string.IsNullOrWhiteSpace(@ref) ? DBNull.Value : @ref.Trim());
    var raw = new List<(int? batchNo, string? referenceNo, string? bankName, string? accountNo, string bookDate,
                        string? description, decimal? credit, decimal? debit, string exportedAt, string? segment)>();
    await using (var r = await cmd.ExecuteReaderAsync())
        while (await r.ReadAsync())
        {
            decimal? Dec(int i) => r.IsDBNull(i) ? null : r.GetDecimal(i);
            string? Str(int i) => r.IsDBNull(i) ? null : r.GetValue(i).ToString();
            raw.Add((r.IsDBNull(0) ? null : r.GetInt32(0), Str(1), Str(2), Str(3), r.GetDateTime(4).ToString("dd-MM-yyyy"),
                     Str(5), Dec(6), Dec(7), r.GetDateTime(8).ToString("dd-MM-yyyy HH:mm"), Str(9)));
        }
    // Group key within each batch, same rules as Report 1 (used by the grid and by Regenerate file)
    var list = raw.GroupBy(x => x.batchNo).SelectMany(b =>
    {
        var items = b.ToList();
        var keys = Db.GroupKeys(items.Select(x => (x.referenceNo, x.description)).ToList());
        return items.Select((x, i) => new { x.batchNo, x.referenceNo, groupKey = keys[i] == "" ? x.referenceNo : keys[i],
            x.bankName, x.accountNo, x.bookDate, x.description, x.credit, x.debit, x.exportedAt, x.segment })
            .OrderBy(x => x.groupKey);
    }).ToList();
    return Results.Ok(list);
});

app.Run();

// ---------- Types ----------
record BankInput(string? BankName, string? AccountNo, string? AccountCode = null, string? AccountName = null);
record ExportRequest(string? FileName, List<string> Refs, Dictionary<string, string>? Segments = null);
record DeployRequest(List<string>? Shas);
record ImportRequest(string? FileName, string? BankName, bool AddMissingAccounts, List<AccountRows> Accounts);
record AccountRows(string AccountNo, List<Txn> Rows, string? BankName = null);
record Txn(string BookDate, string? Description, decimal? LedgerBalance, decimal? Credit, decimal? Debit,
           string? ValueDate, string? ReferenceNo, string? Branch);

static class Uat
{
    // Copies the live database into the UAT database (backup + restore on the SQL server).
    // Live is only read (COPY_ONLY backup); the UAT database is replaced.
    public static async Task CopyLive(string uatCs, string liveDb, string uatDb)
    {
        string L = liveDb.Replace("]", "]]"), U = uatDb.Replace("]", "]]");
        string Ls = liveDb.Replace("'", "''"), Us = uatDb.Replace("'", "''");
        SqlConnection.ClearAllPools();
        await using var m = new SqlConnection(new SqlConnectionStringBuilder(uatCs) { InitialCatalog = "master" }.ConnectionString);
        await m.OpenAsync();
        var sql = $@"
            DECLARE @bk NVARCHAR(500) = CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS NVARCHAR(400));
            IF RIGHT(@bk,1) <> '\' SET @bk += '\';
            SET @bk += N'{Ls}_to_UAT.bak';
            DECLARE @data NVARCHAR(400) = CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS NVARCHAR(400));
            DECLARE @log  NVARCHAR(400) = CAST(SERVERPROPERTY('InstanceDefaultLogPath')  AS NVARCHAR(400));
            BACKUP DATABASE [{L}] TO DISK = @bk WITH COPY_ONLY, INIT;
            IF DB_ID(N'{Us}') IS NOT NULL ALTER DATABASE [{U}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
            DECLARE @sql NVARCHAR(MAX) = N'RESTORE DATABASE [{U}] FROM DISK = @bk WITH REPLACE';
            SELECT @sql += N', MOVE N''' + REPLACE(name,'''','''''') + N''' TO N'''
                + CASE type WHEN 1 THEN @log ELSE @data END + N'{Us}_' + REPLACE(name,'''','''''')
                + CASE type WHEN 1 THEN N'.ldf' ELSE N'.mdf' END + N''''
                FROM sys.master_files WHERE database_id = DB_ID(N'{Ls}');
            EXEC sp_executesql @sql, N'@bk NVARCHAR(500)', @bk;
            ALTER DATABASE [{U}] SET MULTI_USER;";
        await new SqlCommand(sql, m) { CommandTimeout = 900 }.ExecuteNonQueryAsync();
        SqlConnection.ClearAllPools();
    }
}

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
    // Report 1 grouping. Rows belong together when they share a reference: their own Reference_No,
    // the number after "INFT/" in the description, or another row's Reference_No written in the description
    // (as a whole word, e.g. "NEFT/046895588141/..."). Returns each row's group key ("" = no reference).
    public static string[] GroupKeys(IReadOnlyList<(string? reference, string? description)> rows)
    {
        var refOf = rows.Select(r => (r.reference ?? "").Trim()).ToArray();
        var known = new HashSet<string>(refOf.Where(x => x.Length >= 6), StringComparer.OrdinalIgnoreCase);
        var keys = rows.Select((r, i) =>
        {
            var set = new List<string>();
            if (refOf[i] != "") set.Add(refOf[i]);
            var d = r.description ?? "";
            var m = System.Text.RegularExpressions.Regex.Match(d, @"INFT/(\d{6,})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success) set.Add(m.Groups[1].Value);
            foreach (var w in System.Text.RegularExpressions.Regex.Split(d, @"[^A-Za-z0-9]+"))
                if (w.Length >= 6 && known.Contains(w)) set.Add(w);
            return set.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }).ToArray();

        // Union-find over rows that share any key
        var parent = Enumerable.Range(0, rows.Count).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        var firstRowOfKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < keys.Length; i++)
            foreach (var k in keys[i])
                if (firstRowOfKey.TryGetValue(k, out var j)) parent[Find(i)] = Find(j); else firstRowOfKey[k] = i;

        // Group label: the key shared by the most rows in the group (ties: the shorter, then alphabetical)
        var label = new Dictionary<int, string>();
        foreach (var grp in Enumerable.Range(0, rows.Count).Where(i => keys[i].Count > 0).GroupBy(Find))
            label[grp.Key] = grp.SelectMany(i => keys[i]).GroupBy(k => k, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Length).ThenBy(g => g.Key).First().Key;
        return Enumerable.Range(0, rows.Count).Select(i => keys[i].Count > 0 ? label[Find(i)] : "").ToArray();
    }

    // Other account of an internal transfer: "Transfer-<account>" anywhere, or a description starting "-<account>"
    public const string TransferPattern = @"(?:Transfer|^\s*)-(\d{9,})";

    // Reference for an internal transfer, the same on both sides: yyMMdd + last 2 digits of the paying
    // account + last 2 of the receiving one. bookDate is dd-MM-yyyy; amount is the own side (debit negative).
    public static string TransferRef(string bookDate, string own, string other, decimal amount)
    {
        var d = DateTime.ParseExact(bookDate, "dd-MM-yyyy", CultureInfo.InvariantCulture);
        var (from, to) = amount < 0 ? (own, other) : (other, own);
        return d.ToString("yyMMdd") + from[^2..] + to[^2..];
    }

    // Sets the reference of every internal transfer ("Transfer-<account>" / "-<account>") in Bank_Transactions.
    // Several transfers on one day between the same two accounts in the same direction share the base
    // reference, so each gets a counter: the 1st keeps it, the 2nd gets "2" appended, then "3"...
    // Each side is numbered in the same order (amount high to low, then entry order), so both sides match.
    public static async Task FixTransferRefs(SqlConnection c, SqlTransaction? tx = null)
    {
        var rows = new List<(long id, string baseRef, decimal amt)>();
        await using (var r = await new SqlCommand(@"
            SELECT t.Txn_ID, t.Book_Date, m.Account_No, t.Description, ISNULL(t.Credit, t.Debit)
            FROM dbo.Bank_Transactions t JOIN dbo.Bank_Master m ON m.Bank_ID = t.Bank_ID
            WHERE (t.Description LIKE '%Transfer-[0-9][0-9][0-9][0-9][0-9][0-9]%'
                   OR LTRIM(t.Description) LIKE '-[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]%')", c, tx).ExecuteReaderAsync())
            while (await r.ReadAsync())
            {
                var to = System.Text.RegularExpressions.Regex.Match(r.GetString(3), TransferPattern).Groups[1].Value;
                if (to == "" || to == r.GetString(2) || r.IsDBNull(4)) continue;
                rows.Add((r.GetInt64(0), TransferRef(r.GetDateTime(1).ToString("dd-MM-yyyy"), r.GetString(2), to, r.GetDecimal(4)), r.GetDecimal(4)));
            }
        // Group by base reference and side (debit = paying account, credit = receiving account)
        foreach (var side in rows.GroupBy(x => (x.baseRef, x.amt < 0)))
        {
            int n = 0;
            foreach (var x in side.OrderByDescending(x => Math.Abs(x.amt)).ThenBy(x => x.id))
            {
                n++;
                var u = new SqlCommand("UPDATE dbo.Bank_Transactions SET Reference_No=@r WHERE Txn_ID=@id", c, tx);
                u.Parameters.AddWithValue("@r", n == 1 ? x.baseRef : x.baseRef + n);
                u.Parameters.AddWithValue("@id", x.id);
                await u.ExecuteNonQueryAsync();
            }
        }
    }

    // "INB/IFT/..." entries carry no reference number. A credit and a debit with the same book date and
    // amount, in two different accounts, are the two sides of one transfer: both get the reference
    // "IFT" + yy + ddMM + 2-digit counter for that day (e.g. IFT26071201), so Report 1 pairs them and the
    // file's 6-character Reference No (last 6) is ddMMnn. Pairs are numbered by amount (high to low), then
    // entry order. A number already exported is reused only by a pair of the same amount (the same transfer,
    // which is then removed again like any exported entry); a different pair skips to the next free number.
    public static async Task FixIftRefs(SqlConnection c, SqlTransaction? tx = null)
    {
        var rows = new List<(long id, DateTime date, string acct, decimal cr, decimal dr)>();
        await using (var r = await new SqlCommand(@"
            SELECT t.Txn_ID, t.Book_Date, m.Account_No, ISNULL(t.Credit,0), ISNULL(t.Debit,0)
            FROM dbo.Bank_Transactions t JOIN dbo.Bank_Master m ON m.Bank_ID = t.Bank_ID
            WHERE LTRIM(t.Description) LIKE 'INB/IFT/%'
              AND (t.Reference_No IS NULL OR LTRIM(RTRIM(t.Reference_No)) = '' OR t.Reference_No LIKE '%IFT%')
            ORDER BY t.Txn_ID", c, tx).ExecuteReaderAsync())
            while (await r.ReadAsync())
                rows.Add((r.GetInt64(0), r.GetDateTime(1), r.GetString(2), r.GetDecimal(3), r.GetDecimal(4)));

        // IFT references exported earlier, with their amount
        var exported = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        await using (var r = await new SqlCommand(@"
            SELECT Reference_No, MAX(ABS(ISNULL(Credit, Debit))) FROM dbo.Exported_Transactions
            WHERE Reference_No LIKE 'IFT%' GROUP BY Reference_No", c, tx).ExecuteReaderAsync())
            while (await r.ReadAsync()) if (!r.IsDBNull(1)) exported[r.GetString(0)] = r.GetDecimal(1);

        var refOf = new Dictionary<long, string?>();
        foreach (var x in rows) refOf[x.id] = null;
        foreach (var day in rows.GroupBy(x => x.date))
        {
            var pairs = new List<(decimal amt, long crId, long drId)>();
            foreach (var amtGrp in day.GroupBy(x => Math.Abs(x.cr != 0 ? x.cr : x.dr)).Where(g => g.Key != 0))
            {
                var debits = amtGrp.Where(x => x.cr == 0 && x.dr != 0).ToList();
                foreach (var cr in amtGrp.Where(x => x.cr != 0))
                {
                    var dr = debits.FirstOrDefault(d => d.acct != cr.acct);
                    if (dr.id == 0) continue;
                    debits.Remove(dr);
                    pairs.Add((amtGrp.Key, cr.id, dr.id));
                }
            }
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var prefix = "IFT" + day.Key.ToString("yy") + day.Key.ToString("ddMM");
            foreach (var p in pairs.OrderByDescending(p => p.amt).ThenBy(p => Math.Min(p.crId, p.drId)))
            {
                string refNo; int n = 0;
                do refNo = prefix + (++n).ToString("00");
                while (used.Contains(refNo) || (exported.TryGetValue(refNo, out var ea) && ea != p.amt));
                used.Add(refNo);
                refOf[p.crId] = refNo; refOf[p.drId] = refNo;
            }
        }
        foreach (var (id, refNo) in refOf)
        {
            var u = new SqlCommand("UPDATE dbo.Bank_Transactions SET Reference_No=@r WHERE Txn_ID=@id", c, tx);
            u.Parameters.AddWithValue("@r", (object?)refNo ?? DBNull.Value);
            u.Parameters.AddWithValue("@id", id);
            await u.ExecuteNonQueryAsync();
        }
        await new SqlCommand(@"DELETE t FROM dbo.Bank_Transactions t
            WHERE t.Reference_No LIKE 'IFT%' AND EXISTS (SELECT 1 FROM dbo.Exported_Refs e WHERE e.Reference_No = t.Reference_No)",
            c, tx).ExecuteNonQueryAsync();
    }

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
    public record Account(string AccountNo, List<Txn> Rows, string? BankHint = "HDFC");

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

    public static List<string> SplitCsv(string line)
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

// Picks the right parser for a file: HDFC consolidated CSV, or the
// "Trans Date / Value Date / Description/Narration ..." statement as .txt or .xls
static class StatementParser
{
    static readonly System.Text.RegularExpressions.Regex Amt = new(@"^-?\d{1,3}(?:,\d{3})*(?:\.\d+)?$|^-?\d+(?:\.\d+)?$");
    // date,date,description(may contain commas),ref,debit,credit,balance  (amounts have unquoted thousand commas)
    static readonly System.Text.RegularExpressions.Regex TxtRow = new(
        @"^(\d{4}-\d{2}-\d{2}),(\d{4}-\d{2}-\d{2}),(.*?),([^,]*),\s*(-?\d{1,3}(?:,\d{3})*\.\d{2}|-)\s*,\s*(-?\d{1,3}(?:,\d{3})*\.\d{2}|-)\s*,\s*(-?\d{1,3}(?:,\d{3})*\.\d{2})?\s*$");

    public static List<HdfcParser.Account> Parse(string fileName, Stream s)
    {
        if (fileName.EndsWith(".xls", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            return ParseExcel(s);
        var text = new StreamReader(s).ReadToEnd();
        if (text.Contains("Statement of Account for")) return HdfcParser.Parse(text);
        if (text.Contains("Transaction Date,Transaction Description,Transaction Amount")) return ParseHdfcDetail(text);
        if (text.Contains("Transaction Date,Description,Amount,C.D.Falg")) return ParseHdfcFlag(text);
        if (text.Contains("S.NO,Transaction Date")) return ParseAxis(text);
        if (text.Contains("Tran Date,Tran Particular") || text.Contains("\"Tran Date\",\"Tran Particular\"")) return ParseIciciCsv(text);
        if (text.Contains("Transaction ID\tValue Date")) return ParseIciciTab(text);
        return ParseTxt(text);
    }

    static string[] Lines(string text) => text.Replace("\r", "").Split('\n');
    static string AcctFrom(string text, string pattern)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, pattern);
        return m.Success ? m.Groups[1].Value : "";
    }
    // Amount + "D"/"DR"/"C"/"CR" → (debit, credit); debit stored negative by Make()
    static (decimal? dr, decimal? cr) Side(decimal? amt, string? dc) =>
        (dc ?? "").Trim().ToUpperInvariant().StartsWith("D") ? (amt, null) : (null, amt);

    // HDFC "Statement of Account" with Transaction Amount + Debit / Credit columns
    static List<HdfcParser.Account> ParseHdfcDetail(string text)
    {
        var acc = new HdfcParser.Account(AcctFrom(text, @"Account No\s*:\s*(\d+)"), new(), "HDFC");
        foreach (var line in Lines(text))
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d{2}/\d{2}/\d{4}")) continue;
            var f = HdfcParser.SplitCsv(line);
            if (f.Count < 8) continue;
            int n = f.Count;   // description may contain commas: take fixed columns from both ends
            var desc = string.Join(",", f.Skip(1).Take(n - 7));
            var (dr, cr) = Side(Num(f[n - 6]), f[n - 5]);
            acc.Rows.Add(Make(f[0], f[n - 3], desc, f[n - 4], dr, cr, Num(f[n - 1])) with { Branch = Clean(f[n - 2]) });
        }
        return acc.Rows.Count > 0 ? new() { acc } : new();
    }

    // HDFC "Statement of Account" (newer export, no balance column):
    // Transaction Date,Description,Amount,C.D.Falg,Reference No,Value Date,Branch Name
    static List<HdfcParser.Account> ParseHdfcFlag(string text)
    {
        var acc = new HdfcParser.Account(AcctFrom(text, @"Account No\s*:\s*(\d+)"), new(), "HDFC");
        foreach (var line in Lines(text))
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d{2}/\d{2}/\d{4}")) continue;
            var f = HdfcParser.SplitCsv(line);
            if (f.Count > 7 && f[^1].Trim() == "") f.RemoveAt(f.Count - 1);   // rows end with a stray comma
            if (f.Count < 7) continue;
            int n = f.Count;   // description may contain commas: take fixed columns from both ends
            var desc = string.Join(",", f.Skip(1).Take(n - 6));
            var (dr, cr) = Side(Num(f[n - 5]), f[n - 4]);
            acc.Rows.Add(Make(f[0], f[n - 2], desc, f[n - 3], dr, cr, null) with { Branch = Clean(f[n - 1]) });
        }
        return acc.Rows.Count > 0 ? new() { acc } : new();
    }

    // Axis: S.NO,Txn Date,Value Date,Particulars,Amount,DR/CR,Balance,Cheque,Branch
    static List<HdfcParser.Account> ParseAxis(string text)
    {
        var acc = new HdfcParser.Account(AcctFrom(text, @"Statement of Account No\s*-\s*(\d+)"), new(), "AXIS");
        foreach (var line in Lines(text))
        {
            var f = HdfcParser.SplitCsv(line);
            if (f.Count < 9 || Dmy(f[1]) == null) continue;
            var (dr, cr) = Side(Num(f[4]), f[5]);
            // No reference column: use the UTR/ref embedded in Particulars when there is one
            var refNo = Clean(f[7]) ?? AcctFrom(f[3], @"/((?:[A-Z]{4}[RHN]\d{10,})|\d{12})/");
            // Internal transfer "Transfer-<account>" or "-<account>": the part after '-' is the other account. Both sides
            // get the same reference (date + both accounts + amount) so Report 1 pairs them.
            var to = AcctFrom(f[3], Db.TransferPattern);
            if (to != "" && to != acc.AccountNo && acc.AccountNo != "" && Dmy(f[1]) is string td && (dr ?? cr) is decimal amt)
                refNo = Db.TransferRef(td, acc.AccountNo, to, dr != null ? -Math.Abs(amt) : Math.Abs(amt));
            acc.Rows.Add(Make(f[1], f[2], f[3], refNo, dr, cr, Num(f[6])) with { Branch = Clean(f[8]) });
        }
        return acc.Rows.Count > 0 ? new() { acc } : new();
    }

    // ICICI CSV: Account Number,Tran Date,Tran Particular,Tran Remarks,Inst Num,Sol,Currency,Dr,Cr,Bal,Branch
    static List<HdfcParser.Account> ParseIciciCsv(string text)
    {
        // One file can hold several accounts (one block each, fields may be quoted)
        var accts = new Dictionary<string, HdfcParser.Account>();
        foreach (var line in Lines(text))
        {
            var f = HdfcParser.SplitCsv(line);
            if (f.Count < 11 || !f[0].Trim().StartsWith("Ac No:")) continue;
            var no = AcctFrom(f[0], @"Ac No:\s*(\d+)");
            if (!accts.TryGetValue(no, out var acc)) accts[no] = acc = new HdfcParser.Account(no, new(), "ICICI");
            int n = f.Count;   // particulars may contain commas
            var part = string.Join(",", f.Skip(2).Take(n - 10));
            decimal? dr = Num(f[n - 4]), cr = Num(f[n - 3]);
            if (dr == 0) dr = null; if (cr == 0) cr = null;
            if (part.Trim() == "B/F") part = "Opening Balance";
            acc.Rows.Add(Make(f[1], f[1], part, Clean(f[n - 7]) ?? Clean(f[n - 8]), dr, cr, Num(f[n - 2])) with { Branch = Clean(f[n - 1]) });
        }
        return accts.Values.Where(a => a.Rows.Count > 0).ToList();
    }

    // ICICI tab-separated "Detailed Statement": No, Txn ID, Value Date, Posted, Cheque, Description, Cr/Dr, Amount, Balance
    static List<HdfcParser.Account> ParseIciciTab(string text)
    {
        var acc = new HdfcParser.Account(AcctFrom(text, @"Account Id\s*:\s*(\d+)"), new(), "ICICI");
        foreach (var line in Lines(text))
        {
            var f = line.Split('\t');
            if (f.Length < 9 || !int.TryParse(f[0].Trim(), out _)) continue;
            var (dr, cr) = Side(Num(f[7]), f[6]);
            acc.Rows.Add(Make(f[3], f[2], f[5], Clean(f[4]) ?? f[1], dr, cr, Num(f[8])));
        }
        return acc.Rows.Count > 0 ? new() { acc } : new();
    }

    static decimal? Num(string? v)
    {
        // Handles "89,200,000.00", Indian "9,10,00,000.00", tabs, and Axis-style "-,12,02,72,851.56"
        v = System.Text.RegularExpressions.Regex.Replace(v ?? "", @"[\s,]", "");
        if (v == "" || v == "-") return null;
        return decimal.TryParse(v, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                                CultureInfo.InvariantCulture, out var d) ? d : null;
    }
    static string? Dmy(string? v)
    {
        v = v?.Trim().Split(' ')[0];   // drop any time part
        if (string.IsNullOrEmpty(v)) return null;
        string[] fmts = { "yyyy-MM-dd", "dd-MM-yyyy", "dd-MMM-yyyy", "dd/MM/yyyy", "dd-MMM-yy", "dd/MMM/yyyy" };
        return DateTime.TryParseExact(v, fmts, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("dd-MM-yyyy") : null;
    }
    static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    // Debits are stored negative, same as the HDFC import
    static Txn Make(string date, string? vdate, string? desc, string? refNo, decimal? dr, decimal? cr, decimal? bal) =>
        new(Dmy(date)!, Clean(desc), bal, cr, dr is decimal d ? -Math.Abs(d) : null, Dmy(vdate), Clean(refNo), null);

    static List<HdfcParser.Account> ParseTxt(string text)
    {
        var acc = new HdfcParser.Account("", new(), "Other");
        foreach (var raw in text.Split('\n'))
        {
            var m = TxtRow.Match(raw.TrimEnd('\r'));
            if (!m.Success) continue;
            var g = m.Groups;
            acc.Rows.Add(Make(g[1].Value, g[2].Value, g[3].Value, g[4].Value, Num(g[5].Value), Num(g[6].Value), Num(g[7].Value)));
        }
        return acc.Rows.Count > 0 ? new() { acc } : new();
    }

    static List<HdfcParser.Account> ParseExcel(Stream s)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var ms = new MemoryStream(); s.CopyTo(ms); ms.Position = 0;
        using var r = ExcelDataReader.ExcelReaderFactory.CreateReader(ms);
        string acctNo = ""; bool inRows = false, icici = false;
        var acc = new HdfcParser.Account("", new(), "Other");
        string? Cell(int i) => i < r.FieldCount ? r.GetValue(i) switch
        {
            null => null, DateTime d => d.ToString("dd-MM-yyyy"),
            double d => d.ToString(CultureInfo.InvariantCulture), var o => o.ToString()
        } : null;

        while (r.Read())
        {
            var c0 = Cell(0)?.Trim() ?? "";
            if (c0.StartsWith("Account No", StringComparison.OrdinalIgnoreCase) ||
                c0.StartsWith("A/C No", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 1; i < r.FieldCount; i++)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(Cell(i) ?? "", @"\d{6,}");
                    if (m.Success) { acctNo = m.Value; break; }
                }
                continue;
            }
            if (c0.Equals("Trans Date", StringComparison.OrdinalIgnoreCase)) { inRows = true; continue; }
            // ICICI "Detailed Statement": S.N., Tran. Id, Value Date, Transaction Date, Posted Date,
            // Cheque/Ref No, Remarks, Withdrawal, Deposit, Balance
            if (c0.Equals("S.N.", StringComparison.OrdinalIgnoreCase)) { inRows = icici = true; continue; }
            if (icici)
            {
                if (!inRows || !int.TryParse(c0, out _) || Dmy(Cell(3)) == null) continue;
                acc.Rows.Add(Make(Cell(3)!, Cell(2), Cell(6), Clean(Cell(5)) ?? Cell(1),
                                  Num(Cell(7)), Num(Cell(8)), Num(Cell(9))));
                continue;
            }
            if (!inRows || Dmy(c0) == null) continue;
            acc.Rows.Add(Make(c0, Cell(1), Cell(2), Cell(3), Num(Cell(4)), Num(Cell(5)), Num(Cell(6))));
        }
        return acc.Rows.Count > 0 ? new() { acc with { AccountNo = acctNo, BankHint = icici ? "ICICI" : acc.BankHint } } : new();
    }
}

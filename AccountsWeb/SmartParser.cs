using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

// Reads a bank statement in any table-like format (CSV, TSV, pipe, semicolon, fixed-width text, .xls/.xlsx).
// It finds the header row by its column names and works out which column is the date, description,
// reference, debit, credit, amount, Dr/Cr flag and balance. The mapping can be overridden from the page,
// so a new bank format can be imported without code changes.
static class SmartParser
{
    // Column positions (-1 = not present). HeaderRow is the 0-based row that holds the column names.
    public record Map(int HeaderRow = -1, int Date = -1, int ValueDate = -1, int Desc = -1, int Ref = -1,
                      int Debit = -1, int Credit = -1, int Amount = -1, int DrCr = -1, int Balance = -1);

    public record Override(Map? Map, string? Account, string? Bank);

    public record Detected(string FileName, string Format, int HeaderRow, List<string> Headers, Map Map,
                           string Account, string Bank, int RowCount, List<Txn> Sample, List<List<string>> Raw);

    // ---------- reading the file into rows of cells ----------
    public static (List<List<string>> rows, string format) ReadTable(string fileName, byte[] bytes)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is ".xls" or ".xlsx" or ".xlsm" || LooksLikeExcel(bytes))
        {
            try { return (ReadExcel(bytes), "Excel"); } catch { /* not really Excel: read as text */ }
        }
        var text = Decode(bytes);
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        // Try every delimiter plus fixed-width; keep the split whose header row is recognised best
        var options = new List<(List<List<string>> rows, string name)>();
        foreach (var (c, name) in new[] { (',', "CSV"), ('\t', "Tab separated"), ('|', "Pipe separated"), (';', "Semicolon separated") })
            if (lines.Any(l => l.Contains(c))) options.Add((lines.Select(l => Split(l, c)).ToList(), name));
        options.Add((lines.Select(l => Regex.Split(l.Trim(), @"\s{2,}").ToList()).ToList(), "Fixed-width text"));
        return options.OrderByDescending(o => HeaderScore(o.rows)).ThenByDescending(o => Rows(o.rows, Guess(o.rows)).Count).First() is var best
            ? (best.rows, best.name) : default;
    }

    // How well the best header row in these rows is recognised (0 = none)
    static int HeaderScore(List<List<string>> rows)
    {
        var m = Guess(rows);
        if (m.HeaderRow < 0) return 0;
        return new[] { m.Date, m.ValueDate, m.Desc, m.Ref, m.Debit, m.Credit, m.Amount, m.DrCr, m.Balance }.Count(i => i >= 0)
               * 1000 + Math.Min(Rows(rows, m).Count, 999);
    }

    static bool LooksLikeExcel(byte[] b) =>
        b.Length > 4 && ((b[0] == 0xD0 && b[1] == 0xCF) || (b[0] == 0x50 && b[1] == 0x4B));   // OLE2 or zip

    static List<List<string>> ReadExcel(byte[] bytes)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var ms = new MemoryStream(bytes);
        using var r = ExcelDataReader.ExcelReaderFactory.CreateReader(ms);
        var rows = new List<List<string>>();
        do
        {
            while (r.Read())
            {
                var row = new List<string>();
                for (int i = 0; i < r.FieldCount; i++)
                    row.Add(r.GetValue(i) switch
                    {
                        null => "",
                        DateTime dt => dt.ToString("dd-MM-yyyy"),
                        double x => x.ToString(CultureInfo.InvariantCulture),
                        var o => o.ToString() ?? ""
                    });
                rows.Add(row);
            }
        } while (rows.Count == 0 && r.NextResult());   // first sheet that has data
        return rows;
    }

    static string Decode(byte[] b)
    {
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
        try { return new UTF8Encoding(false, true).GetString(b); }
        catch { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); return Encoding.GetEncoding(1252).GetString(b); }
    }

    static List<string> Split(string line, char d)
    {
        var res = new List<string>(); var sb = new StringBuilder(); bool q = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"') { if (q && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else q = !q; }
            else if (ch == d && !q) { res.Add(sb.ToString().Trim()); sb.Clear(); }
            else sb.Append(ch);
        }
        res.Add(sb.ToString().Trim());
        return res;
    }

    // ---------- recognising the columns ----------
    static string Compact(string h) => Regex.Replace(h.ToLowerInvariant(), "[^a-z]", "");

    // Which role a header cell plays, or null
    static string? Role(string header)
    {
        var h = Compact(header);
        if (h == "") return null;
        if (h is "drcr" or "crdr" or "cd" or "dc" or "type" or "txntype" or "transactiontype" or "indicator"
            || h.StartsWith("cdf") || h.StartsWith("drcr") || h.StartsWith("crdr")
            || (h.Contains("debit") && h.Contains("credit")) || h.Contains("dcflag") || h.Contains("cdflag")) return "drcr";
        if (h.Contains("balance") || h is "bal" or "runningbal") return "balance";
        if (h.Contains("value") && h.Contains("date") || h is "valuedt" or "valdate") return "valueDate";
        if (h.Contains("date") || h is "txndt" or "trandt" or "dt") return "date";
        if (h.Contains("debit") || h.Contains("withdrawal") || h.Contains("paidout") || h is "dr" or "dramount" or "dramt") return "debit";
        if (h.Contains("credit") || h.Contains("deposit") || h.Contains("paidin") || h is "cr" or "cramount" or "cramt") return "credit";
        if (h.Contains("amount") || h is "amt" or "amountinr" or "inr") return "amount";
        if (h.Contains("narration") || h.Contains("description") || h.Contains("particular") || h.Contains("remark")
            || h.Contains("detail") || h is "desc" or "narr") return "desc";
        if (h.Contains("ref") || h.Contains("cheque") || h.Contains("chq") || h.Contains("utr") || h.Contains("instrument")
            || h is "transactionid" or "tranid" or "txnid") return "ref";
        return null;
    }

    // The page may fix only the header row (all columns -1): then detect the columns of that row
    static Map Resolve(List<List<string>> rows, Map? m)
    {
        if (m == null) return Guess(rows);
        bool noCols = m.Date < 0 && m.ValueDate < 0 && m.Desc < 0 && m.Ref < 0 && m.Debit < 0 && m.Credit < 0
                      && m.Amount < 0 && m.DrCr < 0 && m.Balance < 0;
        return noCols && m.HeaderRow >= 0 ? Guess(rows, m.HeaderRow) : m;
    }

    public static Map Guess(List<List<string>> rows, int? fixedRow = null)
    {
        int bestRow = fixedRow is int fr && fr < rows.Count ? fr : -1, bestScore = 0;
        if (bestRow < 0)
        for (int r = 0; r < Math.Min(rows.Count, 100); r++)
        {
            var roles = rows[r].Select(Role).Where(x => x != null).ToList();
            bool hasDate = roles.Contains("date"), hasMoney = roles.Any(x => x is "debit" or "credit" or "amount");
            int score = roles.Distinct().Count();
            if (hasDate && hasMoney && score > bestScore) { bestScore = score; bestRow = r; }
        }
        if (bestRow < 0) return new Map();
        var m = new Map(HeaderRow: bestRow);
        var h = rows[bestRow];
        for (int i = 0; i < h.Count; i++)
        {
            m = Role(h[i]) switch
            {
                "date" when m.Date < 0 => m with { Date = i },
                "valueDate" when m.ValueDate < 0 => m with { ValueDate = i },
                "desc" when m.Desc < 0 => m with { Desc = i },
                "ref" when m.Ref < 0 => m with { Ref = i },
                "debit" when m.Debit < 0 => m with { Debit = i },
                "credit" when m.Credit < 0 => m with { Credit = i },
                "amount" when m.Amount < 0 => m with { Amount = i },
                "drcr" when m.DrCr < 0 => m with { DrCr = i },
                "balance" when m.Balance < 0 => m with { Balance = i },
                _ => m
            };
        }
        // A date column without its own header word falls back to the value date
        if (m.Date < 0 && m.ValueDate >= 0) m = m with { Date = m.ValueDate };
        return m;
    }

    public static string GuessAccount(List<List<string>> rows, int headerRow, string fileName)
    {
        var top = string.Join("\n", rows.Take(Math.Max(headerRow, 0) + 1).Select(r => string.Join(" ", r)));
        var m = Regex.Match(top, @"(?i)(?:account|a/c|acct)[^0-9\n]{0,30}(\d[\d\- ]{6,22}\d)");
        if (m.Success) return Regex.Replace(m.Groups[1].Value, @"\D", "");
        return "";
    }

    static readonly string[] Banks = { "HDFC", "ICICI", "AXIS", "SBI", "STATE BANK", "KOTAK", "YES BANK", "IDFC", "INDUSIND",
                                       "BANK OF BARODA", "CANARA", "RBL", "IDBI", "PUNJAB NATIONAL", "UNION BANK", "FEDERAL", "AU SMALL" };
    // File name first, then the statement heading above the column names, then the whole file
    public static string GuessBank(List<List<string>> rows, string fileName, int headerRow = -1)
    {
        var top = string.Join("\n", rows.Take(Math.Max(headerRow, 0)).Select(r => string.Join(" ", r)));
        var all = string.Join("\n", rows.Take(200).Select(r => string.Join(" ", r)));
        foreach (var text in new[] { fileName, top, all })
        {
            var u = text.ToUpperInvariant();
            var b = Banks.FirstOrDefault(u.Contains);
            if (b != null) return b switch { "STATE BANK" => "SBI", "YES BANK" => "YES", "BANK OF BARODA" => "BOB", var x => x };
        }
        return "Other";
    }

    // ---------- turning rows into transactions ----------
    static readonly string[] DateFormats = {
        "dd-MM-yyyy", "dd/MM/yyyy", "dd.MM.yyyy", "d-M-yyyy", "d/M/yyyy", "dd-MM-yy", "dd/MM/yy", "yyyy-MM-dd", "yyyy/MM/dd",
        "dd-MMM-yyyy", "dd/MMM/yyyy", "dd MMM yyyy", "d MMM yyyy", "dd-MMM-yy", "dd MMM yy", "MMM dd, yyyy", "dd MMMM yyyy" };

    public static string? Date(string? v)
    {
        v = (v ?? "").Trim().Trim('\'');
        if (v == "") return null;
        // drop a time part ("04/12/2026 09:29:10", "04/12/2026 12:00 AM", "2026-12-04T10:00:00")
        var core = Regex.Replace(v, @"[ T]\d{1,2}:\d{2}(:\d{2})?(\.\d+)?\s*([AaPp][Mm])?$", "").Trim();
        foreach (var s in new[] { core, v })
            if (DateTime.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d)
                && d.Year > 1990 && d.Year < 2100)
                return d.ToString("dd-MM-yyyy");
        // Excel serial number
        if (double.TryParse(core, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n > 30000 && n < 80000)
            return DateTime.FromOADate(n).ToString("dd-MM-yyyy");
        return null;
    }

    // "1,63,73,906.34", "(500.00)", "1,000.00 Dr", "₹ 250" → number; the Dr/Cr suffix is returned too
    public static (decimal? val, string? side) Money(string? v)
    {
        v = (v ?? "").Trim();
        if (v == "" || v == "-") return (null, null);
        string? side = Regex.Match(v, @"(?i)\b(dr|cr)\.?\s*$") is { Success: true } sm ? sm.Groups[1].Value.ToUpperInvariant() : null;
        bool paren = v.StartsWith("(") && v.EndsWith(")");
        var digits = Regex.Replace(v, @"[^\d.\-]", "");
        if (!decimal.TryParse(digits, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d))
            return (null, side);
        return (paren ? -Math.Abs(d) : d, side);
    }

    public static List<Txn> Rows(List<List<string>> rows, Map m)
    {
        var list = new List<Txn>();
        if (m.HeaderRow < 0 || m.Date < 0) return list;
        string Cell(List<string> r, int i) => i >= 0 && i < r.Count ? r[i] : "";
        foreach (var r in rows.Skip(m.HeaderRow + 1))
        {
            var date = Date(Cell(r, m.Date));
            if (date == null) continue;   // opening/closing/total lines and blank lines
            decimal? dr = null, cr = null;
            if (m.Debit >= 0 || m.Credit >= 0)
            {
                dr = Money(Cell(r, m.Debit)).val; cr = Money(Cell(r, m.Credit)).val;
                if (dr == 0) dr = null; if (cr == 0) cr = null;
            }
            if (dr == null && cr == null && m.Amount >= 0)
            {
                var (amt, suffix) = Money(Cell(r, m.Amount));
                var flag = (m.DrCr >= 0 ? Cell(r, m.DrCr) : suffix ?? "").Trim().ToUpperInvariant();
                if (amt is decimal a && a != 0)
                {
                    bool debit = flag.StartsWith("D") || flag.Contains("WITHDRAW") || (flag == "" && a < 0);
                    if (debit) dr = Math.Abs(a); else cr = Math.Abs(a);
                }
            }
            if (dr == null && cr == null) continue;
            var bal = Money(Cell(r, m.Balance));
            decimal? balance = bal.val is decimal b && bal.side == "DR" ? -Math.Abs(b) : bal.val;
            string? S(int i) => Cell(r, i) is var s && s.Trim() != "" ? s.Trim() : null;
            list.Add(new Txn(date, S(m.Desc), m.Balance >= 0 ? balance : null, cr, dr is decimal x ? -Math.Abs(x) : null,
                             m.ValueDate >= 0 ? Date(Cell(r, m.ValueDate)) : null, S(m.Ref), null));
        }
        return list;
    }

    // ---------- whole file ----------
    public static Detected Detect(string fileName, byte[] bytes, Override? o = null)
    {
        var (rows, format) = ReadTable(fileName, bytes);
        var map = Resolve(rows, o?.Map);
        var headers = map.HeaderRow >= 0 && map.HeaderRow < rows.Count ? rows[map.HeaderRow] : new List<string>();
        var txns = Rows(rows, map);
        var acct = !string.IsNullOrWhiteSpace(o?.Account) ? o!.Account!.Trim() : GuessAccount(rows, map.HeaderRow, fileName);
        var bank = !string.IsNullOrWhiteSpace(o?.Bank) ? o!.Bank!.Trim() : GuessBank(rows, fileName, map.HeaderRow);
        var raw = rows.Skip(Math.Max(map.HeaderRow, 0)).Take(8).ToList();
        return new Detected(fileName, format, map.HeaderRow, headers, map, acct, bank, txns.Count, txns.Take(5).ToList(), raw);
    }

    public static List<HdfcParser.Account> Parse(string fileName, byte[] bytes, Override? o = null)
    {
        var (rows, _) = ReadTable(fileName, bytes);
        var map = Resolve(rows, o?.Map);
        var txns = Rows(rows, map);
        if (txns.Count == 0) return new();
        var acct = !string.IsNullOrWhiteSpace(o?.Account) ? o!.Account!.Trim() : GuessAccount(rows, map.HeaderRow, fileName);
        var bank = !string.IsNullOrWhiteSpace(o?.Bank) ? o!.Bank!.Trim() : GuessBank(rows, fileName, map.HeaderRow);
        return new() { new HdfcParser.Account(acct, txns, bank) };
    }
}

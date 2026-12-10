using Newtonsoft.Json;
using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace DiamondDesktop.Data;

// Writable tables. created_at/updated_at are deliberately unmapped everywhere: Postgres owns them,
// and a mapped DateTime would be sent as 0001-01-01 on insert. Read them from the views instead.

[Table("profiles")]
public class Profile : BaseModel
{
    [PrimaryKey("id", true)] public Guid Id { get; set; }
    [Column("full_name")] public string? FullName { get; set; }
    [Column("role")] public string Role { get; set; } = "";
    [Column("active")] public bool Active { get; set; } = true;
}

[Table("grade")]
public class Grade : BaseModel
{
    [PrimaryKey("grade_id", false)] public long GradeId { get; set; }
    [Column("code")] public string Code { get; set; } = "";

    // Confirmed against the live table: plain text, semicolon-separated, e.g. "NO1;NO 1;1".
    // These are the spellings the Excel workbooks use, and the import resolves through them so a
    // legacy sheet does not have to be rewritten to load (docs/08 §4).
    [Column("aliases")] public string? Aliases { get; set; }
    [Column("display_name")] public string? DisplayName { get; set; }
    [Column("sort_order")] public int SortOrder { get; set; }
    [Column("active")] public bool Active { get; set; } = true;

    /// <summary>
    /// What every picker, filter and report calls this grade: the mark the office's own printed
    /// sheet uses.
    ///
    /// The catalogue holds three names for one grade -- the code "NO II", the display name
    /// "No. II Spotted" and the mark "#" -- and the app used to show a different one on each
    /// screen. Somebody holding the paper against the Stock page had to translate, and the PDF
    /// importer had already been taught the marks anyway, because that is what a sheet prints.
    /// One vocabulary, and it is the paper's.
    ///
    /// Falls back to the code, which is itself what the sheet prints for most grades -- OW, GH,
    /// LC 1, FL. Never to the empty string: a picker entry with no text is a row nobody can pick.
    /// </summary>
    public string ShortName => GradeNames.Short(Code);

    /// <summary>
    /// The mark, so the WPF fallback prints a grade rather than a type name.
    ///
    /// An editable ComboBox renders its text box through TextSearch.TextPath, and when that path
    /// cannot be read it falls back to ToString(). EditableCellComboBox sets the path, but a
    /// DataGrid RECYCLES row containers -- the Sales entry grade cell was intermittently rendering
    /// "DiamondDesktop.Data.Grade", clipped on screen to "DiamondD...", on one row while the row
    /// under it read "1BB".
    ///
    /// Chasing that timing window would fix one cell in one grid. Making the FALLBACK CORRECT fixes
    /// every place WPF reaches for it -- the entry grid, the Update modal, any future picker -- and
    /// cannot regress anything, because the type name was never a useful answer to "what is this
    /// grade called". ShortName is what every screen already shows.
    /// </summary>
    public override string ToString() => ShortName;
}

/// <summary>
/// Grade codes as the client's printed stock sheet writes them.
///
/// Only the grades whose mark is NOT their code need an entry. It lives here rather than on the
/// Stock report, which is where it started: the report drew them, the PDF reader matched on them,
/// and then every OTHER screen showed the display name instead. A vocabulary used in three places
/// and owned by one of them drifts.
/// </summary>
public static class GradeNames
{
    public static readonly Dictionary<string, string> Marks = new(StringComparer.Ordinal)
    {
        ["NO II"] = "II",          // FL and # (0057); "II Color" / "II Col" too (0063)
        ["COL"] = "Color",         // its own grade again since 0063 -- never part of II
        ["NO 1 BB"] = "1BB",
        ["EX 1"] = "EX1",
        ["NO 2"] = "2",
        ["NO DX"] = "DX1",
        ["NO 3"] = "3",
        ["NO 4"] = "4",
        ["NO 5"] = "5",
        ["NO 6"] = "6",
        ["NO 7"] = "7",
        ["TOP-COL"] = "TOP co",
        ["GH"] = "GH VS",
    };

    public static string Short(string? code) =>
        code is null or "" ? ""
        : Marks.TryGetValue(code, out string? mark) ? mark : code;

    /// <summary>
    /// A bucket named the way the desk names one: "DX1 × -6.5", never "NO DX × -6.5".
    ///
    /// The database STORES a code and the app SHOWS a mark -- that split is deliberate and is what
    /// keeps one grade under one row whatever a sheet spells it (0053). Every grid on every page
    /// goes through ShortName and prints the mark. Fourteen sentences did not: the import warning,
    /// the movement ledger, the reconciliation, the rejection list and the rest each built their
    /// own "{GradeCode} × {SizeCode}" out of the raw stored values.
    ///
    /// So a sheet spelling a grade "Dx1" was matched correctly to NO DX and then reported back as
    /// "NO DX", which reads as a DIFFERENT grade to anyone holding the sheet -- and the two figures
    /// on screen, the warning's and the Stock page's, appeared to be about different goods.
    ///
    /// One place, because the last two attempts at this were per-call-site and the next sentence
    /// somebody writes would have been the fifteenth.
    /// </summary>
    public static string Bucket(string? gradeCode, string? sizeCode) =>
        $"{Short(gradeCode)} × {SizeNames.Short(sizeCode)}";
}

/// <summary>
/// How many carats, and WHICH carats — because this app has three answers to "how much stock is
/// there?" and they are routinely different numbers for the same bucket.
///
/// THE THREE, and why they cannot be merged:
///
///   OnShelf       what the Stock page shows. Movements, less what a sales entry is holding.
///                 The answer to "what can I sell today?"
///
///   Deductible    what a REPLACEMENT import will find. The shelf, PLUS everything the previous
///                 import of the same sheet is holding — because replace_imported_sales deletes
///                 its own movements before it deducts anything, so those carats come back the
///                 moment the sheet is replaced. Larger than OnShelf on any bucket a previous
///                 import touched, and on one the client asked about it was 4.1100 against 0.0000.
///
///   Ledger        movements alone, ignoring reservations. What the stock REPORT prints, so that
///                 reserving a parcel never moves a printed document (0044).
///
/// THE RULE, and the reason it is a type rather than a note in a comment:
///
/// The client's question was "Stock shows 0.0000 ct, why does the popup say 4.1100?" Both figures
/// were right. Nothing on screen said they were answering different questions, because the sentence
/// that printed the second one used the word "holds" — which is what the Stock page means. One word
/// borrowed from the wrong scope, and two correct numbers became a contradiction.
///
/// A convention ("remember not to say 'holds' there") is the kind of rule the next sentence gets
/// written without; this codebase has proved that three times now. So each quantity carries its own
/// wording and cannot be printed with another's. Anything with carats to report says which kind it
/// is, and the phrasing follows from that.
/// </summary>
public enum StockScope
{
    /// The Stock page's figure: free to sell right now.
    OnShelf,

    /// What a replacement import will find: the shelf plus what the previous import is holding.
    Deductible,

    /// Movements alone, reservations ignored. The stock report's figure.
    Ledger,
}

/// <summary>Carats, said in the words of the scope they were measured in.</summary>
public static class Carats
{
    /// <summary>
    /// "4.1100 ct can be deducted", "0.0000 ct on the shelf", "12.5 ct in the ledger".
    ///
    /// Never "holds" for anything but OnShelf, and never a bare figure: a number with no scope on
    /// it is the bug this exists to stop.
    /// </summary>
    public static string Say(decimal ct, StockScope scope) => scope switch
    {
        StockScope.OnShelf => $"{ct:N4} ct on the shelf",
        StockScope.Deductible => $"{ct:N4} ct can be deducted",
        StockScope.Ledger => $"{ct:N4} ct in the ledger",
        _ => $"{ct:N4} ct",
    };

    /// <summary>
    /// The whole sentence for a bucket that cannot cover what is being asked of it.
    ///
    /// Shortfall first, because it is the only number the desk can act on — the two that make it up
    /// are there to be checked, not to be subtracted by the reader.
    /// </summary>
    public static string Short(string gradeCode, string sizeCode,
                              decimal wanted, decimal have, StockScope scope) =>
        $"{GradeNames.Bucket(gradeCode, sizeCode)} is short {wanted - have:N4} ct: "
        + $"the sheet sells {wanted:N4} ct, {Say(have, scope)}";
}

/// <summary>
/// Sieve sizes as the client's printed stock sheet writes them.
///
/// The catalogue stores a fifth of a carat as the NUMBER 0.2 and a quarter as 0.25, because that
/// is what the sales workbook wrote and what sieve_key resolves to. The office has never called
/// them that: the sheet prints "1/5" and "1/4", and so does every conversation about them.
///
/// This lived on the Stock report alone, which is how "the PDF has 1/4 and 1/5 but the app does
/// not" came to be true and not true at once -- the report drew them, and the Stock page, the
/// pickers and the size filter all showed 0.2 and 0.25 beside them. Same fix as
/// <see cref="GradeNames"/>, same reason: one vocabulary, and it is the paper's.
/// </summary>
public static class SizeNames
{
    public static readonly Dictionary<string, string> Marks = new(StringComparer.Ordinal)
    {
        ["0.2"] = "1/5",
        ["0.25"] = "1/4",
    };

    public static string Short(string? code) =>
        code is null or "" ? ""
        : Marks.TryGetValue(code, out string? mark) ? mark : code;
}

[Table("size_bucket")]
public class SizeBucket : BaseModel
{
    [PrimaryKey("size_id", false)] public long SizeId { get; set; }
    [Column("code")] public string Code { get; set; } = "";
    [Column("lower_mm")] public decimal? LowerMm { get; set; }
    [Column("upper_mm")] public decimal? UpperMm { get; set; }
    [Column("sort_order")] public int SortOrder { get; set; }

    /// <summary>
    /// False for a sieve the office has retired. It is NOT a delete: a size that ever held stock
    /// is part of what happened, and the movements, parcels and audit rows still point at it.
    /// Retired sizes keep resolving everywhere history is read, and reach no picker or import.
    /// </summary>
    [Column("active")] public bool Active { get; set; } = true;

    /// What the printed sheet calls this sieve -- "1/5" for the 0.2 the catalogue stores.
    public string ShortName => SizeNames.Short(Code);

    /// The sieve, for the same reason Grade overrides it: when WPF cannot read TextSearch.TextPath
    /// it prints ToString(), and a type name is never the right answer in a size cell.
    public override string ToString() => ShortName;
}

/// <summary>
/// Where a rejected parcel went, hanging off the REJECTION movement that took it out (0018).
///
/// This is the WHY behind a rejection, and it is the only place the app holds one. A rejection
/// removes carats from a bucket; the disposition says what became of them -- re-graded into another
/// grade, sent for repair, re-selected. Nothing puts them back: the paired CONVERT_IN the domain
/// model describes was deferred until the client settles the re-keying rule, so a disposition
/// records intent and no more.
///
/// Rows exist only for rejections recorded BY HAND. The sales importer writes none, because the
/// workbook keeps its destinations in cell comments the importer does not read -- so an imported
/// rejection has no why at all, and the rejection list says so rather than leaving a blank.
/// </summary>
[Table("rejection_disposition")]
public class RejectionDisposition : BaseModel
{
    [PrimaryKey("disposition_id", false)] public long DispositionId { get; set; }

    /// The REJECTION movement these carats came out on. ON DELETE CASCADE, so a reversed rejection
    /// takes its dispositions with it.
    [Column("movement_id")] public long MovementId { get; set; }

    /// The grade they went INTO, when they were re-graded. Null for an outcome that names no
    /// destination -- repair, or a note that simply describes what happened.
    [Column("to_grade_id")] public long? ToGradeId { get; set; }

    [Column("weight_ct")] public decimal WeightCt { get; set; }
    [Column("note")] public string? Note { get; set; }
}

/// Which sieve sizes a grade actually trades in. +14 uses +14/+18/+23, nobody else does.
[Table("grade_size")]
public class GradeSize : BaseModel
{
    [PrimaryKey("grade_id", false)] public long GradeId { get; set; }
    [PrimaryKey("size_id", false)] public long SizeId { get; set; }
}

[Table("buyer")]
public class Buyer : BaseModel
{
    [PrimaryKey("buyer_id", false)] public long BuyerId { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("default_terms_days")] public int DefaultTermsDays { get; set; }
    [Column("credit_limit")] public decimal? CreditLimit { get; set; }
    [Column("active")] public bool Active { get; set; } = true;
}

[Table("broker")]
public class Broker : BaseModel
{
    [PrimaryKey("broker_id", false)] public long BrokerId { get; set; }
    [Column("name")] public string Name { get; set; } = "";
    [Column("default_broker_pct")] public decimal DefaultBrokerPct { get; set; }
    [Column("active")] public bool Active { get; set; } = true;
}

[Table("currency")]
public class Currency : BaseModel
{
    [PrimaryKey("currency_id", false)] public long CurrencyId { get; set; }
    [Column("code")] public string Code { get; set; } = "";
    [Column("latest_rate_to_base")] public decimal LatestRateToBase { get; set; } = 1m;
}

[Table("price_list")]
public class PriceList : BaseModel
{
    [PrimaryKey("price_id", false)] public long PriceId { get; set; }
    [Column("grade_id")] public long GradeId { get; set; }
    [Column("size_id")] public long SizeId { get; set; }
    [Column("context")] public string Context { get; set; } = PriceContext.SALE;
    [Column("price_per_ct")] public decimal PricePerCt { get; set; }
    [Column("effective_from")] public DateOnly EffectiveFrom { get; set; }
    [Column("effective_to")] public DateOnly? EffectiveTo { get; set; }
}

[Table("sales_invoice")]
public class SalesInvoice : BaseModel
{
    [PrimaryKey("invoice_id", false)] public long InvoiceId { get; set; }
    // NULL until post_invoice() assigns it, and CHECK (status <> 'POSTED' or invoice_no is not null)
    // once it has. Never written by the client: a read-modify-write that started before someone else
    // posted would otherwise PATCH the number back to NULL and un-post the invoice.
    [Column("invoice_no", ignoreOnInsert: true, ignoreOnUpdate: true)] public string? InvoiceNo { get; set; }
    [Column("invoice_date")] public DateOnly InvoiceDate { get; set; }
    [Column("buyer_id")] public long? BuyerId { get; set; }
    [Column("broker_id")] public long? BrokerId { get; set; }
    // 0064: a name typed on this invoice only, used when buyer_id / broker_id is empty.
    [Column("buyer_text")] public string? BuyerText { get; set; }
    [Column("broker_text")] public string? BrokerText { get; set; }
    [Column("broker_pct")] public decimal BrokerPct { get; set; }
    [Column("terms_days")] public int TermsDays { get; set; }
    [Column("doc_type")] public string DocType { get; set; } = "BILL";
    [Column("currency_id")] public long CurrencyId { get; set; }
    // Set once, at insert. Only post_invoice()/cancel_invoice() may move it after that.
    [Column("status", ignoreOnUpdate: true)] public string Status { get; set; } = InvoiceStatus.DRAFT;
    [Column("created_by")] public Guid? CreatedBy { get; set; }
    [Column("updated_by")] public Guid? UpdatedBy { get; set; }
    [Column("client_ref")] public Guid? ClientRef { get; set; }
}

/// <summary>
/// The same table as <see cref="SalesInvoice"/>, but with invoice_no writable. Migration assigns
/// MIG- numbers itself (docs/08 §4) whereas live posting takes them from next_invoice_no(), so the
/// main model marks the column ignoreOnInsert. Loosening it there would let the live path send a
/// number it has no right to choose; a separate model keeps that door shut.
/// </summary>
[Table("sales_invoice")]
public class ImportedInvoice : BaseModel
{
    [PrimaryKey("invoice_id", false)] public long InvoiceId { get; set; }
    [Column("invoice_no")] public string? InvoiceNo { get; set; }
    [Column("invoice_date")] public DateOnly InvoiceDate { get; set; }
    [Column("buyer_id")] public long? BuyerId { get; set; }
    [Column("broker_id")] public long? BrokerId { get; set; }
    [Column("broker_pct")] public decimal BrokerPct { get; set; }
    [Column("terms_days")] public int TermsDays { get; set; }
    [Column("doc_type")] public string DocType { get; set; } = "BILL";
    [Column("currency_id")] public long CurrencyId { get; set; }
    [Column("status")] public string Status { get; set; } = InvoiceStatus.POSTED;
    [Column("created_by")] public Guid? CreatedBy { get; set; }
    [Column("updated_by")] public Guid? UpdatedBy { get; set; }
}

[Table("sales_line")]
public class SalesLine : BaseModel
{
    // rejection_ct is GENERATED. Mapping it here makes every insert fail. Read it from VSalesLine.
    [PrimaryKey("line_id", false)] public long LineId { get; set; }
    [Column("invoice_id")] public long InvoiceId { get; set; }
    [Column("grade_id")] public long GradeId { get; set; }
    [Column("size_id")] public long SizeId { get; set; }
    [Column("gross_weight_ct")] public decimal GrossWeightCt { get; set; }
    [Column("selection_ct")] public decimal SelectionCt { get; set; }
    [Column("price_per_ct")] public decimal PricePerCt { get; set; }
    [Column("ex_rate")] public decimal ExRate { get; set; } = 1m;
    [Column("less1_pct")] public decimal Less1Pct { get; set; }
    [Column("less2_pct")] public decimal Less2Pct { get; set; }
    [Column("remark")] public string? Remark { get; set; }
}

[Table("receipt")]
public class Receipt : BaseModel
{
    [PrimaryKey("receipt_id", false)] public long ReceiptId { get; set; }
    [Column("invoice_id")] public long InvoiceId { get; set; }
    [Column("receipt_date")] public DateOnly ReceiptDate { get; set; }
    // Cash actually received - an input, unlike the computed amounts on the invoice views.
    [Column("amount")] public decimal Amount { get; set; }
    [Column("method")] public string? Method { get; set; }
    [Column("reference")] public string? Reference { get; set; }
    [Column("created_by")] public Guid? CreatedBy { get; set; }
    [Column("client_ref")] public Guid? ClientRef { get; set; }
}

[Table("rough_intake")]
public class RoughIntake : BaseModel
{
    [PrimaryKey("intake_id", false)] public long IntakeId { get; set; }
    [Column("intake_date")] public DateOnly IntakeDate { get; set; }
    [Column("grade_id")] public long GradeId { get; set; }
    [Column("size_id")] public long SizeId { get; set; }
    [Column("weight_ct")] public decimal WeightCt { get; set; }
    [Column("price_per_ct")] public decimal PricePerCt { get; set; }
    [Column("created_by")] public Guid? CreatedBy { get; set; }
}

/// <summary>Append only: never UPDATE or DELETE. Corrections are offsetting ADJUST rows.</summary>
[Table("stock_movement")]
public class StockMovement : BaseModel
{
    [PrimaryKey("movement_id", false)] public long MovementId { get; set; }
    [Column("movement_date")] public DateOnly MovementDate { get; set; }
    [Column("grade_id")] public long GradeId { get; set; }
    [Column("size_id")] public long SizeId { get; set; }
    [Column("movement_type")] public string MovementType { get; set; } = "";
    // Negative only when MovementType == Movement.ADJUST.
    [Column("weight_ct")] public decimal WeightCt { get; set; }
    [Column("price_per_ct")] public decimal? PricePerCt { get; set; }
    [Column("ref_type")] public string? RefType { get; set; }
    [Column("ref_id")] public long? RefId { get; set; }
    [Column("counterparty_grade_id")] public long? CounterpartyGradeId { get; set; }
    // Mandatory when MovementType == Movement.ADJUST.
    [Column("reason")] public string? Reason { get; set; }
    [Column("created_by")] public Guid? CreatedBy { get; set; }
    [Column("client_ref")] public Guid? ClientRef { get; set; }
}

[Table("app_config")]
public class AppConfig : BaseModel
{
    [PrimaryKey("key", true)] public string Key { get; set; } = "";
    [Column("value")] public string? Value { get; set; }
    [Column("description")] public string? Description { get; set; }
}

/// <summary>Read only.</summary>
[Table("audit_log")]
public class AuditLog : BaseModel
{
    [Column("audit_id")] public long AuditId { get; set; }
    // Not TableName: that is BaseModel's own, and shadowing it makes an audit row read back as
    // "audit_log" through any BaseModel-typed reference. The column mapping is unaffected.
    [Column("table_name")] public string AuditedTable { get; set; } = "";
    [Column("record_id")] public long? RecordId { get; set; }
    [Column("action")] public string Action { get; set; } = "";
    [Column("changed_by")] public Guid? ChangedBy { get; set; }
    [Column("changed_at")] public DateTime ChangedAt { get; set; }
    [Column("old_values")] public Dictionary<string, object>? OldValues { get; set; }
    [Column("new_values")] public Dictionary<string, object>? NewValues { get; set; }
}

// Views. Read only - no PrimaryKey, never inserted or updated. Every computed number lives here.

[Table("v_sales_line")]
public class VSalesLine : BaseModel
{
    [Column("line_id")] public long LineId { get; set; }
    [Column("invoice_id")] public long InvoiceId { get; set; }
    [Column("invoice_no")] public string? InvoiceNo { get; set; }
    [Column("invoice_date")] public DateOnly InvoiceDate { get; set; }
    [Column("status")] public string Status { get; set; } = "";
    [Column("buyer_id")] public long? BuyerId { get; set; }
    [Column("created_by")] public Guid? CreatedBy { get; set; }
    [Column("grade_id")] public long GradeId { get; set; }
    [Column("grade_code")] public string GradeCode { get; set; } = "";
    [Column("size_id")] public long SizeId { get; set; }
    [Column("size_code")] public string SizeCode { get; set; } = "";
    [Column("gross_weight_ct")] public decimal GrossWeightCt { get; set; }
    [Column("selection_ct")] public decimal SelectionCt { get; set; }
    [Column("rejection_ct")] public decimal RejectionCt { get; set; }
    [Column("price_per_ct")] public decimal PricePerCt { get; set; }
    [Column("ex_rate")] public decimal ExRate { get; set; }
    [Column("less1_pct")] public decimal Less1Pct { get; set; }
    [Column("less2_pct")] public decimal Less2Pct { get; set; }
    [Column("broker_pct")] public decimal BrokerPct { get; set; }
    [Column("amount")] public decimal Amount { get; set; }
    [Column("amount_pre_broker")] public decimal AmountPreBroker { get; set; }
    [Column("remark")] public string? Remark { get; set; }
    [Column("updated_at")] public DateTime UpdatedAt { get; set; }

    /// The grade and sieve as the desk writes them, exactly as VStockPosition names them. The
    /// Invoices page's LINES grid has always bound to these two; without them here both bindings
    /// resolved to nothing, so every line on that panel drew with a blank grade and a blank size
    /// -- two lines that look identical, and neither of them looks like the row that was typed.
    public string GradeShort => GradeNames.Short(GradeCode);
    public string SizeShort => SizeNames.Short(SizeCode);
}

[Table("v_invoice")]
public class VInvoice : BaseModel
{
    [Column("invoice_id")] public long InvoiceId { get; set; }
    [Column("invoice_no")] public string? InvoiceNo { get; set; }
    [Column("invoice_date")] public DateOnly InvoiceDate { get; set; }
    [Column("buyer_id")] public long? BuyerId { get; set; }
    [Column("buyer_name")] public string BuyerName { get; set; } = "";
    [Column("credit_limit")] public decimal? CreditLimit { get; set; }
    [Column("broker_id")] public long? BrokerId { get; set; }
    [Column("broker_name")] public string? BrokerName { get; set; }
    [Column("broker_pct")] public decimal BrokerPct { get; set; }
    [Column("terms_days")] public int TermsDays { get; set; }
    [Column("doc_type")] public string DocType { get; set; } = "";
    [Column("status")] public string Status { get; set; } = "";
    [Column("created_by")] public Guid? CreatedBy { get; set; }
    [Column("salesperson")] public string? Salesperson { get; set; }
    [Column("amount_total")] public decimal AmountTotal { get; set; }
    [Column("carats_sold")] public decimal CaratsSold { get; set; }
    [Column("received")] public decimal Received { get; set; }
    [Column("outstanding")] public decimal Outstanding { get; set; }
    [Column("blended_rate")] public decimal? BlendedRate { get; set; }

    // 0019. Nullable on purpose: null is "no cost basis", which is not the same as a zero cost.
    // Migrated MIG- invoices write no stock movements, so they can never carry one.
    [Column("cost_total")] public decimal? CostTotal { get; set; }
    [Column("margin")] public decimal? Margin { get; set; }
    [Column("cost_coverage")] public decimal CostCoverage { get; set; }

    /// <summary>
    /// How many lines are on this invoice (0046).
    ///
    /// On the LIST, not only in the detail drawer. The drawer opens on selection and stands down
    /// entirely on a narrow window, so an invoice of two lines read exactly like an invoice of one
    /// unless somebody clicked it -- which is how "I confirmed two rows and the page shows one"
    /// kept being reported against an invoice that had both rows all along.
    /// </summary>
    [Column("line_count")] public int LineCount { get; set; }
    [Column("broker_payable")] public decimal BrokerPayable { get; set; }
    [Column("due_date")] public DateOnly DueDate { get; set; }
    [Column("is_overdue")] public bool IsOverdue { get; set; }
    [Column("days_overdue")] public int DaysOverdue { get; set; }
    [Column("created_at")] public DateTime CreatedAt { get; set; }
    [Column("updated_at")] public DateTime UpdatedAt { get; set; }
}

[Table("v_stock_position")]
public class VStockPosition : BaseModel
{
    [Column("grade_id")] public long GradeId { get; set; }
    [Column("grade_code")] public string GradeCode { get; set; } = "";
    [Column("grade_name")] public string? GradeName { get; set; }
    [Column("size_id")] public long SizeId { get; set; }
    [Column("size_code")] public string SizeCode { get; set; } = "";
    /// What is AVAILABLE: movements less the carats a sales entry has spoken for (0043).
    [Column("balance_ct")] public decimal BalanceCt { get; set; }

    /// What is HELD: the movement ledger alone. The Stock report prints this, so that a parcel
    /// being reserved never moves a ledger document (0044).
    [Column("ledger_ct")] public decimal LedgerCt { get; set; }

    /// The difference between the two, named -- so the gap is never a mystery on screen.
    [Column("reserved_ct")] public decimal ReservedCt { get; set; }
    [Column("avg_cost")] public decimal? AvgCost { get; set; }
    [Column("stock_value")] public decimal StockValue { get; set; }
    [Column("oldest_intake")] public DateOnly? OldestIntake { get; set; }
    [Column("age_days")] public int? AgeDays { get; set; }

    /// The grade as the printed sheet writes it, so the list, the filter above it and the paper on
    /// the desk all say the same word. The code is still what the row IS, and it is on the tooltip.
    public string GradeShort => GradeNames.Short(GradeCode);

    /// Likewise the sieve: "1/5", not the 0.2 the catalogue stores it under.
    public string SizeShort => SizeNames.Short(SizeCode);

    /// DISPLAY ONLY. Set on a row the Stock page draws for several real grades at once (FL, NO II
    /// and COL shown as "II"); null on every row that came from the database.
    [Newtonsoft.Json.JsonIgnore] public IReadOnlyList<VStockPosition>? Members { get; set; }
}

/// <summary>
/// One stock import, as 0027 groups them. BatchId is null for parcels imported before that
/// migration — they are one unlabelled group rather than being left out of the list.
/// </summary>
[Table("v_stock_import_batch")]
public class VStockImportBatch : BaseModel
{
    [Column("batch_id")] public Guid? BatchId { get; set; }
    [Column("source")] public string Source { get; set; } = "";
    [Column("as_at")] public DateOnly AsAt { get; set; }
    [Column("last_intake_id")] public long LastIntakeId { get; set; }
    [Column("parcels")] public int Parcels { get; set; }
    [Column("carats")] public decimal Carats { get; set; }
    [Column("value")] public decimal Value { get; set; }
}

[Table("v_stock_movement")]
public class VStockMovement : BaseModel
{
    [Column("movement_id")] public long MovementId { get; set; }
    [Column("movement_date")] public DateOnly MovementDate { get; set; }
    [Column("grade_code")] public string GradeCode { get; set; } = "";
    [Column("size_code")] public string SizeCode { get; set; } = "";
    [Column("movement_type")] public string MovementType { get; set; } = "";
    [Column("weight_ct")] public decimal WeightCt { get; set; }
    [Column("price_per_ct")] public decimal? PricePerCt { get; set; }
    [Column("ref_type")] public string? RefType { get; set; }
    [Column("ref_id")] public long? RefId { get; set; }
    /// Mandatory on ADJUST (migration 0009) and the only record of why a correction was made.
    /// It was collected and enforced at three layers, then never read back by anything.
    [Column("reason")] public string? Reason { get; set; }
    [Column("counterparty_grade_code")] public string? CounterpartyGradeCode { get; set; }
    [Column("created_at")] public DateTime CreatedAt { get; set; }
    [Column("updated_at")] public DateTime UpdatedAt { get; set; }
}

/// One line's held carats (0043). A memo's holds carry the memo's own client_ref.
[Table("stock_reservation")]
public class StockReservation : BaseModel
{
    [PrimaryKey("reservation_id", false)] public long ReservationId { get; set; }
    [Column("client_ref")] public Guid ClientRef { get; set; }
    [Column("grade_id")] public long GradeId { get; set; }
    [Column("size_id")] public long SizeId { get; set; }
    [Column("weight_ct")] public decimal WeightCt { get; set; }
}

[Table("v_receivables_ageing")]
public class VReceivablesAgeing : BaseModel
{
    [Column("invoice_id")] public long InvoiceId { get; set; }
    [Column("invoice_no")] public string? InvoiceNo { get; set; }
    [Column("buyer_id")] public long? BuyerId { get; set; }
    [Column("buyer_name")] public string BuyerName { get; set; } = "";
    [Column("outstanding")] public decimal Outstanding { get; set; }
    [Column("due_date")] public DateOnly DueDate { get; set; }
    [Column("days_overdue")] public int DaysOverdue { get; set; }
    [Column("is_overdue")] public bool IsOverdue { get; set; }
    [Column("age_bucket")] public string AgeBucket { get; set; } = "";
}

[Table("v_reconciliation")]
public class VReconciliation : BaseModel
{
    [Column("grade_code")] public string GradeCode { get; set; } = "";
    [Column("size_code")] public string SizeCode { get; set; } = "";
    [Column("moved_out_ct")] public decimal MovedOutCt { get; set; }
    [Column("sold_on_invoices_ct")] public decimal SoldOnInvoicesCt { get; set; }
    [Column("diff_ct")] public decimal DiffCt { get; set; }
    [Column("reconciles")] public bool Reconciles { get; set; }
}

/// The one shape that is neither a table nor a view: dashboard_summary() returns a row set, so it
/// arrives as plain JSON from Rpc rather than through a BaseModel. Rpc&lt;T&gt; hydrates through
/// JSON.NET, so these must be Newtonsoft attributes — System.Text.Json ones are invisible to it and
/// every field would silently read back as zero.
/// A date range with no invoices makes each sum() NULL, which is zero here, not a crash.
[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
public sealed class DashboardSummary
{
    [JsonProperty("sales_amount")]      public decimal SalesAmount { get; set; }
    [JsonProperty("carats_sold")]       public decimal CaratsSold { get; set; }
    [JsonProperty("blended_rate")]      public decimal BlendedRate { get; set; }
    [JsonProperty("invoice_count")]     public long InvoiceCount { get; set; }
    [JsonProperty("outstanding_total")] public decimal OutstandingTotal { get; set; }
    [JsonProperty("overdue_total")]     public decimal OverdueTotal { get; set; }
    [JsonProperty("overdue_count")]     public long OverdueCount { get; set; }
    [JsonProperty("stock_value")]       public decimal StockValue { get; set; }
    [JsonProperty("stock_carats")]      public decimal StockCarats { get; set; }
}

/// <summary>
/// public.margin_summary (0019). Both counts travel with the figures: a margin computed over 3 of
/// 1,438 invoices is not wrong, but shown without its denominator it reads as the whole book.
/// </summary>
public sealed class MarginSummary
{
    [JsonProperty("revenue_total")]   public decimal RevenueTotal { get; set; }
    [JsonProperty("cost_total")]      public decimal CostTotal { get; set; }
    [JsonProperty("margin_total")]    public decimal MarginTotal { get; set; }
    [JsonProperty("margin_pct")]      public decimal MarginPct { get; set; }
    [JsonProperty("invoices_costed")] public long InvoicesCosted { get; set; }
    [JsonProperty("invoices_total")]  public long InvoicesTotal { get; set; }
    /// Migrated MIG- invoices, which write no stock movements and so can never carry a cost (0024).
    [JsonProperty("invoices_uncostable")] public long InvoicesUncostable { get; set; }
}

// Check constraint values. Wrong case = rejected insert, so never hand-type these strings.

public static class Movement
{
    public const string INTAKE = "INTAKE";
    public const string CONVERT_IN = "CONVERT_IN";
    public const string CONVERT_OUT = "CONVERT_OUT";
    public const string REJECTION = "REJECTION";
    public const string SALE = "SALE";
    public const string ADJUST = "ADJUST";
}

public static class InvoiceStatus
{
    public const string DRAFT = "DRAFT";
    public const string POSTED = "POSTED";
    public const string CANCELLED = "CANCELLED";
}

public static class PriceContext
{
    public const string STOCK = "STOCK";
    public const string REJECTION = "REJECTION";
    public const string SALE = "SALE";
}

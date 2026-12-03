using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using DiamondDesktop.Data;

namespace DiamondDesktop;

/// <summary>
/// Memo entry (Dec 2026): goods handed to a client on memo.
///
/// THE CARATS ARE HELD, NOT SOLD. Next reserves each line through the same reserve_line the Sales
/// entry uses (0043), under the memo's own ClientRef, so the Stock page's Available figure falls by
/// exactly the memo's carats and the ledger is untouched. Deleting a line is release_line on the
/// same keys, so it gives back exactly what that line took, never more.
///
/// The memos themselves are kept on this machine, one file per workspace, as the Sales entry is
/// (EntryStore). No table, no migration.
/// ponytail: local file, so a memo is listed only on the PC that made it; a memo table if several desks need the same list.
/// </summary>
public sealed record MemoItem(
    Guid LineKey, long GradeId, long SizeId, string GradeCode, string SizeCode,
    string? GradeDescription, string? SizeDescription,
    decimal WeightCt, decimal PricePerCt, decimal ExRate, string? Remark)
{
    public decimal Amount => Math.Round(WeightCt * PricePerCt * (ExRate == 0 ? 1 : ExRate), 2);
}

/// What the printed memo says, as adjusted in the Print adjustment window (the Add memo layout).
/// Kept with the memo so a reprint comes out as it was last printed. Its lines are the paper's
/// only: changing them never touches the carats the memo holds.
public sealed record MemoPrint(
    DateTime Date, long BuyerId, string To, long? BrokerId, string Broker, List<MemoItem> Lines,
    string Pan = "", string Through = "", string OnBehalfOf = "", string By = "",
    List<MemoPrintRow>? Rows = null);

/// One printed row as set in the Print adjustment (Dec 2026): which lines it holds, and what was
/// typed on its row -- descriptions, carats, price/ct, ex rate and remark. Anything left empty prints
/// the lines' own, as before. Size and Grade are kept but no longer printed.
public sealed record MemoPrintRow(
    List<Guid> LineKeys, string? Size, string? SizeDescription, string? Grade, string? GradeDescription,
    decimal? WeightCt = null, decimal? PricePerCt = null, decimal? ExRate = null, string? Remark = null);

/// A group's row on the Memo entry page (Dec 2026): its lines added up, as printed if they have
/// been. Display only: the carats held are always the lines'.
public sealed record MemoHead(
    string? SizeDescription, string? GradeDescription,
    decimal WeightCt, decimal PricePerCt, decimal ExRate, string? Remark)
{
    public decimal Amount => Math.Round(WeightCt * PricePerCt * (ExRate == 0 ? 1 : ExRate), 2);
}

public sealed record MemoEntry(
    Guid ClientRef, int No, DateTime Date, long BuyerId, string BuyerName,
    long? BrokerId, string? BrokerName, List<MemoItem> Lines, MemoPrint? Adjusted = null)
{
    public string MemoNo => $"MEMO-{No:0000}";
}

public static class MemoStore
{
    private static string Path_ =>
        Environment.GetEnvironmentVariable("SOLITAIREDESK_MEMO") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                           "SolitaireDesk", $"memo-{Db.Active.Ref}.json");

    private sealed record File_(int LastNo, List<MemoEntry> Memos);

    private static File_ Read()
    {
        try
        {
            if (File.Exists(Path_) && JsonSerializer.Deserialize<File_>(File.ReadAllText(Path_)) is { } f)
                return f with { Memos = f.Memos ?? [] };
        }
        catch { /* a corrupt file is an empty list, not a crash */ }
        return new File_(0, []);
    }

    /// Thrown on failure: unlike a keystroke save, losing a memo record would strand its hold.
    private static void Write(File_ f)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path_)!);
        string temp = Path_ + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(f));
        File.Move(temp, Path_, overwrite: true);
    }

    public static List<MemoEntry> Load() => Read().Memos;

    public static int NextNo() => Read().LastNo + 1;

    /// Adds a new memo or replaces the one with the same ClientRef.
    public static void Save(MemoEntry memo)
    {
        var f = Read();
        int i = f.Memos.FindIndex(m => m.ClientRef == memo.ClientRef);
        if (i >= 0) f.Memos[i] = memo; else f.Memos.Add(memo);
        Write(f with { LastNo = Math.Max(f.LastNo, memo.No) });
    }

    /// A group's row: these lines as last printed (where they were), carats added up, the price
    /// they average at, and each distinct description and remark once.
    public static MemoHead GroupHead(MemoEntry m, IReadOnlyList<MemoItem> group)
    {
        var printed = (m.Adjusted?.Lines ?? []).GroupBy(l => l.LineKey).ToDictionary(g => g.Key, g => g.First());
        return Summarise(group.Select(l => printed.GetValueOrDefault(l.LineKey) ?? l).ToList());
    }

    public static MemoHead Summarise(IReadOnlyList<MemoItem> items)
    {
        static string? Join(IEnumerable<string?> parts, string by) =>
            string.Join(by, parts.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct()) is { Length: > 0 } s ? s : null;
        decimal ct = items.Sum(l => l.WeightCt);
        decimal gross = items.Sum(l => l.WeightCt * l.PricePerCt);
        decimal amount = items.Sum(l => l.Amount);
        var rates = items.Select(l => l.ExRate == 0 ? 1 : l.ExRate).Distinct().ToList();
        decimal ex = rates.Count == 1 ? rates[0] : gross == 0 ? 1 : Math.Round(amount / gross, 4);
        return new MemoHead(Join(items.Select(l => l.SizeDescription), ", "), Join(items.Select(l => l.GradeDescription), ", "),
                            ct, ct == 0 ? 0 : Math.Round(gross / ct, 2), ex, Join(items.Select(l => l.Remark), "; "));
    }

    /// Takes one line off its memo; the memo goes when its last line does.
    public static void RemoveLine(Guid clientRef, Guid lineKey)
    {
        var f = Read();
        int i = f.Memos.FindIndex(m => m.ClientRef == clientRef);
        if (i < 0) return;
        var left = f.Memos[i].Lines.Where(l => l.LineKey != lineKey).ToList();
        if (left.Count == 0) f.Memos.RemoveAt(i);
        else f.Memos[i] = f.Memos[i] with { Lines = left, Adjusted = null };
        Write(f);
    }

    /// The print as first offered: the memo itself, nothing adjusted yet.
    public static MemoPrint DefaultPrint(MemoEntry m) => new(
        m.Date, m.BuyerId, m.BuyerName, m.BrokerId, m.BrokerName ?? "", m.Lines);

    /// The printed Description cell: the grade's description, then the size's.
    public static string Description(MemoItem l) =>
        string.Join(" ", new[] { l.GradeDescription, l.SizeDescription }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

/// One row of the Add memo table. Grade and size pick from the same catalogue Add sale uses.
public sealed class MemoLine : Notifier
{
    /// The hold's key in stock_reservation. Kept through Edit memo, so a changed line corrects its
    /// own hold instead of taking a second one.
    public Guid LineKey { get; init; } = Guid.NewGuid();

    private Grade? _grade;
    private SizeBucket? _size;
    private string? _gradeDescription, _sizeDescription, _remark;
    private decimal _weightCt, _pricePerCt, _exRate = 1m;

    public Grade? Grade
    {
        get => _grade;
        set
        {
            if (value is null && _grade is not null) return;   // a picker search miss is not a clear
            Set(ref _grade, value);
            Raise(nameof(AllowedSizes));
            if (_size is not null && !AllowedSizes.Contains(_size)) { _size = null; Raise(nameof(Size)); }
        }
    }

    public IReadOnlyList<SizeBucket> AllowedSizes => Catalogue.SizesFor(_grade);

    public SizeBucket? Size
    {
        get => _size;
        set { if (value is null && _size is not null) return; Set(ref _size, value); }
    }

    public string? GradeDescription { get => _gradeDescription; set => Set(ref _gradeDescription, value); }
    public string? SizeDescription { get => _sizeDescription; set => Set(ref _sizeDescription, value); }
    public string? Remark { get => _remark; set => Set(ref _remark, value); }

    public decimal WeightCt { get => _weightCt; set { Set(ref _weightCt, value); Raise(nameof(Amount)); } }
    public decimal PricePerCt { get => _pricePerCt; set { Set(ref _pricePerCt, value); Raise(nameof(Amount)); } }
    public decimal ExRate { get => _exRate; set { Set(ref _exRate, value); Raise(nameof(Amount)); } }

    public decimal Amount => Math.Round(_weightCt * _pricePerCt * (_exRate == 0 ? 1 : _exRate), 2);

    /// A line, not a printed row's own row (MemoPrintGroup); the table's templates key off it.
    public bool IsHead => false;

    public bool IsBlank => _grade is null && _size is null && _weightCt == 0 && _pricePerCt == 0
                           && string.IsNullOrWhiteSpace(_remark);

    /// What still stops this line going on the memo, or null.
    public string? Issue =>
        _size is null ? "pick the size"
        : _grade is null ? "pick the grade"
        : _weightCt <= 0 ? "enter the carats"
        : _pricePerCt < 0 ? "price per carat cannot be negative"
        : _exRate < 0 ? "ex rate cannot be negative"
        : null;
}

/// <summary>
/// PRINT ADJUSTMENT (Dec 2026): one printed row -- the lines sharing a grade -- as a row
/// of its own with the expand icon; open, its lines follow it as entered. Everything on it can be
/// typed: the descriptions, carats, price/ct, ex rate and remark typed there print instead of the
/// lines' own. Its figures start as its lines' added up; a figure typed over stays as typed. Size,
/// Grade and Remark start empty.
/// </summary>
public sealed class MemoPrintGroup : Notifier
{
    public MemoPrintGroup(IEnumerable<MemoLine> lines) { foreach (var l in lines) Add(l); }

    public List<MemoLine> Lines { get; } = [];
    public bool IsHead => true;

    public void Add(MemoLine line) { Lines.Add(line); line.PropertyChanged += (_, _) => Refresh(); Refresh(); }
    public void Remove(MemoLine line) { Lines.Remove(line); Refresh(); }

    private void Refresh()
    {
        foreach (var n in new[] { nameof(WeightCt), nameof(PricePerCt), nameof(ExRate), nameof(Amount),
                                  nameof(SizeDescriptionHint), nameof(GradeDescriptionHint) })
            Raise(n);
    }

    private bool _open;
    private string? _size, _grade, _sizeDescription, _gradeDescription, _remark;
    private decimal? _weightCt, _pricePerCt, _exRate;
    public bool IsOpen { get => _open; set => Set(ref _open, value); }
    public string? SizeText { get => _size; set => Set(ref _size, value); }
    public string? GradeText { get => _grade; set => Set(ref _grade, value); }
    public string? SizeDescription { get => _sizeDescription; set => Set(ref _sizeDescription, value); }
    public string? GradeDescription { get => _gradeDescription; set => Set(ref _gradeDescription, value); }

    private static string Join(IEnumerable<string?> parts) =>
        string.Join(", ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct());
    public string SizeDescriptionHint => Join(Lines.Select(l => l.SizeDescription)) is { Length: > 0 } s ? s : "Add a description";
    public string GradeDescriptionHint => Join(Lines.Select(l => l.GradeDescription)) is { Length: > 0 } s ? s : "Add a description";

    // The figures: the lines' added up, until one is typed over (a value equal to the lines' own
    // is not kept as typed, so the row keeps following its lines).
    private decimal LinesCt => Lines.Sum(l => l.WeightCt);
    private decimal LinesPrice { get { decimal ct = LinesCt; return ct == 0 ? 0 : Math.Round(Lines.Sum(l => l.WeightCt * l.PricePerCt) / ct, 2); } }
    private decimal LinesExRate { get { var r = Lines.Select(l => l.ExRate).Distinct().ToList(); return r.Count == 1 ? r[0] : 1; } }

    public decimal WeightCt { get => _weightCt ?? LinesCt; set => Typed(ref _weightCt, value, LinesCt); }
    public decimal PricePerCt { get => _pricePerCt ?? LinesPrice; set => Typed(ref _pricePerCt, value, LinesPrice); }
    public decimal ExRate { get => _exRate ?? LinesExRate; set => Typed(ref _exRate, value, LinesExRate); }
    public decimal Amount => _weightCt is null && _pricePerCt is null && _exRate is null
        ? Lines.Sum(l => l.Amount)
        : Math.Round(WeightCt * PricePerCt * (ExRate == 0 ? 1 : ExRate), 2);
    public string? Remark { get => _remark; set => Set(ref _remark, value); }

    private void Typed(ref decimal? field, decimal value, decimal fromLines)
    {
        field = value == fromLines ? null : value;
        Refresh();
    }

    /// Loads what an earlier Print adjustment typed on this row.
    public void Restore(MemoPrintRow? set)
    {
        if (set is null) return;
        (_size, _sizeDescription, _grade, _gradeDescription, _remark) = (set.Size, set.SizeDescription, set.Grade, set.GradeDescription, set.Remark);
        (_weightCt, _pricePerCt, _exRate) = (set.WeightCt, set.PricePerCt, set.ExRate);
    }

    /// What this row prints as: its lines, and what was typed on it.
    public MemoPrintRow ToRow() => new(
        Lines.Where(l => !l.IsBlank).Select(l => l.LineKey).ToList(),
        Clean(_size), Clean(_sizeDescription), Clean(_grade), Clean(_gradeDescription),
        _weightCt, _pricePerCt, _exRate, Clean(_remark));

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>
/// One row on the Memo entry page (Dec 2026). Lines of one memo that share a grade are
/// one group row (Items, IsHead) with the expand icon; expanded, its lines follow it (IsChild). A
/// line that shares them with no other is a row of its own. Edit and Delete act on the row's Lines.
/// </summary>
public sealed class MemoRow
{
    public required MemoEntry Memo { get; init; }
    public MemoItem? Item { get; init; }
    public IReadOnlyList<MemoItem>? Items { get; init; }
    public VStockPosition? Bucket { get; init; }
    public MemoHead? Summary { get; init; }
    public bool IsOpen { get; init; }
    public bool IsChild { get; init; }
    public string GroupKey { get; init; } = "";

    public bool IsHead => Items is not null;
    /// What Edit and Delete act on.
    public IReadOnlyList<MemoItem> Lines => Items ?? [Item!];

    public string MemoNo => Memo.MemoNo;
    public DateTime Date => Memo.Date;
    public string BuyerName => Memo.BuyerName;
    public string BrokerName => Memo.BrokerName ?? "No broker";
    public string SizeShort => string.Join(", ", Lines.Select(l => SizeNames.Short(l.SizeCode)).Distinct());
    public string GradeShort => string.Join(", ", Lines.Select(l => GradeNames.Short(l.GradeCode)).Distinct());
    public decimal MemoCt => Item?.WeightCt ?? Summary!.WeightCt;
    public decimal PricePerCt => Item?.PricePerCt ?? Summary!.PricePerCt;
    public decimal ExRate => Item?.ExRate ?? Summary!.ExRate;
    public decimal Amount => Item?.Amount ?? Summary!.Amount;
    public string? Remark => Item is null ? Summary!.Remark : Item.Remark;

    /// What the carats on this line are worth at the bucket's average cost (the page's summary).
    public decimal StockValue => Item is null ? 0 : Math.Round(Item.WeightCt * (Bucket?.AvgCost ?? 0m), 2);
}

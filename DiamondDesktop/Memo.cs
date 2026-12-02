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
    string Pan = "", string Through = "", string OnBehalfOf = "", string By = "");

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

/// One row on the Memo entry page: a memo line beside its bucket's figures from the Stock page.
public sealed class MemoRow
{
    public required MemoEntry Memo { get; init; }
    public required MemoItem Item { get; init; }
    public VStockPosition? Bucket { get; init; }

    public string MemoNo => Memo.MemoNo;
    public DateTime Date => Memo.Date;
    public string BuyerName => Memo.BuyerName;
    public string GradeShort => GradeNames.Short(Item.GradeCode);
    public string GradeName => Item.GradeCode;
    public string? GradeDescription => Item.GradeDescription;
    public string SizeShort => SizeNames.Short(Item.SizeCode);
    public string SizeCode => Item.SizeCode;
    public string? SizeDescription => Item.SizeDescription;
    public decimal MemoCt => Item.WeightCt;
    public decimal PricePerCt => Item.PricePerCt;
    public decimal ExRate => Item.ExRate;
    public string BrokerName => Memo.BrokerName ?? "No broker";
    public decimal Amount => Item.Amount;
    public string? Remark => Item.Remark;

    // The Stock page's own figures for this bucket. BalanceCt drives the same STATUS badge.
    public decimal BalanceCt => Bucket?.BalanceCt ?? 0m;
    public decimal ReservedCt => Bucket?.ReservedCt ?? 0m;
    public decimal? AvgCost => Bucket?.AvgCost;
    /// What the carats on this memo are worth at the bucket's average cost.
    public decimal StockValue => Math.Round(Item.WeightCt * (Bucket?.AvgCost ?? 0m), 2);
}

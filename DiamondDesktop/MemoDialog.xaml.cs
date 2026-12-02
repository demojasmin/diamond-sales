using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DiamondDesktop.Data;

namespace DiamondDesktop;

/// <summary>
/// Add memo (Dec 2026): the Add sale window's layout for goods going out on memo. Next reserves
/// every line under a fresh ClientRef (reserve_line, 0043) so Stock shows the carats gone, writes
/// the memo to MemoStore, and turns this same window into its Print adjustment.
///
/// All or nothing: if any line is refused (not enough in that bucket), every hold this memo already
/// took is released and nothing is saved.
///
/// PRINT ADJUSTMENT is this window with Print instead of Next. What is changed there goes on the
/// paper only; the memo's held carats are never touched from it. Previous goes back to the memo's
/// lines, and Next from there corrects the holds and comes forward to the print again.
///
/// EDIT MEMO (the Edit icon) is this window too, with Save changes. Each line keeps its key, so
/// reserve_line corrects that line's hold; a line removed here is released, a line added is
/// reserved. If any of it is refused, every hold already changed is put back and nothing is saved.
/// </summary>
public enum MemoMode { Add, Edit, Print }

public partial class MemoDialog : Window
{
    private readonly ObservableCollection<MemoLine> _lines = [];
    private readonly List<PartyRef> _buyers, _brokers;
    private bool _busy;

    private MemoEntry? _adjusting;           // what the table shows: the memo, or the edited row
    private MemoEntry? _whole;               // the full memo it belongs to
    private MemoMode _mode;

    /// Add memo and Edit memo (Dec 2026): Next saves and leads to the print adjustment, Previous
    /// goes back from it. Only a print adjustment opened on its own has no Previous.
    private readonly bool _wizard;

    /// Edit memo: the rows on screen -- the one clicked, then whatever the edit left there. The
    /// print adjustment after Next shows these and no others, and Previous comes back to them.
    private IReadOnlyCollection<Guid>? _shown;

    /// The memo as saved here, if this window saved one (Add's Next, or Next / Save changes after an edit).
    public MemoEntry? Result { get; private set; }

    /// Print adjustment: what the last Print said (sent, or why not); null if nothing was printed.
    public string? Outcome { get; private set; }

    /// <param name="adjust">A saved memo: opens as its Print adjustment, or Edit memo.</param>
    /// <param name="onlyLine">Edit: the one row that was clicked (the memo's other rows stay as they are).</param>
    public MemoDialog(IEnumerable<PartyRef> buyers, IEnumerable<PartyRef> brokers,
                      MemoEntry? adjust = null, MemoMode mode = MemoMode.Print, Guid? onlyLine = null)
    {
        InitializeComponent();
        _buyers = buyers.ToList();
        _brokers = new[] { PartyRef.NoBroker }.Concat(brokers).ToList();
        BuyerBox.ItemsSource = _buyers;
        BrokerBox.ItemsSource = _brokers;
        _lines.CollectionChanged += Lines_Changed;
        LinesGrid.ItemsSource = _lines;

        _wizard = adjust is null || mode == MemoMode.Edit;
        _shown = mode == MemoMode.Edit && onlyLine is Guid clicked ? [clicked] : null;
        Enter(adjust is null ? MemoMode.Add : mode, adjust, _shown);
        Loaded += (_, _) => BuyerBox.Focus();
    }

    /// <summary>Shows one step: the fields, the table and the captions for Add, Edit or Print.</summary>
    private void Enter(MemoMode mode, MemoEntry? memo, IReadOnlyCollection<Guid>? only = null)
    {
        _mode = mode;
        _whole = memo;
        // EDIT ONE ROW (Dec 2026): the table shows the row that was clicked, not every line of
        // its memo. The other lines are put back exactly as they were when it is saved.
        _adjusting = memo is not null && only is not null
            ? memo with { Lines = memo.Lines.Where(l => only.Contains(l.LineKey)).ToList() }
            : memo;

        string no = memo is null ? "" : $" · {memo.MemoNo}";
        (Title, StepsText.Text, DetailsHeading.Text, FooterNote.Text, NextButton.Content) = mode switch
        {
            MemoMode.Add => ("Add memo",
                "1  Memo details  ›  2  Lines  ›  3  Next — the carats come off stock and the print adjustment opens.",
                "1 · MEMO DETAILS", "3 · Next holds these carats out of stock and opens the print adjustment.",
                (object)"Next"),
            MemoMode.Edit when _wizard => ($"Edit memo{no}",
                "Change the memo, then press Next. Its carats held in stock follow the new lines.",
                "1 · MEMO DETAILS", "Next updates the carats this memo holds out of stock and opens the print adjustment.",
                "Next"),
            MemoMode.Edit => ($"Edit memo{no}",
                "Change the memo, then press Save changes. Its carats held in stock follow the new lines.",
                "1 · MEMO DETAILS", "Save changes updates the carats this memo holds out of stock.",
                "Save changes"),
            _ => ($"Print adjustment{no}",
                "Check and adjust what the memo will say, then press Print." + (_wizard ? " Previous goes back to the memo." : ""),
                "1 · PRINT DETAILS", "Changes here are for the printed memo only. The carats held for this memo stay as they are.",
                "Print"),
        };
        DialogTitle.Text = Title;
        PreviousButton.Visibility = _wizard ? Visibility.Visible : Visibility.Collapsed;
        PreviousButton.IsEnabled = mode == MemoMode.Print;
        PrintFields.Visibility = mode == MemoMode.Print ? Visibility.Visible : Visibility.Collapsed;

        _lines.Clear();
        if (_adjusting is null)
        {
            MemoDate.SelectedDate = DateTime.Today;
            _lines.Add(new MemoLine());
        }
        else
        {
            // Edit works on the memo itself; Print on what was last printed, if anything was.
            var p = mode == MemoMode.Print ? _adjusting.Adjusted ?? MemoStore.DefaultPrint(_adjusting)
                                           : MemoStore.DefaultPrint(_adjusting);
            MemoDate.SelectedDate = p.Date;
            PanBox.Text = p.Pan; ThroughBox.Text = p.Through; BehalfBox.Text = p.OnBehalfOf; ByBox.Text = p.By;
            // A party since made inactive is still the one on the memo.
            var buyer = _buyers.FirstOrDefault(b => b.Id == p.BuyerId);
            if (buyer is null) _buyers.Add(buyer = new PartyRef(p.BuyerId, p.To));
            BuyerBox.SelectedItem = buyer;
            PartyRef? broker = null;
            if (p.BrokerId is long brokerId)
            {
                broker = _brokers.FirstOrDefault(b => b.Id == brokerId);
                if (broker is null) _brokers.Add(broker = new PartyRef(brokerId, p.Broker));
            }
            BrokerBox.SelectedItem = broker;
            foreach (var item in p.Lines) _lines.Add(FromItem(item));
            if (_lines.Count == 0) _lines.Add(new MemoLine());
        }
        Show(null);
        ShowReady();
    }

    private void Lines_Changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (MemoLine l in e.NewItems ?? Array.Empty<MemoLine>()) l.PropertyChanged += Line_Changed;
        ShowReady();
    }

    private void Line_Changed(object? sender, PropertyChangedEventArgs e) => ShowReady();
    private void Deal_Changed(object sender, SelectionChangedEventArgs e) { Show(null); ShowReady(); }

    private List<MemoLine> RealLines => _lines.Where(l => !l.IsBlank).ToList();

    private void ShowReady()
    {
        if (GuideText is null) return;
        var lines = RealLines;
        var ready = lines.Where(l => l.Issue is null).ToList();
        AddedText.Text = ready.Count == 0
            ? "No line ready yet"
            : $"{ready.Count} line(s) ready · {ready.Sum(l => l.WeightCt):N2} ct · {Money.Exact(ready.Sum(l => l.Amount))}";

        var unfinished = lines.FirstOrDefault(l => l.Issue is not null);
        string buyer = (BuyerBox.SelectedItem as PartyRef)?.Name ?? "";
        GuideText.Text =
            BuyerBox.SelectedItem is not PartyRef
                ? "Step 1 — choose the buyer (required). Broker is optional."
            : lines.Count == 0
                ? $"Step 2 — type the first parcel for {buyer}: size, grade, carats and price/ct. Add Line gives another row."
            : unfinished is not null
                ? $"Step 2 — line {_lines.IndexOf(unfinished) + 1}: {unfinished.Issue}."
            : _mode == MemoMode.Print
                ? $"Step 3 — press Print. {ready.Count} line(s) for {buyer} print as shown."
            : _mode == MemoMode.Edit
                ? $"Step 3 — press {NextButton.Content}. {ready.Count} line(s) for {buyer}; the carats held follow them."
            : $"Step 3 — press Next. {ready.Count} line(s) for {buyer} come off stock and the print adjustment opens.";
    }

    /// One click edits a text cell, as on Add sale.
    private void Cell_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGridCell { IsEditing: false, IsReadOnly: false } cell) return;
        if (cell.Column is not DataGridTextColumn) return;
        if (!cell.IsFocused) cell.Focus();
        LinesGrid.BeginEdit(e);
    }

    private void AddLine_Click(object sender, RoutedEventArgs e)
    {
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var line = new MemoLine();
        _lines.Add(line);
        LinesGrid.ScrollIntoView(line);
        LinesGrid.CurrentCell = new DataGridCellInfo(line, LinesGrid.Columns[0]);
        LinesGrid.Focus();
    }

    private void RemoveLine_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MemoLine line) return;
        LinesGrid.CancelEdit();
        _lines.Remove(line);
        if (_lines.Count == 0) _lines.Add(new MemoLine());
        ShowReady();
    }

    private string? Problem()
    {
        if (BuyerBox.SelectedItem is not PartyRef) { BuyerBox.Focus(); return "Pick a buyer. A memo has to say who the goods are going to."; }
        if (MemoDate.SelectedDate is null) { MemoDate.Focus(); return "Pick the memo date."; }
        var lines = RealLines;
        if (lines.Count == 0) return "Type at least one line in the table.";
        foreach (var l in lines)
            if (l.Issue is { } bad) return $"Line {_lines.IndexOf(l) + 1}: {bad}.";
        return null;
    }

    private void Show(string? problem)
    {
        ErrorText.Text = problem ?? "";
        ErrorBox.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// PREVIOUS, from the print adjustment: back to the memo as saved, to change its lines. The
    /// print adjustment's own edits are left behind -- the next Next starts the print from the memo.
    /// </summary>
    private void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _mode != MemoMode.Print || _whole is null) return;
        LinesGrid.CancelEdit();
        var saved = MemoStore.Load().FirstOrDefault(m => m.ClientRef == _whole.ClientRef) ?? _whole;
        Enter(MemoMode.Edit, saved, _shown);
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        LinesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);

        string? problem = Problem();
        Show(problem);
        if (problem is not null) return;

        var buyer = (PartyRef)BuyerBox.SelectedItem;
        var broker = BrokerBox.SelectedItem as PartyRef is { IsNoBroker: false } b ? b : null;
        var items = RealLines.Select(ToItem).ToList();

        if (_mode == MemoMode.Print) { Print(buyer, broker, items); return; }

        var memo = _mode == MemoMode.Edit
            ? _adjusting! with
            {
                Date = MemoDate.SelectedDate!.Value.Date, BuyerId = buyer.Id, BuyerName = buyer.Name,
                BrokerId = broker?.Id, BrokerName = broker?.Name, Lines = items,
                Adjusted = null,                    // the memo changed: the next print starts from it
            }
            : new MemoEntry(
                Guid.NewGuid(), MemoStore.NextNo(), MemoDate.SelectedDate!.Value.Date,
                buyer.Id, buyer.Name, broker?.Id, broker?.Name, items);

        _busy = true;
        object caption = NextButton.Content;
        NextButton.IsEnabled = CancelButton.IsEnabled = PreviousButton.IsEnabled = false;
        NextButton.Content = "Saving…";
        try
        {
            if (_mode == MemoMode.Edit)
            {
                var edited = memo;
                if (_shown is not null) _shown = edited.Lines.Select(l => l.LineKey).ToList();
                memo = Merge(_whole!, _adjusting!, edited);
                problem = await UpdateHoldsAsync(_adjusting!, edited, memo);
            }
            else problem = await HoldAsync(memo);
        }
        finally
        {
            _busy = false;
            NextButton.IsEnabled = CancelButton.IsEnabled = true;
            NextButton.Content = caption;
        }

        Show(problem);
        if (problem is not null) return;
        Result = memo;
        // Straight on to the print adjustment -- after an edit, of the edited rows only.
        if (_wizard) Enter(MemoMode.Print, memo, _shown);
        else DialogResult = true;
    }

    private void Print(PartyRef buyer, PartyRef? broker, List<MemoItem> items)
    {
        var print = new MemoPrint(MemoDate.SelectedDate!.Value.Date, buyer.Id, buyer.Name,
            broker?.Id, broker?.Name ?? "", items,
            PanBox.Text.Trim(), ThroughBox.Text.Trim(), BehalfBox.Text.Trim(), ByBox.Text.Trim());

        string? outcome = Reports.PrintMemo(print);
        if (outcome is null) return;                       // the print dialog was cancelled
        Outcome = outcome;
        if (!outcome.StartsWith("Sent", StringComparison.Ordinal)) { Show(outcome); return; }
        // Remembered with the memo, so a reprint comes out as this one did.
        try
        {
            var saved = MemoStore.Load().FirstOrDefault(m => m.ClientRef == _whole!.ClientRef) ?? _whole!;
            MemoStore.Save(saved with { Adjusted = print });
        }
        catch { /* the memo printed; only the remembered adjustment is lost */ }
        DialogResult = true;
    }

    private static MemoItem ToItem(MemoLine l) => new(
        l.LineKey, l.Grade!.GradeId, l.Size!.SizeId, l.Grade.Code, l.Size.Code,
        l.GradeDescription?.Trim(), l.SizeDescription?.Trim(),
        l.WeightCt, l.PricePerCt, l.ExRate == 0 ? 1 : l.ExRate, l.Remark?.Trim());

    /// A saved line back into the table: grade and size from the catalogue by id.
    private static MemoLine FromItem(MemoItem i)
    {
        var line = new MemoLine
        {
            LineKey = i.LineKey,
            Grade = Catalogue.Grades.FirstOrDefault(g => g.GradeId == i.GradeId),
            WeightCt = i.WeightCt, PricePerCt = i.PricePerCt, ExRate = i.ExRate, Remark = i.Remark,
        };
        line.Size = Catalogue.AllSizes.FirstOrDefault(z => z.SizeId == i.SizeId);
        line.GradeDescription = i.GradeDescription;
        line.SizeDescription = i.SizeDescription;
        return line;
    }

    /// Reserves every line, then records the memo. Any failure gives back what was already held.
    private static async Task<string?> HoldAsync(MemoEntry memo)
    {
        for (int i = 0; i < memo.Lines.Count; i++)
        {
            var l = memo.Lines[i];
            if (await Repo.ReserveLineAsync(memo.ClientRef, l.LineKey, l.GradeId, l.SizeId, l.WeightCt) is { } refused)
            {
                await Repo.ReleaseEntryAsync(memo.ClientRef);
                return $"Line {i + 1} ({GradeNames.Short(l.GradeCode)} × {SizeNames.Short(l.SizeCode)}): {refused} Nothing was taken from stock.";
            }
        }
        try { MemoStore.Save(memo); }
        catch (Exception ex)
        {
            await Repo.ReleaseEntryAsync(memo.ClientRef);
            return $"The memo could not be saved on this PC — {ex.Message}. Nothing was taken from stock.";
        }
        return null;
    }

    /// <summary>
    /// Edit memo: moves the holds from what the memo said to what it says now, line by line, then
    /// saves it. A refusal puts back every hold already changed, so stock is exactly as before.
    /// </summary>
    /// <summary>
    /// The full memo after editing some of its rows: the edited rows take the place of the ones
    /// they came from, every other row stays where and as it was, and the date, buyer and broker
    /// are the window's.
    /// </summary>
    public static MemoEntry Merge(MemoEntry whole, MemoEntry shown, MemoEntry edited)
    {
        var shownKeys = shown.Lines.Select(l => l.LineKey).ToHashSet();
        var lines = new List<MemoItem>();
        bool placed = false;
        foreach (var l in whole.Lines)
        {
            if (!shownKeys.Contains(l.LineKey)) { lines.Add(l); continue; }
            if (!placed) { lines.AddRange(edited.Lines); placed = true; }
        }
        if (!placed) lines.AddRange(edited.Lines);
        return edited with { Lines = lines };
    }

    /// <param name="toSave">The memo as recorded afterwards: <paramref name="after"/> plus any rows not shown.</param>
    private static async Task<string?> UpdateHoldsAsync(MemoEntry before, MemoEntry after, MemoEntry toSave)
    {
        var was = before.Lines.ToDictionary(l => l.LineKey);
        var done = new List<Guid>();

        async Task Undo()
        {
            foreach (var key in done)
                if (was.TryGetValue(key, out var old))
                    await Repo.ReserveLineAsync(before.ClientRef, key, old.GradeId, old.SizeId, old.WeightCt);
                else
                    await Repo.ReleaseLineAsync(before.ClientRef, key);
        }

        for (int i = 0; i < after.Lines.Count; i++)
        {
            var l = after.Lines[i];
            if (await Repo.ReserveLineAsync(after.ClientRef, l.LineKey, l.GradeId, l.SizeId, l.WeightCt) is { } refused)
            {
                await Undo();
                return $"Line {i + 1} ({GradeNames.Short(l.GradeCode)} × {SizeNames.Short(l.SizeCode)}): {refused} Nothing was changed.";
            }
            done.Add(l.LineKey);
        }
        foreach (var gone in before.Lines.Where(o => after.Lines.All(n => n.LineKey != o.LineKey)))
        {
            if (await Repo.ReleaseLineAsync(before.ClientRef, gone.LineKey) is { } refused)
            {
                await Undo();
                return $"{GradeNames.Short(gone.GradeCode)} × {SizeNames.Short(gone.SizeCode)} could not go back to stock: {refused} Nothing was changed.";
            }
        }
        try { MemoStore.Save(toSave); }
        catch (Exception ex)
        {
            await Undo();
            return $"The memo could not be saved on this PC — {ex.Message}. Nothing was changed.";
        }
        return null;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void MemoDate_Invalid(object? sender, DatePickerDateValidationErrorEventArgs e)
    {
        Show($"\"{e.Text}\" is not a date. Use dd-mm-yyyy, or pick it from the calendar.");
        e.ThrowException = false;
    }
}

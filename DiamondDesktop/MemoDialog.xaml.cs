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
    // Print adjustment (Dec 2026): the printed rows, and what the table shows (each row, then its
    // lines when it is open). _lines stays the one list of lines.
    private readonly List<MemoPrintGroup> _groups = [];
    private readonly ObservableCollection<object> _printRows = [];
    private readonly List<PartyRef> _buyers, _brokers;
    private bool _busy;
    private Dictionary<(long, long), VStockPosition>? _stock;
    private bool _stockShown;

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
    /// <param name="onlyLines">Edit: the row, or the grade/size group, that was clicked (the memo's
    /// other rows stay as they are).</param>
    public MemoDialog(IEnumerable<PartyRef> buyers, IEnumerable<PartyRef> brokers,
                      MemoEntry? adjust = null, MemoMode mode = MemoMode.Print,
                      IReadOnlyCollection<Guid>? onlyLines = null)
    {
        InitializeComponent();
        _buyers = buyers.ToList();
        _brokers = new[] { PartyRef.NoBroker }.Concat(brokers).ToList();
        BuyerBox.ItemsSource = _buyers;
        BrokerBox.ItemsSource = _brokers;
        _lines.CollectionChanged += Lines_Changed;
        LinesGrid.ItemsSource = _lines;

        _wizard = adjust is null || mode == MemoMode.Edit;
        _shown = mode == MemoMode.Edit && onlyLines is { Count: > 0 } ? onlyLines.ToList() : null;
        Enter(adjust is null ? MemoMode.Add : mode, adjust, _shown);
        Loaded += async (_, _) =>
        {
            BuyerBox.Focus();
            // For the same-grade-and-size check below. Without it nothing is checked before Next,
            // where reserve_line still refuses what stock cannot cover.
            try { _stock = (await Repo.StockAsync()).ToDictionary(s => (s.GradeId, s.SizeId)); }
            catch { _stock = null; }
        };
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
        (Title, StepsText.Text, DetailsHeading.Text, _, NextButton.Content) = mode switch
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
        // Size and Grade Description are typed in the print adjustment only (Dec 2026).
        foreach (var c in LinesGrid.Columns.Where(c => (c.Header as string)?.EndsWith("Description") == true))
            c.Visibility = mode == MemoMode.Print ? Visibility.Visible : Visibility.Collapsed;
        LinesGrid.Columns[0].Visibility = mode == MemoMode.Print ? Visibility.Visible : Visibility.Collapsed;   // expand
        // Read by the row and Remark styles: no hover colour, and no Remark on the lines (Dec 2026).
        LinesGrid.Tag = mode == MemoMode.Print ? "Print" : null;
        // No Add Line in the print adjustment (Dec 2026); its Action column is back, with Delete.
        AddLineButton.Visibility = mode == MemoMode.Print ? Visibility.Collapsed : Visibility.Visible;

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
            ThroughBox.Text = p.Through; BehalfBox.Text = p.OnBehalfOf; ByBox.Text = p.By;
            // A party since made inactive is still the one on the memo.
            // Id 0 is a name typed on this memo only (Dec 2026): matched by name, never by id.
            var buyer = _buyers.FirstOrDefault(b => b.Id == p.BuyerId && (p.BuyerId != 0 || b.Name == p.To));
            if (buyer is null) _buyers.Add(buyer = new PartyRef(p.BuyerId, p.To));
            BuyerBox.SelectedItem = buyer;
            PartyRef? broker = null;
            if (p.BrokerId is long brokerId)
            {
                broker = _brokers.FirstOrDefault(b => b.Id == brokerId && (brokerId != 0 || b.Name == p.Broker));
                if (broker is null) _brokers.Add(broker = new PartyRef(brokerId, p.Broker));
            }
            BrokerBox.SelectedItem = broker;
            foreach (var item in p.Lines) _lines.Add(FromItem(item));
            if (_lines.Count == 0) _lines.Add(new MemoLine());
            if (mode == MemoMode.Print) BuildGroups(p);
        }
        // Add / Edit memo: every line a row of its own (Dec 2026). Print: the grade rows.
        LinesGrid.ItemsSource = mode == MemoMode.Print ? _printRows : _lines;
        Show(null);
        ShowReady();
    }

    // ── PRINT ADJUSTMENT ROWS (Dec 2026) ──────────────────────────────────────────────────────

    /// The printed rows: as last set, else the lines grouped by grade.
    private void BuildGroups(MemoPrint p)
    {
        _groups.Clear();
        var byKey = _lines.GroupBy(l => l.LineKey).ToDictionary(g => g.Key, g => g.First());
        foreach (var (items, set) in Reports.MemoPrintGroups(p))
        {
            var lines = items.Select(i => byKey.GetValueOrDefault(i.LineKey)).OfType<MemoLine>().Distinct().ToList();
            if (lines.Count == 0) continue;
            var group = new MemoPrintGroup(lines) { IsOpen = true };    // all open (Dec 2026)
            group.Restore(set);
            _groups.Add(group);
        }
        foreach (var l in _lines.Where(l => !_groups.Any(g => g.Lines.Contains(l))))
            _groups.Add(new MemoPrintGroup([l]) { IsOpen = true });
        ShowGroups();
    }

    /// <summary>
    /// PRINT ADJUSTMENT (Dec 2026): a line whose grade was changed moves to the row of its new grade,
    /// or to a new row of its own when no row has that grade. The row it left goes if it is empty.
    /// </summary>
    private void Rehome(MemoLine line)
    {
        if (_mode != MemoMode.Print || line.Grade is null) return;
        var from = _groups.FirstOrDefault(g => g.Lines.Contains(line));
        bool SameGrade(MemoLine l) => l != line && l.Grade?.GradeId == line.Grade.GradeId;
        if (from is not null && from.Lines.Any(SameGrade)) return;               // already with its grade
        var to = _groups.FirstOrDefault(g => g != from && g.Lines.Any(SameGrade));
        if (to is null && from is not null && from.Lines.Count == 1) return;     // alone, and no grade to join

        int at = from is null ? _groups.Count : _groups.IndexOf(from) + 1;
        if (from is not null)
        {
            from.Remove(line);
            if (from.Lines.Count == 0) { _groups.Remove(from); at--; }
        }
        if (to is null) _groups.Insert(Math.Min(at, _groups.Count), to = new MemoPrintGroup([line]));
        else to.Add(line);
        to.IsOpen = true;
        ShowGroups();
    }

    private void ShowGroups()
    {
        _printRows.Clear();
        foreach (var g in _groups)
        {
            _printRows.Add(g);
            if (g.IsOpen) foreach (var l in g.Lines) _printRows.Add(l);
        }
    }

    // ── DRAG AND DROP (print adjustment, Dec 2026) ──────────────────────────────────────────
    // A line is dragged by its handle onto any row: it joins that printed row (or the row of the
    // line it is dropped on). Dropped below the rows, it becomes a printed row of its own. The row
    // it left goes if it is empty. Paper only, as everything here.
    //
    // The drag starts once the mouse has moved, not on the press, and the table listens on the
    // PREVIEW drag events: the description and remark boxes in a row take drops themselves and
    // refused a line dragged over them.

    private Point? _dragFrom;

    private void DragHandle_Down(object sender, MouseButtonEventArgs e)
    {
        if (_mode != MemoMode.Print || (sender as FrameworkElement)?.DataContext is not MemoLine) return;
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        _dragFrom = e.GetPosition(this);
        e.Handled = true;                                  // the table does not start a selection
    }

    private void DragHandle_Move(object sender, MouseEventArgs e)
    {
        if (_dragFrom is not { } from || e.LeftButton != MouseButtonState.Pressed) { _dragFrom = null; return; }
        var moved = e.GetPosition(this) - from;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragFrom = null;
        if ((sender as FrameworkElement)?.DataContext is not MemoLine line) return;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(typeof(MemoLine), line), DragDropEffects.Move);
    }

    private void Lines_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _mode == MemoMode.Print && e.Data.GetDataPresent(typeof(MemoLine)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Lines_Drop(object sender, DragEventArgs e)
    {
        if (_mode != MemoMode.Print || e.Data.GetData(typeof(MemoLine)) is not MemoLine line) return;
        object? item = null;
        for (var d = e.OriginalSource as DependencyObject; d is not null && item is null;
             d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is DataGridRow row) item = row.Item;
        var to = item as MemoPrintGroup ?? _groups.FirstOrDefault(g => item is MemoLine l && g.Lines.Contains(l));
        var from = _groups.FirstOrDefault(g => g.Lines.Contains(line));
        e.Handled = true;
        if (to is null)
        {
            // Below the rows: a printed row of its own (already alone: nothing to do).
            if (from is null || from.Lines.Count == 1) return;
            to = new MemoPrintGroup([]);
            _groups.Add(to);
        }
        if (to.Lines.Contains(line)) return;
        if (from is not null)
        {
            from.Remove(line);
            if (from.Lines.Count == 0) _groups.Remove(from);
        }
        to.Add(line);
        to.IsOpen = true;
        ShowGroups();
    }

    private void ToggleGroup_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MemoPrintGroup g) return;
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        g.IsOpen = !g.IsOpen;
        ShowGroups();
    }

    /// Enter adds a line, as on Add sale (Dec 2026). An open picker keeps its Enter, and a blank
    /// last line is used instead of adding another.
    private void Lines_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Return) || Keyboard.Modifiers != ModifierKeys.None) return;
        for (var d = e.OriginalSource as DependencyObject; d is not null;
             d = System.Windows.Media.VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
            if (d is ComboBox { IsDropDownOpen: true }) return;

        e.Handled = true;
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        CombineSame();
        if (_lines.LastOrDefault() is { IsBlank: true } blank)
        {
            LinesGrid.ScrollIntoView(blank);
            LinesGrid.CurrentCell = new DataGridCellInfo(blank, SizeColumn);
            LinesGrid.Focus();
            return;
        }
        AddLine_Click(sender, e);
    }

    private DataGridColumn SizeColumn => LinesGrid.Columns.First(c => (c.Header as string) == "Size");

    private void Lines_Changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (MemoLine l in e.NewItems ?? Array.Empty<MemoLine>()) l.PropertyChanged += Line_Changed;
        ShowReady();
    }

    private void Line_Changed(object? sender, PropertyChangedEventArgs e)
    {
        ShowReady();
        // Print adjustment: after the picker has finished, not inside its selection change.
        if (_mode == MemoMode.Print && e.PropertyName == nameof(MemoLine.Grade) && sender is MemoLine line)
            Dispatcher.BeginInvoke(() => Rehome(line), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// Add / Edit memo: a click anywhere combines lines of the same grade and size (Dec 2026) --
    /// only lines whose carats and price are typed, so a line still being filled in does not go.
    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_mode == MemoMode.Print) return;
        Dispatcher.BeginInvoke(() => CombineSame(), System.Windows.Threading.DispatcherPriority.Background);
    }
    private void Deal_Changed(object sender, SelectionChangedEventArgs e) { Show(null); ShowReady(); }

    private List<MemoLine> RealLines => _lines.Where(l => !l.IsBlank).ToList();

    private void ShowReady()
    {
        if (GuideText is null) return;
        var lines = RealLines;
        var ready = lines.Where(l => l.Issue is null).ToList();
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

    /// <summary>
    /// Add / Edit memo (Dec 2026): lines of the same grade and size are added into the first of
    /// them -- carats summed, price/ct the average that keeps the amount, remarks joined. Its hold
    /// goes with it (Edit releases a line no longer on the memo). Every other line is a row of its
    /// own. Runs on Enter, Add Line, Next and a click anywhere.
    ///
    /// Only lines whose carats AND price are typed are combined; one still empty stays a row of its
    /// own. And first, the stock: if that grade and size cannot cover the carats on all its lines,
    /// it says so and combines nothing for it.
    /// </summary>
    private void CombineSame()
    {
        if (_mode == MemoMode.Print) return;
        string? shortage = null;
        var buckets = _lines.Where(l => l.Grade is not null && l.Size is not null)
                            .GroupBy(l => (l.Grade!.GradeId, l.Size!.SizeId)).ToList();
        foreach (var bucket in buckets)
        {
            var lines = bucket.ToList();
            if (lines.Count < 2) continue;
            if (Shortage(bucket.Key, lines) is { } shortBy) { shortage ??= shortBy; continue; }
            var typed = lines.Where(l => l.WeightCt > 0 && l.PricePerCt > 0).ToList();
            foreach (var later in typed.Skip(1)) { Combine(typed[0], later); _lines.Remove(later); }
        }
        if (shortage is not null) { Show(shortage); _stockShown = true; }
        else if (_stockShown) { Show(null); _stockShown = false; }
    }

    /// What the grade and size cannot cover, or null: its available carats, plus what this memo
    /// already holds there (Edit), against the carats on these lines.
    private string? Shortage((long Grade, long Size) key, List<MemoLine> lines)
    {
        if (_stock is null) return null;
        decimal need = lines.Sum(l => l.WeightCt);
        decimal held = _mode == MemoMode.Edit && _adjusting is not null
            ? _adjusting.Lines.Where(l => l.GradeId == key.Grade && l.SizeId == key.Size).Sum(l => l.WeightCt)
            : 0m;
        decimal have = (_stock.TryGetValue(key, out var pos) ? pos.BalanceCt : 0m) + held;
        if (need <= have) return null;
        var l0 = lines[0];
        return $"{GradeNames.Short(l0.Grade!.Code)} × {SizeNames.Short(l0.Size!.Code)}: {need:N2} ct on {lines.Count} lines, "
             + $"but only {have:N2} ct is in stock. Lower the carats; these lines were not combined.";
    }

    public static void Combine(MemoLine into, MemoLine other)
    {
        decimal ct = into.WeightCt + other.WeightCt;
        if (ct != 0)
        {
            decimal exA = into.ExRate == 0 ? 1 : into.ExRate, exB = other.ExRate == 0 ? 1 : other.ExRate;
            if (exA == exB)
                into.PricePerCt = Math.Round((into.WeightCt * into.PricePerCt + other.WeightCt * other.PricePerCt) / ct, 4);
            else
            {
                into.PricePerCt = Math.Round((into.WeightCt * into.PricePerCt * exA + other.WeightCt * other.PricePerCt * exB) / ct, 4);
                into.ExRate = 1;
            }
        }
        into.WeightCt = ct;
        var remarks = new[] { into.Remark, other.Remark }.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r!.Trim()).Distinct();
        into.Remark = string.Join("; ", remarks) is { Length: > 0 } joined ? joined : null;
    }

    private void AddLine_Click(object sender, RoutedEventArgs e)
    {
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        CombineSame();
        var line = new MemoLine();
        _lines.Add(line);
        if (_mode == MemoMode.Print) { _groups.Add(new MemoPrintGroup([line]) { IsOpen = true }); ShowGroups(); }
        LinesGrid.ScrollIntoView(line);
        LinesGrid.CurrentCell = new DataGridCellInfo(line, SizeColumn);
        LinesGrid.Focus();
    }

    private void RemoveLine_Click(object sender, RoutedEventArgs e)
    {
        // Print adjustment: Delete on a printed row takes all its lines off the paper (the memo
        // and the carats it holds are not changed by anything done here).
        if ((sender as FrameworkElement)?.Tag is MemoPrintGroup group)
        {
            foreach (var l in group.Lines.ToList()) RemoveLine(l);
            return;
        }
        if ((sender as FrameworkElement)?.Tag is MemoLine line) RemoveLine(line);
    }

    private void RemoveLine(MemoLine line)
    {
        LinesGrid.CancelEdit();
        _lines.Remove(line);
        if (_mode == MemoMode.Print)
        {
            foreach (var g in _groups.Where(g => g.Lines.Contains(line)).ToList())
            {
                g.Remove(line);
                if (g.Lines.Count == 0) _groups.Remove(g);
            }
        }
        if (_lines.Count == 0)
        {
            var blank = new MemoLine();
            _lines.Add(blank);
            if (_mode == MemoMode.Print) _groups.Add(new MemoPrintGroup([blank]) { IsOpen = true });
        }
        if (_mode == MemoMode.Print) ShowGroups();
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
    private async void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _mode != MemoMode.Print || _whole is null) return;
        LinesGrid.CancelEdit();
        MemoEntry saved;
        try { saved = await MemoStore.FindAsync(_whole.ClientRef) ?? _whole; }
        catch { saved = _whole; }   // as last saved in this window
        Enter(MemoMode.Edit, saved, _shown);
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        LinesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        CombineSame();
        PickerSearch.Settle(BuyerBox, BrokerBox);   // a name typed and saved with Enter

        string? problem = Problem();
        Show(problem);
        if (problem is not null) return;

        var buyer = (PartyRef)BuyerBox.SelectedItem;
        var broker = BrokerBox.SelectedItem as PartyRef is { IsNoBroker: false } b ? b : null;
        var items = RealLines.Select(ToItem).ToList();

        if (_mode == MemoMode.Print)
        {
            // In the printed rows' order, each row with what was typed on it.
            var real = RealLines.ToHashSet();
            var printItems = _groups.SelectMany(g => g.Lines).Where(real.Contains).Distinct().Select(ToItem).ToList();
            await PrintAsync(buyer, broker, printItems, _groups.Select(g => g.ToRow()).Where(r => r.LineKeys.Count > 0).ToList());
            return;
        }

        var memo = _mode == MemoMode.Edit
            ? _adjusting! with
            {
                Date = MemoDate.SelectedDate!.Value.Date, BuyerId = buyer.Id, BuyerName = buyer.Name,
                BrokerId = broker?.Id, BrokerName = broker?.Name, Lines = items,
                Adjusted = null,                    // the memo changed: the next print starts from it
            }
            : new MemoEntry(
                Guid.NewGuid(), 0, MemoDate.SelectedDate!.Value.Date,   // 0: the database gives the number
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
            else (problem, memo) = await HoldAsync(memo);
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

    private async Task PrintAsync(PartyRef buyer, PartyRef? broker, List<MemoItem> items, List<MemoPrintRow> rows)
    {
        var print = new MemoPrint(MemoDate.SelectedDate!.Value.Date, buyer.Id, buyer.Name,
            broker?.Id, broker?.Name ?? "", items,
            "", ThroughBox.Text.Trim(), BehalfBox.Text.Trim(), ByBox.Text.Trim(), rows);

        string? outcome = Reports.PrintMemo(print);
        if (outcome is null) return;                       // the print dialog was cancelled
        Outcome = outcome;
        if (!outcome.StartsWith("Sent", StringComparison.Ordinal)) { Show(outcome); return; }
        // Remembered with the memo, so a reprint comes out as this one did.
        try
        {
            var saved = await MemoStore.FindAsync(_whole!.ClientRef) ?? _whole!;
            // A group's row on the page now reads what was printed.
            await MemoStore.SaveAsync(saved with { Adjusted = print });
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
    /// Returns the memo as recorded: a new one gets its number from the database.
    private static async Task<(string? Problem, MemoEntry Memo)> HoldAsync(MemoEntry memo)
    {
        for (int i = 0; i < memo.Lines.Count; i++)
        {
            var l = memo.Lines[i];
            if (await Repo.ReserveLineAsync(memo.ClientRef, l.LineKey, l.GradeId, l.SizeId, l.WeightCt) is { } refused)
            {
                await Repo.ReleaseEntryAsync(memo.ClientRef);
                return ($"Line {i + 1} ({GradeNames.Short(l.GradeCode)} × {SizeNames.Short(l.SizeCode)}): {refused} Nothing was taken from stock.", memo);
            }
        }
        try { return (null, await MemoStore.SaveAsync(memo)); }
        catch (Exception ex)
        {
            await Repo.ReleaseEntryAsync(memo.ClientRef);
            return ($"The memo could not be saved — {ex.Message}. Nothing was taken from stock.", memo);
        }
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
            // Last change first, so each one finds the carats the next had taken.
            foreach (var key in Enumerable.Reverse(done))
                if (was.TryGetValue(key, out var old))
                    await Repo.ReserveLineAsync(before.ClientRef, key, old.GradeId, old.SizeId, old.WeightCt);
                else
                    await Repo.ReleaseLineAsync(before.ClientRef, key);
        }

        // Deleted on another PC since it was opened: its carats are back in stock and must stay there.
        try
        {
            if (await MemoStore.FindAsync(before.ClientRef) is not { IsDeleted: false })
                return "This memo has been deleted since it was opened, so it was not changed. Close this window and press Refresh.";
        }
        catch (Exception ex) { return $"The memo could not be read — {ex.Message}. Nothing was changed."; }

        // Removed lines first, then the rest in HoldOrder: carats given back are free to be taken.
        foreach (var gone in before.Lines.Where(o => after.Lines.All(n => n.LineKey != o.LineKey)))
        {
            if (await Repo.ReleaseLineAsync(before.ClientRef, gone.LineKey) is { } refused)
            {
                await Undo();
                return $"{GradeNames.Short(gone.GradeCode)} × {SizeNames.Short(gone.SizeCode)} could not go back to stock: {refused} Nothing was changed.";
            }
            done.Add(gone.LineKey);
        }
        foreach (var l in MemoStore.HoldOrder(before.Lines, after.Lines))
        {
            if (await Repo.ReserveLineAsync(after.ClientRef, l.LineKey, l.GradeId, l.SizeId, l.WeightCt) is { } refused)
            {
                await Undo();
                return $"Line {after.Lines.IndexOf(l) + 1} ({GradeNames.Short(l.GradeCode)} × {SizeNames.Short(l.SizeCode)}): {refused} Nothing was changed.";
            }
            done.Add(l.LineKey);
        }
        try { await MemoStore.SaveAsync(toSave); }
        catch (Exception ex)
        {
            await Undo();
            return $"The memo could not be saved — {ex.Message}. Nothing was changed.";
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

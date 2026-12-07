using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DiamondDesktop;

/// <summary>
/// Add sale: one deal (date, buyer, broker, broker %, terms, type) and a table of lines typed
/// directly in it, laid out like the Invoice lines table. Add to invoice hands every filled-in line,
/// carrying exactly this deal, to <c>addLine</c>, which puts it on the entry. Lines already on the
/// entry are never touched.
///
/// The table runs on its own scratch InvoiceEntry, so Rejection and Amount are worked out by the same
/// Recalculate the main table uses. Nothing here holds stock: a line holds its carats once it is on
/// the entry, exactly as one typed there does.
///
/// Same rules as the Deal Details drawer and the grid: a buyer is required, terms 0-365, broker %
/// 0-100, and a line needs a size, a grade, a weight, and a selection no bigger than the weight.
/// </summary>
public partial class AddSaleDialog : Window
{
    private readonly SaleLine _deal = new();
    private readonly InvoiceEntry _draft = new();
    private readonly Action<SaleLine> _addLine;
    private readonly Func<SaleLine, IReadOnlyList<SaleLine>, Task<string?>>? _saveDraft;
    private readonly Dictionary<SaleLine, SaleLine> _sourceOf = [];   // Edit: row here -> line on the entry
    private readonly bool _editing;
    private readonly string _primaryText = "Save";
    private int _added;

    public int Added => _added;
    public string BuyerName => _deal.DealBuyerName;

    /// Save as Draft went through: the sale is a draft memo now, not lines on the entry.
    public bool SavedAsDraft { get; private set; }

    /// Edit sale, on Save: each row with the entry line it came from (null for a row added here).
    /// Entry lines of the deal that are not in it were removed in the window.
    public IReadOnlyList<(SaleLine Line, SaleLine? Source)>? EditResult { get; private set; }

    /// <param name="saveDraft">Save as Draft: the deal and its lines; returns why it failed, or null.</param>
    /// <param name="editing">Edit sale (Nov 2026): the deal's lines on the entry, shown pre-filled.</param>
    public AddSaleDialog(InvoiceEntry entry, Action<SaleLine> addLine,
                         Func<SaleLine, IReadOnlyList<SaleLine>, Task<string?>>? saveDraft = null,
                         IReadOnlyList<SaleLine>? editing = null,
                         string? title = null, string? primaryText = null)
    {
        InitializeComponent();
        _addLine = addLine;
        _saveDraft = saveDraft;
        _editing = editing is { Count: > 0 };
        DraftButton.Visibility = saveDraft is null ? Visibility.Collapsed : Visibility.Visible;
        // TODAY, not the entry's date. The entry's date is whatever a restored or reopened entry was
        // typed on (03-09-2026 on Demo), so a new sale opened silently back-dated. A different
        // date is still one click away in the box.
        _deal.SetInvoiceDate(DateTime.Today);
        if (_editing) _deal.TakeDealFrom(editing![0]);
        DealFields.DataContext = _deal;

        // Filled from code, as every picker in this app is: PickerSearch wraps a local ItemsSource.
        // WithTyped: a name typed on this sale (Dec 2026) is on this dialog's own list, not the entry's.
        BuyerBox.ItemsSource = PickerSearch.WithTyped(entry.Buyers, _deal.DealBuyer);
        BrokerBox.ItemsSource = PickerSearch.WithTyped(new[] { PartyRef.NoBroker }.Concat(entry.Brokers).ToList(), _deal.DealBroker);
        TypeBox.ItemsSource = entry.DocTypes;

        // Edit sale: the deal's lines, as copies, so Cancel leaves the entry exactly as it was.
        if (_editing)
        {
            Title = title ?? "Edit sale";
            DialogTitle.Text = Title;
            _primaryText = primaryText ?? "Save";
            _draft.Lines.Clear();
            foreach (var source in editing!)
            {
                var copy = new SaleLine();
                MainWindow.ApplyFigures(source, copy);
                _draft.Lines.Add(copy);
                _sourceOf[copy] = source;
            }
        }

        // The scratch entry opens with one row to type into, like the Sales entry screen.
        foreach (var line in _draft.Lines) line.TakeDealFrom(_deal);
        _draft.Recalculate();
        LinesGrid.ItemsSource = _draft.Lines;
        _draft.PropertyChanged += (_, _) => ShowReady();

        // Every line carries the deal, so a change to it goes onto every row -- and the broker %
        // is part of each line's amount.
        _deal.PropertyChanged += Deal_Changed;

        BuildTotalsRow(_editing ? SharedRemark(editing!) : null);
        ShowReady();
        Loaded += (_, _) => BuyerBox.Focus();
    }

    // ── TOTAL ROW (Dec 2026) ─────────────────────────────────────────────────────────────────
    // Under the table, one cell per column, each as wide as the column above it. Remark is one box
    // for the whole sale: typed into, it goes onto every line; left alone, each line keeps its own.

    private readonly List<(DataGridColumn[] Columns, FrameworkElement Cell)> _totalCells = [];
    private TextBlock _totWeight = null!, _totSel = null!, _totRate = null!, _totAmount = null!;
    private TextBox _remarkBox = null!;
    private bool _remarkTouched;

    /// The remark every line already shares (Edit sale), else nothing.
    private static string? SharedRemark(IReadOnlyList<SaleLine> lines)
    {
        var remarks = lines.Select(l => l.Remark ?? "").Distinct().ToList();
        return remarks.Count == 1 && remarks[0] != "" ? remarks[0] : null;
    }

    private DataGridColumn Column(string header) =>
        LinesGrid.Columns.First(c => (c.Header as string) == header);

    private void BuildTotalsRow(string? remark)
    {
        TextBlock Figure(bool accent = false)
        {
            var t = new TextBlock { Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
                                    FontWeight = FontWeights.SemiBold };
            t.SetResourceReference(StyleProperty, "Num");
            if (accent) t.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            return t;
        }
        void Add(FrameworkElement cell, params string[] headers) =>
            _totalCells.Add((headers.Select(Column).ToArray(), cell));

        Add(new TextBlock { Text = "TOTAL", FontWeight = FontWeights.SemiBold, FontSize = 11.5,
                            Margin = new Thickness(10, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center }, "Sr. No.");
        Add(new Border(), "Size", "Grade");
        Add(_totWeight = Figure(), "Weight ct");
        Add(_totSel = Figure(), "Selection");
        Add(new Border(), "Rejection");                 // no Rejection total (Dec 2026)
        _totRate = Figure();
        _totRate.ToolTip = "Average price per carat: total Amount / total Selection";
        Add(_totRate, "Price/ct");

        Add(new Border(), "Ex Rate", "Less 1", "Less 2");
        Add(_totAmount = Figure(accent: true), "Amount");

        // Remark, under the Action column (Dec 2026), starting where its heading and icon start.
        _remarkBox = new TextBox { Text = remark ?? "", MinHeight = 28, Margin = new Thickness(0, 6, 0, 6),
                                   VerticalContentAlignment = VerticalAlignment.Center,
                                   TextWrapping = TextWrapping.Wrap, AcceptsReturn = false,
                                   ToolTip = "One remark for this sale: it goes onto every line" };
        _remarkBox.SetResourceReference(StyleProperty, "CellTextBox");
        System.Windows.Automation.AutomationProperties.SetName(_remarkBox, "Remark for this sale");
        _remarkBox.TextChanged += (_, _) => _remarkTouched = true;
        var hint = new TextBlock { Text = "Add a remark", IsHitTestVisible = false, Margin = new Thickness(13, 0, 0, 0),
                                   VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        hint.Visibility = _remarkBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _remarkBox.TextChanged += (_, _) =>
            hint.Visibility = _remarkBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var remarkCell = new Grid { Margin = new Thickness(10, 0, 10, 0) };
        remarkCell.Children.Add(_remarkBox);
        remarkCell.Children.Add(hint);
        Add(remarkCell, "Action");

        foreach (var (_, cell) in _totalCells) TotalsRow.Children.Add(cell);

        // Follow the columns' widths, and the table when it scrolls sideways.
        LinesGrid.LayoutUpdated += (_, _) =>
        {
            foreach (var (columns, cell) in _totalCells)
            {
                // Width is inside the margin, so the margin comes off the column's width; otherwise
                // every cell ran a margin wider than its column and the totals drifted right.
                double w = Math.Max(0, columns.Sum(c => c.ActualWidth) - cell.Margin.Left - cell.Margin.Right);
                if (Math.Abs(cell.Width - w) > 0.5 || double.IsNaN(cell.Width)) cell.Width = w;
            }
        };
        LinesGrid.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource is ScrollViewer { TemplatedParent: DataGrid } && e.HorizontalChange != 0)
                TotalsScroll.ScrollToHorizontalOffset(e.HorizontalOffset);
        }));
    }

    private void ShowTotals()
    {
        var lines = _draft.RealLines;
        decimal sel = lines.Sum(l => l.SelectionCt), amount = DiamondCalc.Calc.InvoiceTotal(lines.Select(l => l.Amount));
        _totWeight.Text = lines.Sum(l => l.GrossWeightCt).ToString("N2");
        _totSel.Text = sel.ToString("N2");
        _totRate.Text = DiamondCalc.Calc.BlendedRate(amount, sel).ToString("N2");
        _totAmount.Text = amount.ToString("N2");
        for (int i = 0; i < _draft.Lines.Count; i++) _draft.Lines[i].SrNo = i + 1;
    }

    private void Deal_Changed(object? sender, PropertyChangedEventArgs e)
    {
        foreach (var line in _draft.Lines) line.TakeDealFrom(_deal);
        _draft.Recalculate();
        ShowReady();                          // the guide line moves on once a buyer is picked
    }

    /// <summary>
    /// The footer, the button and the guide line, from what is typed. Display only: Save_Click still
    /// runs Problem() and refuses on its own, exactly as before.
    /// </summary>
    private void ShowReady()
    {
        if (_totWeight is not null) ShowTotals();
        var lines = _draft.RealLines;
        var ready = lines.Where(l => LineIssue(l) is null).ToList();

        SaveButton.Content = _editing ? _primaryText
            : ready.Count > 0 && ready.Count == lines.Count
            ? (ready.Count == 1 ? "Add 1 line to invoice" : $"Add {ready.Count} lines to invoice")
            : "Add to invoice";

        var unfinished = lines.FirstOrDefault(l => LineIssue(l) is not null);
        GuideText.Text =
            _deal.DealBuyer is null
                ? "Step 1 — choose the buyer (required). Broker, broker %, terms and type are optional; the due date follows from the terms."
            : lines.Count == 0
                ? $"Step 2 — type the first parcel for {_deal.DealBuyerName}: size, grade, weight, selection and price/ct. Add Line gives another row."
            : unfinished is not null
                ? $"Step 2 — line {_draft.Lines.IndexOf(unfinished) + 1}: {LineIssue(unfinished)}."
            : _editing
                ? $"Step 3 — press {_primaryText}. {ready.Count} line(s) for {_deal.DealBuyerName}."
            : $"Step 3 — press Add to invoice. {ready.Count} line(s) for {_deal.DealBuyerName} will appear on the Sales entry, ready to confirm.";
    }

    /// What still stops one line being added, or null. The same rules Problem() applies on Save.
    private static string? LineIssue(SaleLine l) =>
        l.Size is null ? "pick the size"
        : l.Grade is null ? "pick the grade"
        : l.GrossWeightCt <= 0 ? "enter the weight"
        : l.SelectionCt < 0 || l.SelectionCt > l.GrossWeightCt ? "selection must be between 0 and the weight"
        : l.PricePerCt < 0 ? "price per carat cannot be negative"
        : null;

    /// The buyer's usual terms and the broker's usual percentage, when nothing is typed yet -- the
    /// same defaults the entry's own deal applies.
    private void Buyer_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (BuyerBox.SelectedItem is PartyRef { DefaultTermsDays: { } terms } && _deal.DealTermsDays == 0)
            _deal.DealTermsDays = terms;
    }

    private void Broker_Changed(object sender, SelectionChangedEventArgs e)
    {
        // "No broker": no broker's cut either.
        if (BrokerBox.SelectedItem is PartyRef { IsNoBroker: true }) { _deal.DealBrokerPct = 0; return; }
        if (BrokerBox.SelectedItem is PartyRef { DefaultBrokerPct: { } pct } && _deal.DealBrokerPct == 0)
            _deal.DealBrokerPct = pct;
    }

    /// One click edits a text cell, as on the Sales entry table.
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
        var line = new SaleLine();
        _draft.Lines.Add(line);
        line.TakeDealFrom(_deal);            // joining the entry stamps its date; the deal goes back on
        LinesGrid.ScrollIntoView(line);
        LinesGrid.CurrentCell = new DataGridCellInfo(line, Column("Size"));
        LinesGrid.Focus();
        ShowReady();
    }

    /// Enter in the lines table adds a new line (Dec 2026), as Add Line does. An open size or grade
    /// list keeps its own Enter (it picks the item), and a blank last line is reused, not doubled.
    private void Lines_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Return) || Keyboard.Modifiers != ModifierKeys.None) return;
        for (var d = e.OriginalSource as DependencyObject; d is not null;
             d = System.Windows.Media.VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
            if (d is ComboBox { IsDropDownOpen: true }) return;

        e.Handled = true;
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_draft.Lines.LastOrDefault() is { IsBlank: true } blank)
        {
            LinesGrid.ScrollIntoView(blank);
            LinesGrid.CurrentCell = new DataGridCellInfo(blank, Column("Size"));
            LinesGrid.Focus();
            return;
        }
        AddLine_Click(sender, e);
    }

    private void RemoveLine_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SaleLine line) return;
        LinesGrid.CancelEdit();
        _draft.Lines.Remove(line);
        if (_draft.Lines.Count == 0) AddLine_Click(sender, e);
        ShowReady();
    }

    private string? Problem()
    {
        if (_deal.DealBuyer is null) { BuyerBox.Focus(); return "Pick a buyer. Every line has to say who it is sold to."; }
        if (_deal.DealTermsDays is < 0 or > 365) { TermsBox.Focus(); return "Terms must be between 0 and 365 days."; }
        if (_deal.DealBrokerPct is < 0 or > 100) { PctBox.Focus(); return "Broker % must be between 0 and 100."; }

        var lines = _draft.RealLines;
        if (lines.Count == 0) return "Type at least one line in the table.";

        foreach (var l in lines)
        {
            int n = _draft.Lines.IndexOf(l) + 1;
            if (LineIssue(l) is { } bad) return $"Line {n}: {bad}.";
        }
        return null;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_added > 0) return;
        PickerSearch.Settle(BuyerBox, BrokerBox);   // a name typed and saved with Enter               // already added: a second press must not add them twice
        LinesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);

        string? problem = Problem();
        ErrorText.Text = problem ?? "";
        ErrorBox.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        if (problem is not null) return;

        if (_editing)
        {
            EditResult = Fresh().Select(p => (p.Line, _sourceOf.GetValueOrDefault(p.Row))).ToList();
            DialogResult = true;
            return;
        }

        foreach (var (line, _) in Fresh())
        {
            _addLine(line);
            _added++;
        }
        DialogResult = true;
    }

    /// A fresh line per row, carrying the deal, so nothing on the entry is wired to this window.
    private List<(SaleLine Line, SaleLine Row)> Fresh() =>
        _draft.RealLines.Select(l =>
        {
            var line = new SaleLine
            {
                Grade = l.Grade, Size = l.Size,
                GrossWeightCt = l.GrossWeightCt, SelectionCt = l.SelectionCt,
                PricePerCt = l.PricePerCt, ExRate = l.ExRate == 0 ? 1 : l.ExRate,
                Less1Pct = l.Less1Pct, Less2Pct = l.Less2Pct,
                // The total row's Remark, once typed in, is the remark of every line (Dec 2026).
                Remark = _remarkTouched ? (string.IsNullOrWhiteSpace(_remarkBox.Text) ? null : _remarkBox.Text.Trim()) : l.Remark,
            };
            line.TakeDealFrom(_deal);
            if (line.DealBroker?.IsNoBroker == true) line.DealBroker = null;   // a choice, never stored
            return (line, l);
        }).ToList();

    /// <summary>
    /// What stops this sale being kept as a draft, or null. Looser than Add to invoice: a draft may
    /// still lack weights and prices. It needs what the database needs to hold it at all -- a buyer,
    /// and on every line a size, a grade and a selection no bigger than the weight.
    /// </summary>
    private string? DraftProblem()
    {
        if (_deal.DealBuyer is null) { BuyerBox.Focus(); return "Pick a buyer. A draft has to say who it is for."; }
        if (_deal.DealTermsDays is < 0 or > 365) { TermsBox.Focus(); return "Terms must be between 0 and 365 days."; }
        if (_deal.DealBrokerPct is < 0 or > 100) { PctBox.Focus(); return "Broker % must be between 0 and 100."; }

        var lines = _draft.RealLines;
        if (lines.Count == 0) return "Type at least one line in the table.";
        foreach (var l in lines)
        {
            int n = _draft.Lines.IndexOf(l) + 1;
            if (l.Size is null) return $"Line {n}: pick the size.";
            if (l.Grade is null) return $"Line {n}: pick the grade.";
            if (l.GrossWeightCt < 0 || l.SelectionCt < 0 || l.SelectionCt > l.GrossWeightCt)
                return $"Line {n}: selection must be between 0 and the weight.";
            if (l.PricePerCt < 0) return $"Line {n}: price per carat cannot be negative.";
        }
        return null;
    }

    private async void SaveDraft_Click(object sender, RoutedEventArgs e)
    {
        if (_saveDraft is null || SavedAsDraft || _added > 0) return;
        PickerSearch.Settle(BuyerBox, BrokerBox);   // a name typed and saved with Enter
        LinesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        LinesGrid.CommitEdit(DataGridEditingUnit.Row, true);

        string? problem = DraftProblem();
        if (problem is null)
        {
            DraftButton.IsEnabled = SaveButton.IsEnabled = false;
            DraftButton.Content = "Saving…";
            var deal = new SaleLine();
            deal.TakeDealFrom(_deal);
            if (deal.DealBroker?.IsNoBroker == true) deal.DealBroker = null;
            problem = await _saveDraft(deal, Fresh().Select(p => p.Line).ToList());
            DraftButton.IsEnabled = SaveButton.IsEnabled = true;
            DraftButton.Content = "Save as Draft";
        }

        ErrorText.Text = problem ?? "";
        ErrorBox.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        if (problem is not null) return;

        SavedAsDraft = true;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    /// A date typed by hand that is past, or not a date at all: said in the window, not swallowed.
    private void DealDate_Invalid(object? sender, DatePickerDateValidationErrorEventArgs e)
    {
        ErrorText.Text = $"\"{e.Text}\" is not a date. Use dd-mm-yyyy, or pick it from the calendar.";
        ErrorBox.Visibility = Visibility.Visible;
        e.ThrowException = false;
    }
}

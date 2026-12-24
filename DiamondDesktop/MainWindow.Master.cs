using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DiamondDesktop.Data;

namespace DiamondDesktop;

/// <summary>
/// A price-list row as the Prices tab shows it: the stored row plus the grade and size names.
/// </summary>
public sealed class PriceRow
{
    public required PriceList Price { get; init; }
    public required string GradeShort { get; init; }
    public required string SizeShort { get; init; }
    public string Context => Price.Context;
    public decimal PricePerCt => Price.PricePerCt;
    public DateOnly EffectiveFrom => Price.EffectiveFrom;
    public DateOnly? EffectiveTo => Price.EffectiveTo;

    /// Still in force today. An ended price is history: a valuation as of a past date reads it.
    public bool Current => Price.EffectiveTo is null
                           || Price.EffectiveTo >= DateOnly.FromDateTime(DateTime.Today);
    public string Status => Current ? "Current" : "Ended";
}

/// <summary>
/// The search and filters for each Master data tab. Pure, so the tests can call them. Each filter
/// takes the dropdown's index, and 0 always means "everything".
/// </summary>
public static class MasterFilter
{
    static bool Has(string? text, string term) =>
        (text ?? "").Contains(term, StringComparison.OrdinalIgnoreCase);

    // 0 all, 1 active, 2 inactive / retired
    static bool Status(int pick, bool active) => pick == 0 || (pick == 1) == active;

    public static List<Grade> Grades(IEnumerable<Grade> all, string term, int status, int report, int aliases) =>
        all.Where(g => Status(status, g.Active)
                       && (report == 0 || (report == 1) == MainWindow.OnStockReport(g.SortOrder, false))
                       && (aliases == 0 || (aliases == 1) == !string.IsNullOrWhiteSpace(g.Aliases))
                       && (term.Length == 0 || Has(g.Code, term) || Has(g.DisplayName, term)
                           || Has(g.ShortName, term) || Has(g.Aliases, term)))
           .ToList();

    // use: 0 any, 1 sellable, 2 import only
    public static List<SizeBucket> Sizes(IEnumerable<SizeBucket> all, string term, int status, int use,
                                         Func<string, bool> sellable) =>
        all.Where(s => Status(status, s.Active)
                       && (use == 0 || (use == 1) == sellable(s.Code))
                       && (term.Length == 0 || Has(s.Code, term) || Has(s.ShortName, term)))
           .ToList();

    // terms: 0 any, 1 same day, 2 1-30, 3 31-60, 4 over 60 · credit: 0 any, 1 set, 2 none
    public static List<Buyer> Buyers(IEnumerable<Buyer> all, string term, int status, int terms, int credit) =>
        all.Where(b => Status(status, b.Active)
                       && terms switch
                       {
                           1 => b.DefaultTermsDays == 0,
                           2 => b.DefaultTermsDays is >= 1 and <= 30,
                           3 => b.DefaultTermsDays is >= 31 and <= 60,
                           4 => b.DefaultTermsDays > 60,
                           _ => true,
                       }
                       && (credit == 0 || (credit == 1) == b.CreditLimit.HasValue)
                       && (term.Length == 0 || Has(b.Name, term)))
           .ToList();

    // pct: 0 any, 1 zero, 2 up to 1%, 3 over 1%
    public static List<Broker> Brokers(IEnumerable<Broker> all, string term, int status, int pct) =>
        all.Where(b => Status(status, b.Active)
                       && pct switch
                       {
                           1 => b.DefaultBrokerPct == 0,
                           2 => b.DefaultBrokerPct is > 0 and <= 1,
                           3 => b.DefaultBrokerPct > 1,
                           _ => true,
                       }
                       && (term.Length == 0 || Has(b.Name, term)))
           .ToList();

    // context / grade: null means all · validity: 0 all, 1 current, 2 ended
    public static List<PriceRow> Prices(IEnumerable<PriceRow> all, string term, string? context,
                                        int validity, string? grade) =>
        all.Where(p => (context is null || p.Context == context)
                       && (validity == 0 || (validity == 1) == p.Current)
                       && (grade is null || p.GradeShort == grade)
                       && (term.Length == 0 || Has(p.GradeShort, term) || Has(p.SizeShort, term)))
           .ToList();

    /// <summary>
    /// What is wrong with a grade form, or null. Codes and aliases are how an import finds a grade,
    /// so neither may already belong to another grade.
    /// </summary>
    public static string? GradeProblem(string code, string name, string aliases, string order,
                                       bool orderRequired, IEnumerable<Grade> others)
    {
        if (code.Length == 0) return "Enter a grade code.";
        if (name.Length == 0) return "Enter a grade name.";
        if (orderRequired || order.Length > 0)
            if (!int.TryParse(order, out int o) || o is < 0 or > 9999)
                return "Order must be a whole number from 0 to 9999.";

        var taken = others.SelectMany(g => new[] { g.Code }.Concat(SplitAliases(g.Aliases))
                                               .Select(k => (Key: k, Grade: g.Code)))
                          .ToList();
        foreach (string key in new[] { code }.Concat(SplitAliases(aliases)))
        {
            var clash = taken.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
            if (clash.Key is not null) return $"“{key}” is already used by grade {clash.Grade}.";
        }
        return null;
    }

    public static string[] SplitAliases(string? aliases) =>
        (aliases ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Blank means no limit; otherwise a number of 0 or more.</summary>
    public static string? CreditLimitProblem(string text, out decimal? limit)
    {
        limit = null;
        if (text.Length == 0) return null;
        if (!decimal.TryParse(text, out decimal value)) return "Credit limit must be a number, or left blank.";
        if (value < 0) return "Credit limit cannot be below zero.";
        limit = value;
        return null;
    }
}

/// <summary>
/// Full-width Master data tables. Every column is first measured at the width of its longest
/// value, which becomes its minimum, so nothing is ever cut off; the spare width of the card is
/// then shared equally between the columns. Narrower than the minimums, the grid scrolls sideways.
/// </summary>
public static class MasterLayout
{
    public static void Fit(DataGrid grid)
    {
        if (!grid.IsVisible) return;
        foreach (var c in grid.Columns)
        {
            c.MinWidth = 0;
            c.Width = new DataGridLength(0);       // resets the auto width, which otherwise only grows
            c.Width = DataGridLength.Auto;
        }
        grid.UpdateLayout();
        foreach (var c in grid.Columns)
        {
            c.MinWidth = Math.Ceiling(c.ActualWidth);
            c.Width = new DataGridLength(1, DataGridLengthUnitType.Star);
        }
    }
}

public partial class MainWindow
{
    // ── Master data ─────────────────────────────────────────────────────────

    private List<Grade> _grades = [];
    private List<SizeBucket> _sizes = [];
    private List<Buyer> _buyers = [];
    private List<Broker> _brokers = [];
    private List<PriceRow> _prices = [];
    private bool _clearingMasterFilters;

    private async Task LoadMasterAsync()
    {
        // Every record, active or not: this is the page that switches them off and back on.
        // Held whole so search and filters work on everything, not on what the grid shows.
        _grades = await Read(Repo.AllGradesAsync) ?? [];
        _sizes = await Read(Repo.SizesAsync) ?? [];
        _buyers = await Read(() => Repo.BuyersAsync(activeOnly: false)) ?? [];
        _brokers = await Read(() => Repo.BrokersAsync(activeOnly: false)) ?? [];

        MasterChip.Text = $"{_grades.Count:N0} grade{(_grades.Count == 1 ? "" : "s")} · "
                        + $"{_sizes.Count:N0} size{(_sizes.Count == 1 ? "" : "s")} · "
                        + $"{_buyers.Count:N0} buyer{(_buyers.Count == 1 ? "" : "s")} · "
                        + $"{_brokers.Count:N0} broker{(_brokers.Count == 1 ? "" : "s")}";

        ApplyMasterPermissions();
        if (Db.IsManagerOrOwner) await LoadPricesAsync();
        ApplyMasterFilters();
        FitMasterGrids();
    }

    private async Task LoadPricesAsync()
    {
        var prices = await Read(Repo.PricesAsync);
        if (prices is null) return;

        var grades = _grades.ToDictionary(g => g.GradeId);
        var sizes = _sizes.ToDictionary(s => s.SizeId);
        _prices = prices.Select(p => new PriceRow
        {
            Price = p,
            GradeShort = grades.TryGetValue(p.GradeId, out var g) ? g.ShortName : "?",
            SizeShort = sizes.TryGetValue(p.SizeId, out var s) ? s.ShortName : "?",
        }).ToList();

        // The grade filter lists only grades that have a price, so no choice gives an empty grid.
        string? chosen = PriceGradeFilter.SelectedItem as string;
        var items = new List<string> { "All grades" };
        items.AddRange(_prices.Select(p => p.GradeShort).Distinct().Order());
        PriceGradeFilter.ItemsSource = items;
        PriceGradeFilter.SelectedItem = chosen is not null && items.Contains(chosen) ? chosen : items[0];
    }

    /// Add, Edit and Delete for managers and owners only, as the database's RLS also insists.
    /// Everyone can search, filter and View.
    private void ApplyMasterPermissions()
    {
        bool manage = Db.IsManagerOrOwner;
        var vis = manage ? Visibility.Visible : Visibility.Collapsed;
        foreach (var b in new[] { AddGradeButton, AddSizeButton, AddBuyerButton, AddBrokerButton, AddPriceButton })
            b.Visibility = vis;

        // ACTIONS holds only Edit and Delete, so it is hidden from anyone who cannot use them.
        foreach (var grid in new[] { GradeGrid, SizeGrid, BuyerGrid, BrokerGrid, PriceGrid })
            grid.Columns[^1].Visibility = vis;

        PriceTab.Visibility = vis;
        if (!manage && MasterTabs.SelectedItem == PriceTab) MasterTabs.SelectedIndex = 0;
    }

    private void MasterSearch_Changed(object sender, TextChangedEventArgs e)
    {
        // The × only shows once there is something to clear, as on the Dashboard.
        if (sender is TextBox { Parent: Panel box } search)
            foreach (var clear in box.Children.OfType<Button>())
                clear.Visibility = search.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ApplyMasterFilters();
    }

    private void MasterSearchClear_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Parent is not Panel box) return;
        foreach (var search in box.Children.OfType<TextBox>())
        {
            search.Clear();
            search.Focus();           // carry on typing rather than hunting for the box again
        }
    }
    private void MasterFilter_Changed(object sender, SelectionChangedEventArgs e) => ApplyMasterFilters();

    private void ApplyMasterFilters()
    {
        if (_clearingMasterFilters || PriceGrid is null) return;  // still parsing, or mid-clear

        static string T(TextBox box) => box.Text.Trim();
        static int I(ComboBox box) => Math.Max(0, box.SelectedIndex);

        Show(GradeGrid, GradeCount, _grades.Count, MasterFilter.Grades(_grades, T(GradeSearch),
            I(GradeStatusFilter), I(GradeReportFilter), I(GradeAliasFilter)));
        Show(SizeGrid, SizeCount, _sizes.Count, MasterFilter.Sizes(_sizes, T(SizeSearch),
            I(SizeStatusFilter), I(SizeUseFilter), Catalogue.IsSellableSize));
        Show(BuyerGrid, BuyerCount, _buyers.Count, MasterFilter.Buyers(_buyers, T(BuyerSearch),
            I(BuyerStatusFilter), I(BuyerTermsFilter), I(BuyerCreditFilter)));
        Show(BrokerGrid, BrokerCount, _brokers.Count, MasterFilter.Brokers(_brokers, T(BrokerSearch),
            I(BrokerStatusFilter), I(BrokerPctFilter)));

        string? context = PriceContextFilter.SelectedIndex > 0
            ? (PriceContextFilter.SelectedItem as ComboBoxItem)?.Content as string : null;
        string? grade = PriceGradeFilter.SelectedIndex > 0 ? PriceGradeFilter.SelectedItem as string : null;
        Show(PriceGrid, PriceCount, _prices.Count, MasterFilter.Prices(_prices, T(PriceSearch),
            context, I(PriceValidityFilter), grade));

        static void Show<T>(DataGrid grid, TextBlock count, int total, List<T> shown)
        {
            grid.ItemsSource = shown;
            count.Text = shown.Count == total ? $"{total}" : $"{shown.Count} of {total}";
        }
    }

    /// Clears the search box and resets every dropdown in the toolbar this button sits in.
    private void MasterClearFilters_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Parent is not Panel bar) return;
        _clearingMasterFilters = true;
        try
        {
            foreach (var field in Fields(bar))
            {
                if (field is TextBox box) box.Clear();
                else if (field is ComboBox combo) combo.SelectedIndex = 0;
            }
        }
        finally { _clearingMasterFilters = false; }
        ApplyMasterFilters();

        static IEnumerable<Control> Fields(Panel panel) =>
            panel.Children.OfType<UIElement>().SelectMany(c => c switch
            {
                TextBox or ComboBox => [(Control)c],
                Panel inner => Fields(inner),
                _ => Enumerable.Empty<Control>(),
            });
    }

    private bool _masterGridsHooked;

    /// Fits each grid when its tab is opened and again after every load.
    private void FitMasterGrids()
    {
        var grids = new[] { GradeGrid, SizeGrid, BuyerGrid, BrokerGrid, PriceGrid };
        if (!_masterGridsHooked)
        {
            _masterGridsHooked = true;
            foreach (var g in grids)
                g.IsVisibleChanged += (s, _) => FitLater((DataGrid)s);
        }
        foreach (var g in grids) FitLater(g);

        void FitLater(DataGrid g) =>
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => MasterLayout.Fit(g));
    }

    /// <summary>
    /// WPF lets the mouse wheel change a ComboBox's selection whenever the pointer happens to be
    /// over it. On this page that silently rewrote the grade a price was about to be saved
    /// against — scrolling the page is not a choice about which grade you meant. The wheel is
    /// swallowed and passed to the nearest scrollable parent instead.
    /// </summary>
    private void NoWheelChange(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ComboBox { IsDropDownOpen: false } combo) return;

        e.Handled = true;
        var bubbled = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = combo,
        };
        (combo.Parent as UIElement)?.RaiseEvent(bubbled);
    }

    /// <summary>
    /// Escape clears the search box it is pressed in. Seven of the eight boxes advertised
    /// "Clear search (Esc)" on their clear button and only Master Data actually did it — the
    /// shortcut was written per page rather than for the control.
    /// </summary>
    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || sender is not TextBox box || box.Text.Length == 0) return;

        // Only when there is a search to clear; otherwise Escape belongs to whatever else is
        // listening, including a dialog's own cancel.
        box.Clear();
        e.Handled = true;
    }

    /// <summary>
    /// Ctrl+F searches and Ctrl+N adds, on whichever Master data tab is showing. Active only while
    /// that page is visible: Sales entry already owns Ctrl+N for a new invoice.
    /// </summary>
    private void MasterData_Keys(object sender, KeyEventArgs e)
    {
        if (MasterTabs is null || !MasterTabs.IsVisible) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control) return;

        int tab = MasterTabs.SelectedIndex;
        var search = new[] { GradeSearch, SizeSearch, BuyerSearch, BrokerSearch, PriceSearch };
        var add = new[] { AddGradeButton, AddSizeButton, AddBuyerButton, AddBrokerButton, AddPriceButton };
        if (tab < 0 || tab >= search.Length) return;

        if (e.Key == Key.F)
        {
            search[tab].Focus();
            search[tab].SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.N && add[tab].IsVisible)
        {
            add[tab].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            e.Handled = true;
        }
    }

    // ── Row actions: one set of handlers, switching on the kind of record ───

    private void MasterRow_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only a double-click on a row, not on the header or the scrollbar.
        for (var d = e.OriginalSource as DependencyObject; d is not null;
             d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : null)
        {
            if (d is DataGridRow row) { ViewRecord(row.Item); return; }
        }
    }

    private void MasterEdit_Click(object sender, RoutedEventArgs e)
    {
        switch ((sender as FrameworkElement)?.DataContext)
        {
            case Grade g: EditGrade(g); break;
            case SizeBucket s: EditSize(s); break;
            case Buyer b: EditBuyer(b); break;
            case Broker b: EditBroker(b); break;
            case PriceRow p: EditPriceRow(p); break;
        }
    }

    private void MasterDelete_Click(object sender, RoutedEventArgs e)
    {
        switch ((sender as FrameworkElement)?.DataContext)
        {
            case Grade g:
                DeleteRecord<Grade>("grade_id", g.GradeId, "grade", g.Code,
                    () => Repo.UpdateGradeAsync(g.GradeId, g.DisplayName ?? g.Code, g.Aliases ?? "", g.SortOrder, false),
                    catalogue: true);
                break;
            case SizeBucket s:
                DeleteRecord<SizeBucket>("size_id", s.SizeId, "sieve size", s.ShortName,
                    () => Repo.UpdateSizeAsync(s.SizeId, s.SortOrder, false), catalogue: true);
                break;
            case Buyer b:
                DeleteRecord<Buyer>("buyer_id", b.BuyerId, "buyer", b.Name,
                    () => Repo.UpdateBuyerAsync(b.BuyerId, b.Name, b.DefaultTermsDays, b.CreditLimit, false),
                    parties: true);
                break;
            case Broker b:
                DeleteRecord<Broker>("broker_id", b.BrokerId, "broker", b.Name,
                    () => Repo.UpdateBrokerAsync(b.BrokerId, b.Name, b.DefaultBrokerPct, false),
                    parties: true);
                break;
            case PriceRow p:
                DeleteRecord<PriceList>("price_id", p.Price.PriceId, "price",
                    $"{p.GradeShort} {p.SizeShort} {p.Context}", deactivate: null);
                break;
        }
    }

    private void ViewRecord(object? record)
    {
        switch (record)
        {
            case Grade g:
                MasterFormDialog.Show(this, "View grade", $"Grade {g.Code}", null, GradeFields(g), _ => null, "", viewOnly: true);
                break;
            case SizeBucket s:
                MasterFormDialog.Show(this, "View sieve size", $"Sieve size {s.ShortName}", null,
                    [.. SizeFields(s), new MasterField("Use", Catalogue.IsRetiredSize(s.Code) ? "Retired"
                                                               : Catalogue.IsSellableSize(s.Code) ? "Sellable" : "Import only")],
                    _ => null, "", viewOnly: true);
                break;
            case Buyer b:
                MasterFormDialog.Show(this, "View buyer", b.Name, null, BuyerFields(b), _ => null, "", viewOnly: true);
                break;
            case Broker b:
                MasterFormDialog.Show(this, "View broker", b.Name, null, BrokerFields(b), _ => null, "", viewOnly: true);
                break;
            case PriceRow p:
                MasterFormDialog.Show(this, "View price", $"{p.GradeShort} · {p.SizeShort} · {p.Context}", null,
                    [new MasterField("Grade", p.GradeShort), new MasterField("Size", p.SizeShort),
                     new MasterField("Context", p.Context), new MasterField("Price per carat", p.PricePerCt.ToString("N2")),
                     new MasterField("From", p.EffectiveFrom.ToString("dd-MM-yyyy")),
                     new MasterField("To", p.EffectiveTo?.ToString("dd-MM-yyyy") ?? "Open"),
                     new MasterField("Status", p.Status)],
                    _ => null, "", viewOnly: true);
                break;
        }
    }

    /// <summary>
    /// Confirm, delete, and when the database refuses because the record is still used (an
    /// invoice, a stock movement, a price), offer to deactivate it instead. Deleting it would
    /// remove history; deactivating it takes it off every picker and keeps old records whole.
    /// </summary>
    private async void DeleteRecord<T>(string idColumn, long id, string what, string name,
                                       Func<Task<string?>>? deactivate,
                                       bool catalogue = false, bool parties = false) where T : Supabase.Postgrest.Models.BaseModel, new()
    {
        if (!Db.IsManagerOrOwner) { Say("Only a manager or owner can delete records."); return; }

        if (!AppDialog.Confirm(this, $"Delete {what}", $"Delete {what} “{name}”?",
                "This cannot be undone.", [], null, null, null, "Delete", "Cancel"))
            return;

        var result = await Repo.DeleteRowAsync<T>(idColumn, id);
        if (result.InUse && deactivate is not null)
        {
            if (!AppDialog.Confirm(this, $"{Cap(what)} in use", $"“{name}” is used in saved records",
                    $"Invoices, stock or prices still point at this {what}, so deleting it would break "
                    + "that history. Deactivate it instead? It stays in old records but leaves every picker.",
                    [], null, null, null, "Deactivate", "Keep as is"))
                return;
            string? failure = await deactivate();
            Say(failure ?? $"{Cap(what)} “{name}” deactivated", ok: failure is null);
        }
        else if (result.InUse)
            Say($"{Cap(what)} “{name}” is used in saved records and cannot be deleted.");
        else
            Say(result.Failure ?? $"{Cap(what)} “{name}” deleted", ok: result.Deleted);

        await AfterMasterWrite(catalogue, parties);

        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
    }

    private async Task AfterMasterWrite(bool catalogue = false, bool parties = false)
    {
        if (catalogue) await ReloadCatalogueAsync();
        if (parties) await LoadPartiesAsync();
        await LoadMasterAsync();
    }

    // ── Grades ──────────────────────────────────────────────────────────────

    private static MasterField[] GradeFields(Grade? g, bool editing = false) =>
    [
        new("Code", g?.Code ?? "", MaxLength: 20, ReadOnly: editing),
        new("Grade name", g?.DisplayName ?? "", MaxLength: 60),
        new("Aliases (separate with ;)", g?.Aliases ?? "", MaxLength: 300, Multiline: true),
        new(g is null ? "Order (blank = next)" : "Order", g?.SortOrder.ToString() ?? "", Numeric: true, MaxLength: 4),
        new("Active", g is null || g.Active ? "true" : "false", Toggle: true),
    ];

    private static string TidyAliases(string text) => string.Join(';', MasterFilter.SplitAliases(text));

    private async void AddGrade_Click(object sender, RoutedEventArgs e)
    {
        var values = MasterFormDialog.Show(this, "Add grade", "Add a grade",
            "The code is what imports and the stock sheet use, and cannot be changed later. "
            + "Aliases are other spellings a workbook may use.",
            GradeFields(null),
            v => MasterFilter.GradeProblem(v[0], v[1], v[2], v[3], false, _grades),
            "Add grade");
        if (values is null) return;

        var before = _grades.Select(g => g.GradeId).ToHashSet();
        var added = await Repo.AddGradeAsync(values[0], values[1]);
        if (!added.Ok) { Say(added.Failure!); return; }

        // add_grade gives the grade its pairings and a place in the order; the rest of the form
        // is written onto the new row.
        var fresh = await Read(Repo.AllGradesAsync) ?? [];
        var grade = fresh.FirstOrDefault(g => !before.Contains(g.GradeId))
                    ?? fresh.FirstOrDefault(g => string.Equals(g.Code, values[0], StringComparison.OrdinalIgnoreCase));
        string? failure = grade is null ? null
            : await Repo.UpdateGradeAsync(grade.GradeId, values[1], TidyAliases(values[2]),
                  values[3].Length > 0 ? int.Parse(values[3]) : grade.SortOrder, values[4] == "true");

        Say(failure ?? $"Grade “{values[0]}” added", ok: failure is null);
        await AfterMasterWrite(catalogue: true);
    }

    private async void EditGrade(Grade g)
    {
        var values = MasterFormDialog.Show(this, "Edit grade", $"Edit grade {g.Code}",
            "The code stays as it is: imports, sheet rates and stock all use it. "
            + "Inactive grades leave every picker but stay in old records.",
            GradeFields(g, editing: true),
            v => MasterFilter.GradeProblem(v[0], v[1], v[2], v[3], true,
                                           _grades.Where(x => x.GradeId != g.GradeId)),
            "Save grade");
        if (values is null) return;

        string? failure = await Repo.UpdateGradeAsync(g.GradeId, values[1], TidyAliases(values[2]),
                                                      int.Parse(values[3]), values[4] == "true");
        Say(failure ?? $"Grade “{g.Code}” saved", ok: failure is null);
        await AfterMasterWrite(catalogue: true);
    }

    // ── Sieve sizes ─────────────────────────────────────────────────────────

    private static MasterField[] SizeFields(SizeBucket? s, bool editing = false) =>
    [
        new("Code", s?.Code ?? "", MaxLength: 20, ReadOnly: editing),
        new("On the sheet", s?.ShortName ?? "", ReadOnly: true),
        new(s is null ? "Order (blank = next)" : "Order", s?.SortOrder.ToString() ?? "", Numeric: true, MaxLength: 4),
        new("Active", s is null || s.Active ? "true" : "false", Toggle: true),
    ];

    private static string? OrderProblem(string text, bool required) =>
        (required || text.Length > 0) && !(int.TryParse(text, out int o) && o is >= 0 and <= 9999)
            ? "Order must be a whole number from 0 to 9999." : null;

    private async void AddSize_Click(object sender, RoutedEventArgs e)
    {
        var values = MasterFormDialog.Show(this, "Add sieve size", "Add a sieve size",
            "Write it the way the stock sheet does, for example +6.5 or 1/5. The code cannot be changed later.",
            [new MasterField("Code", MaxLength: 20),
             new MasterField("Order (blank = next)", Numeric: true, MaxLength: 4)],
            v => v[0].Length == 0 ? "Enter a size code."
                 : _sizes.Any(s => string.Equals(s.Code, v[0], StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(s.ShortName, v[0], StringComparison.OrdinalIgnoreCase))
                     ? $"Sieve size “{v[0]}” is already in the list."
                     : OrderProblem(v[1], false),
            "Add size");
        if (values is null) return;

        var before = _sizes.Select(s => s.SizeId).ToHashSet();
        var added = await Repo.AddSizeAsync(values[0]);
        if (!added.Ok) { Say(added.Failure!); return; }

        string? failure = null;
        var fresh = await Read(Repo.SizesAsync) ?? [];
        // add_size may write the code in its own notation, so the new row is found by its id.
        if (values[1].Length > 0 && fresh.FirstOrDefault(s => !before.Contains(s.SizeId)) is { } size)
            failure = await Repo.UpdateSizeAsync(size.SizeId, int.Parse(values[1]), true);

        Say(failure ?? $"Sieve size “{values[0]}” added", ok: failure is null);
        await AfterMasterWrite(catalogue: true);
    }

    private async void EditSize(SizeBucket s)
    {
        var values = MasterFormDialog.Show(this, "Edit sieve size", $"Edit sieve size {s.ShortName}",
            "The code stays as it is. A retired size leaves every picker and import, and old records keep it.",
            SizeFields(s, editing: true),
            v => OrderProblem(v[2], true),
            "Save size");
        if (values is null) return;

        string? failure = await Repo.UpdateSizeAsync(s.SizeId, int.Parse(values[2]), values[3] == "true");
        Say(failure ?? $"Sieve size “{s.ShortName}” saved", ok: failure is null);
        await AfterMasterWrite(catalogue: true);
    }

    // ── Buyers and brokers ──────────────────────────────────────────────────

    /// <summary>
    /// Shared checks for the two add-forms. Both used to call TryParse and throw the result away,
    /// so "abc" silently became 0 — a buyer saved with terms nobody chose, and no complaint.
    /// </summary>
    private static string? BadName(string name, IEnumerable<string> existing, string what)
    {
        if (name.Length == 0) return $"Enter a {what} name.";
        if (name.Length < 2) return $"That {what} name is too short.";
        return existing.Any(n => string.Equals(n.Trim(), name, StringComparison.OrdinalIgnoreCase))
            ? $"{name} is already in the list."
            : null;
    }

    /// <summary>
    /// The buyer rules, unchanged and now in one place: the dialog calls this, so the modal and the
    /// rules cannot drift apart. Returns an error, or null with <paramref name="terms"/> set.
    /// </summary>
    private static string? ValidateBuyer(string name, string termsText,
                                         IEnumerable<string> existing, out int terms)
    {
        terms = 0;
        if (BadName(name, existing, "buyer") is { } nameProblem) return nameProblem;
        if (!int.TryParse(termsText, out terms)) return "Terms must be a whole number of days.";

        // 0 is valid — the workbook has invoices due on the day they are raised (docs/04 A-3).
        return terms is < 0 or > 365 ? "Terms must be between 0 and 365 days." : null;
    }

    private static string? ValidateBroker(string name, string pctText,
                                          IEnumerable<string> existing, out decimal pct)
    {
        pct = 0;
        if (BadName(name, existing, "broker") is { } nameProblem) return nameProblem;
        if (!decimal.TryParse(pctText, out pct)) return "Broker % must be a number.";

        // CALC-1 multiplies by (100 - brokerPct)/100, so anything outside 0-100 inverts the amount.
        return pct is < 0 or > 100 ? "Broker % must be between 0 and 100." : null;
    }

    private static MasterField[] BuyerFields(Buyer? b) =>
    [
        new("Buyer name", b?.Name ?? ""),
        new("Terms (days)", b?.DefaultTermsDays.ToString() ?? "0", Numeric: true, MaxLength: 4),
        new("Credit limit (blank = no limit)", b?.CreditLimit?.ToString("0.##") ?? "", Numeric: true, MaxLength: 14),
        new("Active", b is null || b.Active ? "true" : "false", Toggle: true),
    ];

    private static MasterField[] BrokerFields(Broker? b) =>
    [
        new("Broker name", b?.Name ?? ""),
        new("Default %", b?.DefaultBrokerPct.ToString("0.##") ?? "1", Numeric: true, MaxLength: 6),
        new("Active", b is null || b.Active ? "true" : "false", Toggle: true),
    ];

    private async void AddBuyer_Click(object sender, RoutedEventArgs e)
    {
        var existing = _buyers.Select(b => b.Name).ToList();
        var values = MasterFormDialog.Show(this, "Add buyer", "Add a buyer",
            "Terms default the due date on every invoice raised for this buyer.",
            BuyerFields(null),
            v => ValidateBuyer(v[0], v[1], existing, out _) ?? MasterFilter.CreditLimitProblem(v[2], out _),
            "Add buyer");
        if (values is null) return;                       // cancelled

        ValidateBuyer(values[0], values[1], existing, out int terms);
        MasterFilter.CreditLimitProblem(values[2], out decimal? limit);
        string? failure = await Repo.AddBuyerAsync(values[0], terms, limit);
        // A buyer added inactive is written active and then switched off: the insert has no flag.
        var added = values[3] == "true" || failure is not null ? null
            : (await Read(() => Repo.BuyersAsync(activeOnly: false)))?.FirstOrDefault(b => b.Name == values[0]);
        if (added is not null) failure = await Repo.UpdateBuyerAsync(added.BuyerId, added.Name, terms, limit, false);

        Say(failure ?? $"Buyer “{values[0]}” added", ok: failure is null);
        await AfterMasterWrite(parties: true);
    }

    /// <summary>
    /// The row is edited, never replaced: buyer_id is what every invoice ever raised points at, so
    /// a rename follows the record. The buyer's own name is left out of the duplicate check.
    /// </summary>
    private async void EditBuyer(Buyer buyer)
    {
        var others = _buyers.Where(b => b.BuyerId != buyer.BuyerId).Select(b => b.Name).ToList();
        var values = MasterFormDialog.Show(this, "Edit buyer", $"Edit {buyer.Name}",
            "Renaming does not touch the invoices already raised for this buyer — they follow the "
            + "record, not the name. Active decides whether it appears in the Sales entry picker.",
            BuyerFields(buyer),
            v => ValidateBuyer(v[0], v[1], others, out _) ?? MasterFilter.CreditLimitProblem(v[2], out _),
            "Save buyer");
        if (values is null) return;

        ValidateBuyer(values[0], values[1], others, out int terms);
        MasterFilter.CreditLimitProblem(values[2], out decimal? limit);
        string? failure = await Repo.UpdateBuyerAsync(buyer.BuyerId, values[0], terms, limit, values[3] == "true");
        Say(failure ?? $"Buyer “{values[0]}” saved", ok: failure is null);
        await AfterMasterWrite(parties: true);
    }

    private async void AddBroker_Click(object sender, RoutedEventArgs e)
    {
        var existing = _brokers.Select(b => b.Name).ToList();
        var values = MasterFormDialog.Show(this, "Add broker", "Add a broker",
            "The default commission is applied to new invoices; it stays editable per invoice.",
            BrokerFields(null),
            v => ValidateBroker(v[0], v[1], existing, out _),
            "Add broker");
        if (values is null) return;

        ValidateBroker(values[0], values[1], existing, out decimal pct);
        string? failure = await Repo.AddBrokerAsync(values[0], pct);
        var added = values[2] == "true" || failure is not null ? null
            : (await Read(() => Repo.BrokersAsync(activeOnly: false)))?.FirstOrDefault(b => b.Name == values[0]);
        if (added is not null) failure = await Repo.UpdateBrokerAsync(added.BrokerId, added.Name, pct, false);

        Say(failure ?? $"Broker “{values[0]}” added", ok: failure is null);
        await AfterMasterWrite(parties: true);
    }

    private async void EditBroker(Broker broker)
    {
        var others = _brokers.Where(b => b.BrokerId != broker.BrokerId).Select(b => b.Name).ToList();
        var values = MasterFormDialog.Show(this, "Edit broker", $"Edit {broker.Name}",
            "The commission here is only the default for new invoices; it stays editable per "
            + "invoice and changes nothing already posted.",
            BrokerFields(broker),
            v => ValidateBroker(v[0], v[1], others, out _),
            "Save broker");
        if (values is null) return;

        ValidateBroker(values[0], values[1], others, out decimal pct);
        string? failure = await Repo.UpdateBrokerAsync(broker.BrokerId, values[0], pct, values[2] == "true");
        Say(failure ?? $"Broker “{values[0]}” saved", ok: failure is null);
        await AfterMasterWrite(parties: true);
    }

    // ── MDM-003 · price list ────────────────────────────────────────────────

    private static readonly string[] PriceContexts = [PriceContext.SALE, PriceContext.STOCK, PriceContext.REJECTION];

    private async void AddPrice_Click(object sender, RoutedEventArgs e)
    {
        // The same grade and size pickers as Sales entry and Stock: same list, same look, type to
        // search, and the sizes narrow to the ones the chosen grade comes in.
        ComboBox? gradeBox = null, sizeBox = null;
        Grade? PickedGrade() => gradeBox?.SelectedItem as Grade;
        SizeBucket? PickedSize() => sizeBox?.SelectedItem as SizeBucket;

        var values = MasterFormDialog.Show(this, "Add price", "Add a price",
            "The price applies from today. Any open price for the same grade, size and context ends yesterday, "
            + "so a valuation for a past date still finds the price that applied then.",
            [new MasterField("Grade", Items: Catalogue.Grades, PickerStyle: "GradePicker"),
             new MasterField("Size", Items: Catalogue.ActiveSizes, PickerStyle: "SizePicker"),
             new MasterField("Context", PriceContext.SALE, Options: PriceContexts),
             new MasterField("Price per carat", Numeric: true, MaxLength: 12)],
            v => PickedGrade() is not { } g ? "Choose a grade."
                 : PickedSize() is not { } s ? "Choose a size."
                 : !Catalogue.SizesFor(g).Any(x => x.SizeId == s.SizeId) ? $"Grade {g.ShortName} does not come in size {s.ShortName}."
                 : v[2].Length == 0 ? "Choose a context."
                 : PriceProblem(v[3]),
            "Add price",
            wirePickers: p =>
            {
                (gradeBox, sizeBox) = (p[0], p[1]);
                gradeBox.SelectionChanged += (_, _) => KeepSize(gradeBox, sizeBox);
            });
        if (values is null || PickedGrade() is not { } grade || PickedSize() is not { } size) return;

        decimal price = decimal.Parse(values[3]);
        string? failure = await Repo.SetPriceAsync(grade.GradeId, size.SizeId, values[2], price);
        Say(failure ?? $"{grade.ShortName} {size.ShortName} {values[2]} = {price:N2} from today", ok: failure is null);
        if (failure is null) { await LoadPricesAsync(); ApplyMasterFilters(); }
    }

    private static string? PriceProblem(string text) =>
        !decimal.TryParse(text, out decimal p) ? "Enter a price per carat."
        : p < 0 ? "A price cannot be below zero." : null;

    /// <summary>
    /// A new price for the same grade, size and context, from today. Prices are never edited in
    /// place, so an ended price cannot be changed; a new one is added instead.
    /// </summary>
    private async void EditPriceRow(PriceRow p)
    {
        if (!p.Current)
        {
            Say("An ended price is history and cannot be changed. Use Add price for a new one.");
            return;
        }

        var values = MasterFormDialog.Show(this, "Edit price", $"New price for {p.GradeShort} · {p.SizeShort} · {p.Context}",
            "The new price applies from today and the current one ends yesterday.",
            [new MasterField("Grade", p.GradeShort, ReadOnly: true),
             new MasterField("Size", p.SizeShort, ReadOnly: true),
             new MasterField("Context", p.Context, ReadOnly: true),
             new MasterField("Price per carat", p.PricePerCt.ToString("0.##"), Numeric: true, MaxLength: 12)],
            v => PriceProblem(v[3]),
            "Save price");
        if (values is null) return;

        decimal price = decimal.Parse(values[3]);
        string? failure = await Repo.SetPriceAsync(p.Price.GradeId, p.Price.SizeId, p.Context, price);
        Say(failure ?? $"{p.GradeShort} {p.SizeShort} {p.Context} = {price:N2} from today", ok: failure is null);
        if (failure is null) { await LoadPricesAsync(); ApplyMasterFilters(); }
    }
}

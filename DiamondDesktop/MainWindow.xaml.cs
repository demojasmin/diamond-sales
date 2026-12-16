using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Data;
using System.Windows.Threading;
using DiamondDesktop.Data;

namespace DiamondDesktop;

public sealed class DispositionRow
{
    public decimal WeightCt { get; set; }
    public string Outcome { get; set; } = "RESELECT";
    public string? ToGradeCode { get; set; }
    public string? Note { get; set; }
}

/// <param name="INotifyPropertyChanged">
/// Declared, and it has to be. The Deal Details drawer takes its DataContext from this window's
/// DealDraft property, and WPF only subscribes to a PropertyChanged event when the type actually
/// IMPLEMENTS this interface -- a public event of the right name and signature is not enough, and
/// nothing warns you. Without it the drawer's binding evaluated once, at load, when DealDraft was
/// still null, and never again: every field bound through it stayed empty for the life of the
/// window. The two party pickers looked like they worked only because they are editable, so what
/// showed in them was the text being typed rather than anything bound.
/// </param>
public partial class MainWindow : Window, System.ComponentModel.INotifyPropertyChanged
{
    // ── Wording used on more than one screen ────────────────────────────────
    // Named once so the same sentence cannot drift into four slightly different ones, which is
    // what happened to the empty-filter line before it was pulled up here.
    private const string Loading = "Loading…";
    private const string AllBuyers = "All buyers";

    /// <summary>
    /// The "no buyer filter" row at the top of the dashboard's buyer list.
    ///
    /// A Buyer, not a string, so the list can go on being drawn through NameTemplate. BuyerId 0 is
    /// what marks it: every filter that reads this control tests for an id ABOVE zero, so choosing
    /// this row narrows nothing — the same state as choosing nothing at all.
    /// </summary>
    private static readonly Buyer AllBuyersRow = new() { BuyerId = 0, Name = AllBuyers };
    private const string NoFilterMatch = "Nothing matches these filters";
    private const string DayMonthYear = "dd MMM yyyy";
    private const string PickGradeSize = "Pick a grade and size";
    private const string WeightField = "Weight";
    private const string CustomRange = "CUSTOM";

    /// "This month" — must match RangePicker's SelectedIndex in the XAML. Clear returns here, so
    /// the page after Clear is the page you opened.
    private const int DefaultRangeIndex = 2;

    /// Shared with the XAML side's CountLabelConverter, so a list and its caption pluralise alike.
    private static string Plural(int n, string one, string many) => Words.Plural(n, one, many);

    private static string Plural(int n, string noun) => Words.Plural(n, noun);

    private InvoiceEntry _invoice = new();

    /// Started once the first config read lands, so it counts against the configured timeout
    /// rather than the default.
    private IdleTimeout? _idle;

    /// <summary>
    /// The imported-stock fingerprint as this machine last saw it online. Captured on every
    /// successful catalogue load, and handed to the outbox when an import is queued offline so the
    /// replay can tell "nothing changed" from "someone else imported".
    /// </summary>
    private string? _lastStockFingerprint;

    private DispatcherTimer? _syncTimer;

    /// <summary>
    /// Sends anything the outbox is holding, as soon as there is a connection to send it over.
    ///
    /// Polled rather than event-driven: Windows' network-availability events fire on an interface
    /// coming up, which is not the same as this Supabase project being reachable, and a desk on
    /// hotel wifi sees plenty of the former without the latter.
    /// </summary>
    private void StartSyncWatcher()
    {
        Outbox.PendingChanged += n => Dispatcher.BeginInvoke(() => ShowPending(n));

        _syncTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(45),
        };
        _syncTimer.Tick += async (_, _) => await TrySyncAsync();
        _syncTimer.Start();

        _ = TrySyncAsync();      // anything parked by the previous run goes now
    }

    private async Task TrySyncAsync()
    {
        if (await Outbox.PendingCountAsync() == 0) { ShowPending(0); return; }

        // No !Db.IsOnline guard. That flag only returns to true when a read SUCCEEDS
        // (Db.NoteTransport, called from Read), so skipping the attempt while it is false meant the
        // one thing that could clear it never ran: a queued import sat there every 45 seconds until
        // the user happened to open a tab that read successfully. For a feature whose whole promise
        // is "it goes when the connection returns", waiting to be told the connection returned by
        // something else is the wrong way round.
        //
        // Attempting costs one timeout. SendAsync already catches the transport exceptions and
        // returns a message, and a failed replay leaves every queued row on disk untouched.

        // The verifier the outbox uses to decide whether a queued REPLACE is still safe to apply.
        var (sent, _) = await Outbox.ReplayAsync(op =>
            op == "rpc/replace_imported_stock"
                ? Repo.ImportedStockFingerprintAsync()
                : Task.FromResult<string?>(null));

        if (sent > 0)
        {
            _lastStockFingerprint = await Repo.ImportedStockFingerprintAsync();
            Say($"Saved import applied — {Plural(sent, "queued change")} sent", ok: true);
            ReloadCurrentTab();
        }
        else if (Outbox.Blocked is { } why)
        {
            Say(why);
        }

        await ShowPendingAsync();
    }

    private async Task ShowPendingAsync() => ShowPending(await Outbox.PendingCountAsync());

    /// The connection pill doubles as the queue's only visible home. A parked import that nothing
    /// on screen mentions is indistinguishable from an import that was silently dropped.
    private void ShowPending(int pending)
    {
        if (SyncPill is null) return;

        SyncPill.Visibility = pending == 0 ? Visibility.Collapsed : Visibility.Visible;
        SyncPillText.Text = Outbox.Blocked is null
            ? $"{pending:N0} waiting to sync"
            : $"{pending:N0} held — needs attention";
    }

    /// <summary>
    /// Money decimals and the low-stock band are read by converters, and a converter only runs when
    /// its row is realised — so a saved change left every grid already on screen showing the old
    /// policy until it was reloaded. Re-render them instead: no query, just the same rows drawn
    /// against the new values.
    /// </summary>
    private void RerenderForPolicy()
    {
        foreach (var grid in new[] { StockGrid, InvoiceGrid, ReceivablesGrid }
                     .Where(g => g?.ItemsSource is not null))
            grid!.Items.Refresh();
    }
    private readonly ObservableCollection<DispositionRow> _dispositions = [];
    private bool _saving;

    public MainWindow()
    {
        InitializeComponent();

        // THE LINE FILTERS' LISTS, RE-POINTED WHENEVER THE ENTRY CHANGES.
        //
        // Subscribed BEFORE the first DataContext assignment below, so the entry the window opens on
        // is pointed at too and there is no separate startup call to keep in step.
        //
        // Assigned rather than bound, for the reason the Deal Details pickers are: PickerSearch
        // replaces ItemsSource with its own filtered view on first use, and a local value kills a
        // binding permanently -- leaving the control holding a view over an InvoiceEntry that Clear
        // and Load have since replaced. One hook rather than a call beside each of the four places
        // that assign _invoice, so a fifth cannot be added without it.
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not InvoiceEntry entry) return;
            PointAt(LineFilterBuyer, entry.Buyers);
            PointAt(LineFilterBroker, entry.Brokers);
        };

        DataContext = _invoice;

        // AN EMPTIED FILTER BOX CLEARS THAT FILTER. PickerSearch puts the last choice back when a
        // picker is left empty -- right for a form, wrong for a filter: the box was blanked to see
        // every line, and the filter quietly stayed on. Checked on the way out, before PickerSearch's
        // own LostFocus runs, and its memory of the last pick is reset so nothing is put back.
        void EmptyClears(ComboBox box, Action clear) =>
            box.PreviewLostKeyboardFocus += (_, e) =>
            {
                if (e.NewFocus is DependencyObject next && box.IsAncestorOf(next)) return;   // still inside
                if (!string.IsNullOrWhiteSpace(box.Text)) return;
                PickerSearch.Reset(box);
                box.SelectedItem = null;
                clear();
            };
        EmptyClears(LineFilterBuyer, () => _invoice.FilterBuyer = null);
        EmptyClears(LineFilterBroker, () => _invoice.FilterBroker = null);

        // The FIRST invoice needs watching too. _invoice is created at its field initialiser, so
        // the two places that call WatchHolds -- Clear, and opening a memo -- both run only after
        // one has already been replaced. Without this the screen you land on holds no stock at all,
        // and typing a line moved nothing until you had started a second invoice.
        WatchHolds(null, _invoice);

        // The last word on what was on screen. The per-line saves below only fire for grade, size
        // and weight -- the fields that move stock -- so a price or a remark typed after the last
        // of those would otherwise not be in the file. Closing catches the lot.
        //
        // It SAVES on close. It does not release: the holds are meant to outlive the process, and
        // this is what lets the entry come back to them.
        //
        // ONLY ONCE THE RESTORE HAS RUN. _invoice starts as a fresh blank entry and the restore is
        // several round trips away; closing the window before it lands would have saved that blank
        // over the file -- and a save with no lines DELETES it. One quick close after launch was
        // enough to lose the stored entry and strand every carat it was holding, which is exactly
        // the failure this whole mechanism exists to prevent.
        Closing += (_, _) => { if (_entryRestored) SaveEntry(); };

        // Ctrl+S goes through the same busy scope as the button — it is the same operation and was
        // the one route that left the buttons live mid-save.
        InputBindings.Add(new KeyBinding(
            // Ctrl+P, not Ctrl+S. Nothing on this screen saves any more: Print memo prints, and
            // Confirm sale is the only thing that writes. A Ctrl+S that quietly printed would be
            // the worst of both, and one that did nothing would be worse still.
            new RelayCommand(() => PrintMemo_Click(this, new RoutedEventArgs())),
            Key.P, ModifierKeys.Control));

        // Ctrl+S back alongside it, because the two are different jobs: Ctrl+P puts paper in the
        // buyer's hand and writes nothing, Ctrl+S parks the invoice so the desk can come back to
        // it. Same handler as the button, so it goes through the same busy scope.
        InputBindings.Add(new KeyBinding(
            new RelayCommand(() => SaveDraft_Click(this, new RoutedEventArgs())),
            Key.S, ModifierKeys.Control));
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); Status.Text = ""; Status.ToolTip = null; };

        // A failure has no timer on purpose, so it needs a way out that is not "wait for the next
        // message". Clicking the bar dismisses whatever is in it.
        Status.MouseLeftButtonUp += (_, _) =>
        {
            _statusTimer.Stop();
            Status.Text = "";
            Status.ToolTip = null;
        };

        // Master Data shortcuts. Scoped by hand rather than by InputBindings: Ctrl+N and Ctrl+F
        // belong to other screens too, and a window-level binding would fire on all of them.
        PreviewKeyDown += MasterData_Keys;
        PreviewKeyDown += (_, e) =>
        {
            // Esc leaves Stock report full screen -- unless the bucket history popup is open, which Esc closes first.
            if (e.Key == Key.Escape && _reportFullHidden is not null && !HistoryPopup.IsOpen)
            {
                SetReportFullScreen(false);
                e.Handled = true;
            }
        };

        DispositionGrid.ItemsSource = _dispositions;

        // A trailing blank row instead of the DataGrid's add-placeholder. The cells hold live
        // editors now, and an editor inside a CellTemplate never triggers the edit-begin that turns
        // the placeholder into a real item — so the first disposition anyone typed was silently
        // discarded. A row that already exists has nothing to become.
        EnsureTrailingDisposition();
        DispositionGrid.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new TextChangedEventHandler((_, _) => EnsureTrailingDisposition()));

        // A config file that could not be read falls back to the shipped values rather than
        // killing a process that has no window yet — but silently pointing at the wrong project
        // is exactly the kind of thing nobody notices until the numbers are wrong, so it is said
        // as soon as there is somewhere to say it.
        if (AppSettings.Problem is { } configProblem) Say(configProblem);

        WhoAmI.Text = Db.CurrentUser?.FullName ?? "";
        Initials.Text = Initialise(Db.CurrentUser?.FullName);
        UsersTab.Visibility = Db.IsOwner ? Visibility.Visible : Visibility.Collapsed;
        ApplyRolePermissions();

        // ITEMSSOURCE ONLY. The template, the item container, the 34px field and the type-to-search
        // are the GradePicker and SizePicker styles' job now (Styles/Catalogue.xaml), applied in
        // the markup beside every one of these. What is left here is the one thing that is data
        // rather than presentation: which catalogue the picker is showing.
        //
        // It was three lines each, and the split is what let the treatment drift -- a picker added
        // to the markup without being added to a loop here got the search box and no template, and
        // rendered its selection as "DiamondDesktop.Data.Grade" clipped to "Diamon". A style cannot
        // be forgotten at one site the way a loop entry can.
        foreach (var box in new[] { IntakeGrade, ConvFromGrade, ConvToGrade, RejGrade, AdjGrade,
                                    LedgerGrade, FilterGrade, PriceGradePicker })
            box.ItemsSource = Catalogue.Grades;

        // Size lists start with every bucket and narrow to that grade's sizes on selection —
        // opening one before picking a grade used to show an empty popup.
        foreach (var box in new[] { IntakeSize, ConvFromSize, ConvToSize, RejSize, AdjSize,
                                    LedgerSize, PriceSizePicker })
            box.ItemsSource = Catalogue.ActiveSizes;

        // Focus the first field the user actually fills. The DatePicker was taking startup focus and
        // a DatePickerTextBox selects its whole contents when focused — so the app opened with the
        // date highlighted blue, looking like something was wrong with it. The date already defaults
        // to today; the buyer is the first real decision.
        // The app opens on the Dashboard now (first tab), so only when Sales entry is showing.
        Loaded += (_, _) => { if (SalesEntryTab.IsSelected) BuyerPicker.Focus(); };

        // The app opens on the Dashboard, and its first load must not race this one: until the
        // policy, catalogue and buyers are in, the dashboard read came back with nothing to show.
        // So the dashboard waits for it (LoadTabData) and is loaded once it is done.
        _startup = LoadPartiesAsync();
        _ = ReloadAfterStartupAsync();

        // Buyer and Broker are as wide as the longest name on the page, never cut to "...".
        // The GRID's item list, not _invoice.VisibleLines: _invoice is replaced when a draft is
        // opened or the entry is reset, and a handler on the first one stopped firing.
        ((System.Collections.Specialized.INotifyCollectionChanged)Grid.Items).CollectionChanged += (_, _) => QueuePartyWidths();
        Grid.LoadingRow += (_, _) => QueuePartyWidths();
    }

    private Task? _startup;

    private async Task ReloadAfterStartupAsync()
    {
        try { await _startup!; } catch { /* LoadPartiesAsync reports its own failures */ }
        if (!SalesEntryTab.IsSelected) ReloadCurrentTab();
    }

    // ── Sales entry: Buyer / Broker column widths ──────────────────────────
    private bool _partyWidthsQueued;

    private void QueuePartyWidths()
    {
        if (_partyWidthsQueued) return;
        _partyWidthsQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { _partyWidthsQueued = false; FitPartyColumns(); });
    }

    /// <summary>Each column fits its longest name on the page (cell text is 12pt; Buyer is SemiBold).</summary>
    private void FitPartyColumns()
    {
        const double cellPad = 28;   // cell padding either side, plus room so the text never touches the next column
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double TextWidth(string s, FontWeight weight) => new FormattedText(s, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, new Typeface(Grid.FontFamily, FontStyles.Normal, weight, FontStretches.Normal),
            12, Brushes.Black, dpi).WidthIncludingTrailingWhitespace;

        double buyer = 0, broker = 0;
        foreach (var line in Grid.Items.OfType<SaleLine>())
        {
            line.PropertyChanged -= PartyNameChanged;
            line.PropertyChanged += PartyNameChanged;
            buyer = Math.Max(buyer, TextWidth(line.DealBuyerName, FontWeights.SemiBold));
            broker = Math.Max(broker, TextWidth(line.DealBrokerName, FontWeights.Normal));
        }
        FitColumn(SalesColBuyer, 110, buyer + cellPad);
        FitColumn(SalesColBroker, 90, broker + cellPad);
    }

    /// <summary>
    /// Sets a column to <paramref name="wanted"/> (never below <paramref name="floor"/>), and holds it.
    /// MinWidth as well as Width: a Width alone did not hold on the Sales entry grid (star columns,
    /// already wider than the window) and the names stayed cut to "...". The grid never draws a
    /// column narrower than its MinWidth, so the name always fits.
    /// </summary>
    public static void FitColumn(DataGridColumn column, double floor, double wanted)
    {
        double w = Math.Max(floor, Math.Ceiling(wanted));
        column.MinWidth = w;
        column.Width = new DataGridLength(w);
    }

    private void PartyNameChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SaleLine.DealBuyerName) or nameof(SaleLine.DealBrokerName)) QueuePartyWidths();
    }

    // ── Sales entry ─────────────────────────────────────────────────────────

    private async Task LoadPartiesAsync()
    {
        // Before anything is read. Catalogue.LoadAsync and the two party reads below all CLEAR an
        // ObservableCollection that a picker is bound to, and WPF answers a cleared ItemsSource by
        // dropping the selection and writing that null back down the two-way binding -- so a
        // half-typed invoice loses its grade, size, buyer and broker the moment the read starts,
        // and any repair afterwards has nothing left to work from. See SaleLine.RememberCatalogue.
        //
        // Here rather than in each of the eight callers: every one of them has the same problem and
        // only this method knows when the clearing happens.
        _invoice.RememberCatalogue();

        try
        {
            // Before the catalogue: money_precision and alert_low_stock_ct decide how the first
            // render of every figure and every stock badge reads.
            await Policy.LoadAsync();
            if (_idle is null)
            {
                _idle = new IdleTimeout(this, () => _inFlight > 0, ReloadCurrentTab);
                Policy.Changed += RerenderForPolicy;
                StartSyncWatcher();
            }

            // Captured while we can. If the connection drops later, this is what an offline import
            // is measured against when it eventually replays.
            _lastStockFingerprint = await Repo.ImportedStockFingerprintAsync();

            await Catalogue.LoadAsync();
            var buyers = await Repo.BuyersAsync();
            var brokers = await Repo.BrokersAsync();

            _invoice.Buyers.Clear();
            foreach (var b in buyers) _invoice.Buyers.Add(new PartyRef(b.BuyerId, b.Name, b.DefaultTermsDays));

            _invoice.Brokers.Clear();
            foreach (var b in brokers) _invoice.Brokers.Add(new PartyRef(b.BrokerId, b.Name, null, b.DefaultBrokerPct));

            // The dashboard's buyer filter, with a way back OUT of it at the top of the list.
            //
            // It used to be the buyers alone, and the only way to stop filtering by one was the
            // Clear button beside the range -- which also resets the dates, the grade and the
            // search. Choosing a buyer was therefore a one-way door unless you were willing to lose
            // everything else set with it.
            //
            // A REAL Buyer row rather than a string, because the list is drawn through NameTemplate
            // ({Binding Name}) and a string has no Name to bind to -- it would render as a blank
            // line. BuyerId 0 is the sentinel; no buyer_id sequence starts there.
            FilterBuyer.ItemsSource = new[] { AllBuyersRow }.Concat(buyers).ToList();

            // AND SELECTED, so the box always names the state it is in rather than sitting
            // empty behind a hint. "All buyers" is a real choice here, not the absence of one:
            // a blank filter and a filter set to everything look identical and mean the same
            // thing, so the honest thing is to show the words.
            FilterBuyer.SelectedItem = AllBuyersRow;

            Pill(true, $"{Db.Active.Name} · {Catalogue.Grades.Count} grades · {buyers.Count} buyers");

            // An empty picker looks like a broken screen. Say which it is.
            if (buyers.Count == 0) Say("No buyers came back from Supabase — add one on the Master data tab");

            // LAST, and only here: a stored line names its grade and size by id, and until the
            // catalogue is loaded there is nothing to resolve them against.
            await RestoreEntryAsync();
            _ = LoadImportedSalesAsync();
        }
        catch (Exception ex)
        {
            Pill(false, Db.IsOnline ? "Server refused the request" : "Offline");
            Say(ex.Message);
        }
        finally
        {
            // In a finally: a read that fails half way through has still cleared whatever it got to,
            // so the screen needs putting back whether or not the rest of it worked.
            _invoice.CatalogueChanged();

            // AND THE LINE FILTERS GO BACK TO EMPTY, so the entry screen opens showing its rows.
            //
            // The two party pickers are pointed at Buyers and Brokers while both are still EMPTY --
            // PointAt runs from DataContextChanged, this method fills them afterwards -- and a
            // Selector being given its items writes back down a two-way SelectedItem binding. The
            // app therefore opened with FilterBuyer and FilterBroker holding a party nobody chose,
            // the grid showed "0 of 2 rows shown, filtered", and an entry with lines in it looked
            // empty. Add line was the only way out, because it clears the filters to make its own
            // row visible -- which is exactly how this was noticed.
            //
            // Here rather than in the pickers: a filter is a thing the person sets, so the honest
            // rule is that a screen nobody has touched yet is not filtering. Same call the Clear
            // button makes, so there is one definition of "no filter" and not two.
            _invoice.ClearFilters();
        }
    }

    /// AC 1: "fill header + one line, press Enter, then a new blank line appears with the header retained".
    private void Grid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) { DeleteLine(e); return; }
        if (e.Key != Key.Enter) return;

        Grid.CommitEdit(DataGridEditingUnit.Row, true);
        if (!ReferenceEquals(Grid.CurrentItem, _invoice.Lines.LastOrDefault())) return;

        AddLine();
        e.Handled = true;
    }

    /// <summary>
    /// Delete removes a whole parcel line, so it asks first. The grid's own row deletion is off
    /// (CanUserDeleteRows="False") — it removed a typed line silently, and on a screen where the
    /// hands never leave the keyboard that is one stray keystroke away from losing a parcel.
    /// </summary>
    private void DeleteLine(KeyEventArgs e)
    {
        // Inside an editor, Delete belongs to the text being typed, not to the invoice.
        if (Keyboard.FocusedElement is TextBox) return;
        if (Grid.CurrentItem is not SaleLine line || line.IsConfirmedSale) return;

        e.Handled = true;

        // Nothing typed, or it is the last row left to type into: just leave it alone.
        if (line.IsBlank || _invoice.Lines.Count == 1) return;

        string what = line.Grade is null ? $"line {_invoice.Lines.IndexOf(line) + 1}"
                                         : $"{line.Grade.ShortName} · {line.GrossWeightCt:N2} ct";

        if (AskRemove($"Remove {what}?"))
        {
            _invoice.Lines.Remove(line);
        }
    }

    /// <summary>
    /// Ticking is for removing several lines in one go. It changes no figure: the totals, the
    /// summary and what posts are identical whether anything is ticked or not.
    /// </summary>
    /// The header tick box. Held by reference because it lives inside a column's HeaderTemplate,
    /// where FindName cannot reach it.
    private CheckBox? _tickAll;

    private void TickAllLoaded(object sender, RoutedEventArgs e)
    {
        _tickAll = sender as CheckBox;
        TickCountChanged();
    }

    private void TickLine_Click(object sender, RoutedEventArgs e)
    {
        TickCountChanged();
        ShowHeaderActions();          // the Print memo count follows every tick (Nov 2026)
    }

    /// <summary>
    /// All or nothing. The box shows "some" when the rows disagree, but a CLICK never lands on
    /// that state -- from indeterminate it ticks everything, which is what a half-ticked list
    /// makes you want. Cycling a user into "some" would be a third meaning nobody asked for.
    /// </summary>
    private void TickAllLines_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box) return;

        // EVERY line, blank ones included: they are removable, so they are tickable.
        // From indeterminate WPF hands us true, which is already the answer we want.
        bool on = box.IsChecked == true;
        foreach (var line in _invoice.Lines) line.Selected = on;
        TickCountChanged();
    }

    /// <summary>
    /// Keeps the header box and the Remove button honest about what is ticked.
    ///
    /// Three states, and the middle one is the point: with two of five lines ticked, a header box
    /// showing plain unticked is a lie, and showing plain ticked is a worse one.
    /// </summary>
    /// <summary>The row's own Remove. The same question the Delete key asks, for hands on a mouse.</summary>
    /// <summary>
    /// Shows a remark from its beginning once the caret has moved on.
    ///
    /// A TextBox keeps the scroll position typing left it at. Type a remark longer than the column
    /// and the box stays scrolled to the END, so every later glance at that row shows the tail of
    /// the sentence with no start to it -- which reads as a mangled value rather than a long one.
    /// Losing focus is the moment it stops being something being typed and becomes something being
    /// read, so that is where it goes home. The value itself is never touched; the tooltip carries
    /// the whole of it for anything the column cannot fit.
    /// </summary>
    private void RemarkBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        box.CaretIndex = 0;
        box.ScrollToHome();
    }

    private void RemoveLine_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SaleLine line) return;
        if (line.IsConfirmedSale) { _ = RemoveConfirmedAsync(line); return; }

        // Only asked when there is typing to lose. Clearing a row that is entirely empty is not a
        // decision worth interrupting for, and now that Remove is on every row it is the commonest
        // thing the button does.
        if (!line.IsBlank)
        {
            string what = line.Grade is null ? $"line {_invoice.Lines.IndexOf(line) + 1}"
                                             : $"{line.Grade.ShortName} · {line.GrossWeightCt:N2} ct";

            if (!AskRemove($"Remove {what}?")) return;
        }

        _invoice.Lines.Remove(line);

        // The grid always keeps one row to type into, so taking the last line off is not a special
        // case -- it clears that row rather than emptying the table. Same rule the screen opens
        // with, and the same one OpenInvoiceAsync applies to an invoice that came back with none.
        EnsureTypingRow();       // removing the last line, or the New row itself, leaves one to type into
        TickCountChanged();
    }

    /// <summary>
    /// The lines an action applies to: the row its own icon sits on, or — for the header buttons,
    /// Ctrl+P and anything else without a row — THE TICKED ONES.
    ///
    /// One helper because Remove, Print memo and Confirm sale must agree about what a tick means.
    /// They did not: a tick scoped Remove and the other two acted on the whole entry, so
    /// "Confirm sale · 2 lines" on a four-row entry sold four.
    ///
    /// A blank row's icon falls through to the ticks rather than acting on a row with nothing on
    /// it — the same rule RealLines uses everywhere else.
    /// </summary>
    /// Set by Confirm ready lines for exactly one Confirm sale, so it acts on the ready lines
    /// without ticking them (ticks left behind read as a selection nobody made).
    private IReadOnlyList<SaleLine>? _actOnOnce;

    private IReadOnlyList<SaleLine> ActOn(object sender)
    {
        if (_actOnOnce is { } once) { _actOnOnce = null; return once; }
        return ActOnRow(sender);
    }

    private IReadOnlyList<SaleLine> ActOnRow(object sender) =>
        (sender as FrameworkElement)?.Tag is SaleLine row
            // A ROW's own action acts on that row and nothing else. On the empty New row that is
            // nothing at all -- it used to fall through to the header's scope, so "Confirm this
            // line" on the empty row offered to confirm every line on the entry.
            ? (row.IsBlank || row.IsConfirmedSale ? [] : [row])
            : HeaderScope();

    /// <summary>
    /// What the header buttons (and Ctrl+P) act on: the ticked lines, or EVERY line when nothing is
    /// ticked (Nov 2026, "make it simpler"). Ticking used to be a required step before Confirm sale
    /// or Print memo even appeared; now it only narrows. Empty on an empty entry.
    /// </summary>
    private IReadOnlyList<SaleLine> HeaderScope() =>
        _invoice.SelectedLines is { Count: > 0 } ticked ? ticked : _invoice.RealLines;

    private void TickCountChanged()
    {
        var lines = _invoice.Lines;
        int n = lines.Count(l => l.Selected);

        if (_tickAll is not null)
            // some, but not all -> null, which is the indeterminate box
            _tickAll.IsChecked = n switch
            {
                0 => false,
                _ when n == lines.Count => true,
                _ => null,
            };

        // Called from the constructor's path too, before the template has produced the button.
        if (DeleteLines is null) return;

        // The label is a TextBlock inside the button now, because the button holds an icon beside
        // it. Content is left alone -- Busy() swaps Content for "Saving…" and puts it back, and it
        // must find the whole icon-and-label panel there, not a bare string.
        DeleteLinesLabel.Text = n == 1 ? "Remove 1 line" : $"Remove {n} lines";

        // ── ONE BUTTON UNTIL SOMETHING IS TICKED ──────────────────────────────
        //
        // Add line stands alone on an untouched screen; Print memo, Confirm sale and Remove appear
        // together the moment a row is ticked. On the desk's instruction.
        //
        // A TICK NOW SCOPES ALL THREE. It used to decide only whether Print memo and Confirm sale
        // were VISIBLE, while both still acted on the whole entry -- so "Confirm sale · 2 lines" on
        // a four-row entry sold four. They go through ActOn() now, so the count below says what the
        // button will actually do.
        // SIMPLER (Nov 2026): Remove still needs a tick, but Print memo and Confirm sale are on
        // screen as soon as there is a line, and act on every line unless some are ticked. An
        // untouched screen still shows Add sale alone. Labels are written in ShowHeaderActions,
        // which RefreshActionStates (below) also calls when a line is added or removed.
        bool anyTicked = n > 0;
        DeleteLines.Visibility = anyTicked ? Visibility.Visible : Visibility.Collapsed;

        // The chip beside these buttons reads the ticks too ("Tick the lines to confirm — nothing is
        // selected"), and it was only redrawn when a line's FIGURES changed -- so with every row
        // ticked it still said nothing was selected. Redrawn with the buttons it describes.
        RefreshActionStates();
    }

    /// <summary>
    /// Removes every ticked line at once, after one question naming how many.
    ///
    /// Blank rows count. Four empty lines added by mistake are exactly what this is for, and the
    /// per-row Remove would mean four confirmations. The grid always keeps one row to type into.
    /// </summary>
    private void DeleteLines_Click(object sender, RoutedEventArgs e)
    {
        var doomed = _invoice.Lines.Where(l => l.Selected).ToList();
        if (doomed.Count == 0) return;

        // Only asked when there is typing to lose. Removing rows that are entirely empty is not
        // a decision worth interrupting for.
        if (doomed.Any(l => !l.IsBlank)
            && !AskRemove(doomed.Count == 1 ? "Remove 1 line from this invoice?"
                                            : $"Remove {doomed.Count} lines from this invoice?"))
            return;

        foreach (var line in doomed) _invoice.Lines.Remove(line);
        EnsureTypingRow();

        TickCountChanged();
        Say($"Removed {doomed.Count} line(s)", ok: true);
        ShowEntryBanner($"Removed {doomed.Count} line(s)", "Nothing was sold. Any stock they were holding has been released.", neutral: true);
    }

    /// <summary>
    /// A ComboBox living inside a DataGrid cell never sees the first click — the cell eats it to
    /// take selection focus, so the user has to click twice. This gives the first click to the
    /// list, which is what someone entering a parcel expects.
    /// </summary>
    private void CellCombo_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ComboBox combo || combo.IsDropDownOpen || combo.IsKeyboardFocusWithin) return;

        combo.Focus();
        combo.IsDropDownOpen = true;
        e.Handled = true;
    }

    /// <summary>
    /// A DataGridCell spends the first click becoming the current cell and only enters edit mode on
    /// the second, so the first figure typed on a fresh screen is silently dropped. This puts the
    /// cell straight into edit so one click is enough.
    ///
    /// Text columns only: the Size and Grade cells hold ComboBoxes with their own first-click
    /// handler (<see cref="CellCombo_Down"/>), and beginning an edit under them would fight it.
    /// </summary>
    private void Cell_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGridCell { IsEditing: false, IsReadOnly: false } cell) return;
        if (cell.Column is not DataGridTextColumn) return;

        if (!cell.IsFocused) cell.Focus();
        Grid.BeginEdit(e);
    }

    /// <summary>
    /// Add sale: a pop-up holding one deal and an Add Line button. Each line it adds carries that
    /// deal and goes on this entry; lines already here keep their own.
    /// </summary>
    private void AddLine_Click(object sender, RoutedEventArgs e)
    {
        // The dialog cannot finish without a buyer, so with none on file it was a dead end: a whole
        // table typed, then refused. Say so before any typing.
        if (_invoice.Buyers.Count == 0)
        {
            Refuse("No buyers yet — add one in Master data first, then Add sale");
            return;
        }

        var dialog = new AddSaleDialog(_invoice, AddLine, SaveDealDraftAsync) { Owner = this };
        dialog.ShowDialog();
        if (dialog.SavedAsDraft) { SaidDraftSaved(dialog.BuyerName); return; }
        if (dialog.Added > 0)
        {
            Say($"{dialog.Added} line(s) added for {dialog.BuyerName}", ok: true, popup: false);
            ShowEntryBanner($"{dialog.Added} line(s) added to the invoice for {dialog.BuyerName}",
                "They are in the table below with status Added, holding their stock. Nothing is sold yet — "
                + "press Confirm sale to post the invoice, or Add sale again for another buyer.");
            EnsureTypingRow();
            if (_invoice.RealLines.LastOrDefault() is { } last) ShowRow(last);
        }
    }

    /// <summary>
    /// Scrolls a line into view, whichever control owns the offset.
    ///
    /// ScrollIntoView alone is enough while the grid is its own scroller, and it is the call that
    /// realises the row's container. It goes silently dead the moment the grid is content-sized
    /// inside a scroller instead -- which this screen has been both ways -- and a line appended
    /// past the fold then stays off screen with the caret sitting in it. BringIntoView on the row's
    /// own container walks up to whatever actually scrolls, so both layouts behave the same.
    ///
    /// A dispatcher pass first, because a row added a moment ago has no container until layout
    /// has run.
    /// </summary>
    private void ShowRow(object row)
    {
        Grid.ScrollIntoView(row);
        Dispatcher.BeginInvoke(
            () => (Grid.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement)?.BringIntoView(),
            DispatcherPriority.Loaded);
    }

    private void LineFilterClear_Click(object sender, RoutedEventArgs e) => _invoice.ClearFilters();

    private void LinePagePrev_Click(object sender, RoutedEventArgs e) => _invoice.Page--;
    private void LinePageNext_Click(object sender, RoutedEventArgs e) => _invoice.Page++;

    /// A numbered chip. The Tag carries the 1-based number the button shows; Page is 0-based.
    private void LinePage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is int number) _invoice.Page = number - 1;
    }

    /// <summary>
    /// One empty "New" row at the bottom to type into, always: after Add sale, a removal, a
    /// confirmed sale and a restart alike. A restored entry used to come back with none, so typing
    /// a line straight into the table worked before a restart and not after. Display only -- an
    /// empty row is never saved, held or posted (RealLines skips it).
    /// </summary>
    private void EnsureTypingRow() => EnsureTypingRow(_invoice);

    public static void EnsureTypingRow(InvoiceEntry entry)
    {
        if (entry.Lines.Count == 0 || !entry.Lines[^1].IsBlank) entry.Lines.Add(new SaleLine());
    }

    /// Enter adds a row to type into -- unless one is already waiting (it is not shown, Nov 2026).
    private void AddLine()
    {
        if (_invoice.Lines.Any(l => l.IsBlank)) return;
        AddLine(new SaleLine());
    }

    private void AddLine(SaleLine line)
    {
        // A line arriving with a deal (Add sale) keeps it: joining the entry stamps the entry's date
        // on every new line, so the deal is put back on afterwards.
        var deal = line.HasBuyer ? new SaleLine() : null;
        deal?.TakeDealFrom(line);

        // THE TYPING ROW STAYS LAST (Nov 2026). A line that arrives filled in -- Add sale -- goes in
        // above the empty "New" row, so real lines come first and the row to type into is always at
        // the bottom. It used to be appended after it, which left the empty row stranded at the top
        // looking like a stray. A blank line (Enter) still appends, as it always did.
        if (!line.IsBlank && _invoice.Lines.LastOrDefault() is { IsBlank: true })
            _invoice.Lines.Insert(_invoice.Lines.Count - 1, line);
        else
            _invoice.Lines.Add(line);
        if (deal is not null) line.TakeDealFrom(deal);

        // A line that arrives already filled in (Add sale) holds its carats now, exactly as typing
        // them into the grid would -- and is refused with "Insufficient stock" the same way.
        if (line.Grade is not null && line.Size is not null) OnLineHoldChanged(line);

        // A row you have just created must be on screen. Two ways it would not be: the filters
        // exclude it -- a new row inherits the deal above it, which a date or type filter can still
        // reject -- or it landed on a page you are not looking at. Both would read as Add line
        // doing nothing at all.
        //
        // The filters go first because a hidden row cannot be paged to. Said out loud rather than
        // done quietly: filters vanishing on their own is worse than filters that stayed.
        if (line.IsBlank) { TickCountChanged(); return; }      // the New row is not shown (Nov 2026)
        if (!_invoice.FilteredLines.Contains(line))
        {
            _invoice.ClearFilters();
            Say("Filters cleared so the new line is visible", ok: true, popup: false);
        }
        // The page it is ON: confirmed lines now follow the typed ones, so "the last page" is theirs.
        _invoice.Page = Math.Max(0, _invoice.FilteredLines.ToList().IndexOf(line)) / _invoice.PageSize;
        TickCountChanged();
        ShowRow(line);
        Grid.CurrentCell = new DataGridCellInfo(line, Grid.Columns[0]);
    }

    // ── Stock is held as the invoice is typed (0043) ────────────────────────

    /// <summary>
    /// Listens to the invoice on screen, so every line change reaches the reservation.
    ///
    /// Called wherever _invoice is replaced. The old entry is unsubscribed first: an abandoned
    /// InvoiceEntry still raising into these handlers would hold carats for an invoice nobody can
    /// see any more.
    /// </summary>
    private void WatchHolds(InvoiceEntry? previous, InvoiceEntry current)
    {
        if (previous is not null)
        {
            previous.LineHoldChanged -= OnLineHoldChanged;
            previous.LineDropped -= OnLineDropped;
        }
        current.LineHoldChanged += OnLineHoldChanged;
        current.LineDropped += OnLineDropped;

        // Recalculate raises on every line and header change, which is exactly when Confirm sale's
        // answer can move: a line added, a weight edited, a line removed, a buyer picked.
        if (previous is not null) previous.PropertyChanged -= OnEntryChanged;
        current.PropertyChanged += OnEntryChanged;
        current.SetConfirmedLines(_importedSales ?? []);
        ApplyGrouping(current);
    }

    private void OnEntryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        RefreshActionStates();

    /// <summary>
    /// Writes the entry to disk after anything that could have changed what it holds.
    ///
    /// It exists because the holds outlive the process. Nothing releases a reservation when the app
    /// closes -- deliberately, on the desk's word -- so the entry that made those holds has to come
    /// back with them, or the carats are spoken for by an invoice no longer on any screen.
    /// </summary>
    /// <summary>
    /// Whether Move to stock and Confirm sale can do anything, applied to the buttons themselves.
    ///
    /// MOVE TO STOCK returns what this entry holds. With nothing held it returned nothing and said
    /// so, which is an answer to a question the button should not have let you ask.
    ///
    /// CONFIRM SALE posts the invoice. Validate() is the same check Post_Click runs first, so the
    /// button is live exactly when pressing it would have worked. The reason goes on the tooltip:
    /// a disabled control that does not say why is worse than an enabled one that refuses.
    ///
    /// MULTIPLE LINES are covered by both figures being about the ENTRY rather than a row. Move to
    /// stock is live while ANY line holds carats and returns all of them; Confirm sale is live when
    /// the invoice as a whole would post. Adding, editing or removing a line moves both, because
    /// this runs from the hold path and from the entry's own PropertyChanged, which Recalculate
    /// raises on every line and header change.
    ///
    /// NOT A BINDING. Busy() writes IsEnabled directly, and a local value on a dependency property
    /// permanently replaces any binding on it, so the first busy scope would have severed it.
    /// Code-behind, re-applied whenever the answer moves, is what survives that.
    /// </summary>
    /// What the two buttons say when they CAN act, taken from the markup before anything
    /// overwrites it. Null until the first refresh, which is before either can be pressed.
    private object? _moveTip, _postTip;

    /// <summary>
    /// Typing in a Size or Grade cell opens the list it is narrowing.
    ///
    /// Without it the filter worked and nobody could see it: the box accepted the letters, the
    /// choices behind it narrowed, and the drop-down stayed shut. StaysOpenOnEdit keeps it open
    /// once it is; this is what opens it in the first place.
    /// </summary>
    private void Picker_Typed(object sender, TextCompositionEventArgs e)
    {
        if (sender is ComboBox cb) cb.IsDropDownOpen = true;
    }

    /// <summary>
    /// Leaving a picker puts back what is actually CHOSEN, discarding whatever was typed to find
    /// it.
    ///
    /// This is the guard that makes an editable picker safe on this screen. The text box accepts
    /// anything; the bucket is whatever SelectedItem says. Tab away mid-word and without this the
    /// cell would sit there reading "no 2" while the line held NO 1 -- or nothing -- and the
    /// weight beside it would post against a grade the person never picked. The list is never
    /// narrowed to empty either (see SaleLine.Narrow), so a typo leaves the full catalogue on
    /// screen rather than a blank drop-down that looks broken.
    ///
    /// Written through the LINE, not the control: the filter is per line so it survives the row
    /// being scrolled out of view and its container recycled.
    /// </summary>
    /// <summary>
    /// Enter takes the top match in a Size or Grade cell.
    ///
    /// Without it, typing "1bb" and pressing Enter did two unhelpful things at once: WPF commits
    /// only text that matches an item EXACTLY, so the half-typed code selected nothing, and Enter
    /// then fell through to the grid, which added a LINE. The typing was thrown away by the revert
    /// on the way out and the person was left on a new empty row.
    ///
    /// Only while the drop-down is open and only when it offers something, so Enter keeps its
    /// ordinary meaning -- add another line -- everywhere else in the grid.
    /// </summary>
    private void Picker_Enter(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        if (sender is not ComboBox { IsDropDownOpen: true, DataContext: SaleLine line } cb) return;

        if (System.Windows.Automation.AutomationProperties.GetName(cb) == "Grade")
        {
            if (line.GradeChoices.FirstOrDefault() is not { } g) return;
            line.Grade = g;
        }
        else
        {
            if (line.SizeChoices.FirstOrDefault() is not { } z) return;
            line.Size = z;
        }

        cb.IsDropDownOpen = false;
        e.Handled = true;                 // or the grid appends a row under the one just filled
    }

    private void Picker_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: SaleLine line } cb) return;

        // Told apart by the name the cell already carries for screen readers, rather than by a new
        // Tag nobody else reads.
        if (System.Windows.Automation.AutomationProperties.GetName(cb) == "Grade") line.GradeFilter = line.Grade?.ShortName ?? "";
        else                                            line.SizeFilter  = line.Size?.ShortName  ?? "";
    }

    /// The invoice number(s) of the last sale confirmed in this session, for the "Last confirmed" link.
    private List<string> _lastConfirmed = [];

    /// <summary>
    /// "Last confirmed: INV-2026-00039 · ABC Company · 4,950.00 — Open", under the Sales entry
    /// heading. Unlike the green message it does not time out: it stays until the next sale is
    /// confirmed, so where the last one went is always one click away. Session only.
    /// </summary>
    private void ShowLastConfirmed(IReadOnlyList<string> invoiceNos, IReadOnlyList<string> buyers, decimal amount)
    {
        if (LastConfirmed is null || invoiceNos.Count == 0) return;
        _lastConfirmed = [.. invoiceNos];
        foreach (var no in invoiceNos) _confirmedThisSession.Add(no);
        _ = LoadImportedSalesAsync();        // the confirmed lines appear on Confirmed (Nov 2026)
        LastConfirmedNo.Text = string.Join(", ", invoiceNos);
        LastConfirmedInfo.Text = $"  ·  {string.Join(", ", buyers)}  ·  {Money.Exact(amount)}  ·  {DateTime.Now:HH:mm}";
        // The "Confirmed today" list now shows this (and the rest of today); the line stays hidden.
        LastConfirmed.Visibility = Visibility.Collapsed;
    }

    private async void LastConfirmed_Click(object sender, RoutedEventArgs e)
    {
        if (_lastConfirmed.Count > 0) await ShowPostedInvoicesAsync(_lastConfirmed);
    }

    private readonly System.Windows.Threading.DispatcherTimer _bannerTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    /// <summary>
    /// The Sales entry's outcome message: what just happened, where it went, what to do next. Green
    /// for a success, grey for something neutral. Closes itself after 20 s, or on its x.
    /// </summary>
    private void ShowEntryBanner(string title, string detail, bool neutral = false)
    {
        if (EntryBanner is null) return;
        EntryBannerTitle.Text = title;
        EntryBannerText.Text = detail;
        EntryBanner.SetResourceReference(Border.BackgroundProperty, neutral ? "SurfaceBrush" : "SuccessSoftBrush");
        EntryBanner.SetResourceReference(Border.BorderBrushProperty, neutral ? "BorderBrush" : "SuccessBorderBrush");
        EntryBannerIcon.Text = neutral ? "i" : "\u2713";
        EntryBannerIcon.SetResourceReference(TextBlock.ForegroundProperty, neutral ? "TextMutedBrush" : "SuccessBrush");
        EntryBanner.Visibility = Visibility.Visible;

        _bannerTimer.Stop();
        _bannerTimer.Tick -= BannerTimer_Tick;
        _bannerTimer.Tick += BannerTimer_Tick;
        _bannerTimer.Start();
    }

    private void BannerTimer_Tick(object? sender, EventArgs e)
    {
        // Not while it is being read: the mouse on it keeps it open, and it closes 10 s after leaving.
        if (sender is not null && EntryBanner?.IsMouseOver == true) return;
        _bannerTimer.Stop();
        if (EntryBanner is not null) EntryBanner.Visibility = Visibility.Collapsed;
    }

    private void EntryBannerClose_Click(object sender, RoutedEventArgs e) => BannerTimer_Tick(null, EventArgs.Empty);

    /// <summary>
    /// Lights the header's step strip: steps before <paramref name="current"/> are done (green tick),
    /// the current one is the accent colour, later ones are muted. Display only. Brushes are set as
    /// resource references so the strip follows a theme switch.
    /// </summary>
    private void SetEntryStep(int current)
    {
        var steps = new[] { (Step1Dot, Step1Num, Step1Title), (Step2Dot, Step2Num, Step2Title),
                            (Step3Dot, Step3Num, Step3Title), (Step4Dot, Step4Num, Step4Title) };
        for (int i = 0; i < steps.Length; i++)
        {
            var (dot, num, title) = steps[i];
            if (dot is null) return;
            int n = i + 1;
            bool done = n < current, now = n == current;

            dot.SetResourceReference(Border.BackgroundProperty, done ? "SuccessBrush" : now ? "AccentBrush" : "SurfaceBrush");
            dot.SetResourceReference(Border.BorderBrushProperty, done ? "SuccessBrush" : now ? "AccentBrush" : "BorderBrush");
            num.Text = done ? "✓" : n.ToString();
            if (done || now) num.Foreground = Brushes.White;
            else num.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            title.SetResourceReference(TextBlock.ForegroundProperty, now || current == 0 ? "TextBrush" : "TextMutedBrush");
            title.FontWeight = now ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    /// <summary>
    /// The lines counted by Status (Added / Draft / Fix), the Next line, and Confirm ready lines.
    /// Display only: it reads the same EntryStatus the badges show.
    /// </summary>
    private void ShowProgressSummary()
    {
        if (LinesGuide is null || TabAll is null) return;

        var real = _invoice.RealLines;
        var ready = real.Where(l => l.EntryStatus == "Added").ToList();
        var open = real.Where(l => l.EntryStatus is "Draft" or "Fix").ToList();
        int No(SaleLine l) => _invoice.Lines.IndexOf(l) + 1;

        // The tabs carry the counts (Nov 2026); the old summary line, legend and chip are retired.
        if (ProgressSummary is not null) ProgressSummary.Visibility = Visibility.Collapsed;
        if (ConfirmReady is not null)
        {
            // Retired: the one Confirm button says "Confirm N ready lines" in this case (Nov 2026).
            ConfirmReady.Visibility = Visibility.Collapsed;
            ConfirmReadyLabel.Text = ready.Count == 1 ? "Confirm 1 ready line" : $"Confirm {ready.Count} ready lines";
        }
        TabAll.Content = $"All  {real.Count + _invoice.ConfirmedLines.Count}";
        TabDraft.Content = $"\u25CF Fix  {open.Count}";
        TabReady.Content = $"\u25CF Ready  {ready.Count}";
        if (_invoice.FilterStatus == "DRAFT") _invoice.FilterStatus = null;   // no Fix tab any more (Nov 2026)
        TabConfirmed.Content = $"\u2713 Confirmed  {_invoice.ConfirmedLines.Count}";

        if (!_confirmedTab)
            (_invoice.FilterStatus switch { "READY" => TabReady, "DRAFT" => TabDraft, "CONFIRMED" => TabConfirmed, _ => TabAll }).IsChecked = true;

        // ONE message, and only when something blocks: the first unfinished line and what it needs.
        var first = open.FirstOrDefault();
        LinesGuide.Visibility = first is null ? Visibility.Collapsed : Visibility.Visible;
        LinesGuide.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        string What(SaleLine l) =>
            $"{l.Grade?.ShortName ?? "No grade"} \u00D7 {(l.Size is { } z ? SizeNames.Short(z.Code) : "no size")}";
        LinesGuide.Text = first is null ? ""
            : $"To finish: {What(first)} \u2014 {first.StatusReason}"
              + (open.Count > 1 ? $"  (+{open.Count - 1} more under Fix)" : "")
              + (ready.Count > 0 ? ".  Confirm posts the ready lines; lines to fix stay here." : ".");
    }

    /// <summary>
    /// Ticks exactly the lines marked Added and runs the ordinary Confirm sale on them -- the same
    /// handler, the same checks, the same posting and stock deduction as ticking them by hand.
    /// Draft and Fix lines stay on the entry, holding their stock.
    /// </summary>
    private void ConfirmReady_Click(object sender, RoutedEventArgs e)
    {
        if (_inFlight > 0) return;                       // a post is already running
        var ready = _invoice.RealLines.Where(l => l.EntryStatus == "Added").ToList();
        if (ready.Count == 0) return;
        _actOnOnce = ready;                              // these lines, this once -- nothing ticked
        Post_Click(Post, e);                             // the Confirm sale button's own path
    }

    // ── Status tabs, grouping and the Confirmed today list (Nov 2026). Display only. ─────────

    private bool _confirmedTab;
    private List<VInvoice> _confirmedToday = [];

    /// Every confirmed (posted) sale, newest first: the Confirmed tab (Nov 2026).
    private List<VInvoice> _confirmedAll = [];
    private readonly HashSet<string> _confirmedThisSession = new(StringComparer.Ordinal);

    private void EntryTab_Click(object sender, RoutedEventArgs e)
    {
        string tag = (sender as FrameworkElement)?.Tag as string ?? "";
        // Confirmed is the TABLE filtered to confirmed lines (Nov 2026), like Fix and Ready.
        _confirmedTab = false;
        EntryTableFrame.Visibility = Visibility.Visible;
        _invoice.FilterStatus = tag.Length == 0 ? null : tag;
        ShowConfirmedPanel();
        RefreshActionStates();
    }

    /// <summary>
    /// Today's confirmed sales, from the invoices the Invoices page already loads: posted and dated
    /// today, or confirmed from this screen this session (a line dated earlier still shows here).
    /// </summary>
    private void RefreshConfirmedToday()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        _confirmedToday = (_invoices ?? [])
            .Where(i => i.Status == InvoiceStatus.POSTED
                     && (i.InvoiceDate == today || _confirmedThisSession.Contains(i.InvoiceNo ?? "")))
            .OrderByDescending(i => i.InvoiceId)
            .ToList();
        _confirmedAll = (_invoices ?? [])
            .Where(i => i.Status == InvoiceStatus.POSTED)
            .OrderByDescending(i => i.InvoiceDate).ThenByDescending(i => i.InvoiceId)
            .ToList();
        ShowConfirmedPanel();
        RefreshActionStates();
    }

    private async Task LoadConfirmedTodayAsync()
    {
        await LoadInvoicesAsync();
        RefreshConfirmedToday();
    }

    private void ShowConfirmedPanel()
    {
        if (ConfirmedPanel is null) return;
        // The Confirmed tab lists EVERY confirmed sale; the strip under the table on All stays today's.
        var shown = _confirmedTab ? _confirmedAll : _confirmedToday;
        int n = shown.Count;
        ConfirmedList.ItemsSource = shown;
        string label = _confirmedTab ? "CONFIRMED" : "CONFIRMED TODAY";
        ConfirmedTitle.Text = n == 1 ? $"{label}  \u00B7  1 sale" : $"{label}  \u00B7  {n} sales";
        ConfirmedEmpty.Text = _confirmedTab
            ? "No confirmed sales yet. Confirmed sales appear here and on the Invoices page."
            : "No sales confirmed today yet. Confirmed sales appear here and on the Invoices page.";
        ConfirmedEmpty.Visibility = n == 0 ? Visibility.Visible : Visibility.Collapsed;

        // All: under the table, when there is something to show. Confirmed today: the whole card.
        bool show = _confirmedTab || (n > 0 && _invoice.FilterStatus is null);
        ConfirmedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DockPanel.SetDock(ConfirmedPanel, _confirmedTab ? Dock.Top : Dock.Bottom);
        // A real height on the tab, not infinity: a list measured without a limit builds every row.
        ConfirmedList.MaxHeight = _confirmedTab && ConfirmedPanel.Parent is FrameworkElement card && card.ActualHeight > 0
            ? Math.Max(240, card.ActualHeight - 140) : 150;
    }

    private async void ConfirmedOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string no && no.Length > 0)
            await ShowPostedInvoicesAsync([no]);
    }

    /// The row's ⋯ button opens its menu on a plain click.
    private void RowMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } b)
        {
            // PINNED TO THIS ROW. A menu opened from code does not reliably inherit its row's data,
            // and a MenuItem whose Tag is not a line falls through ActOn to the header's scope --
            // "Confirm this line" would then confirm every line. Set it before the items bind.
            menu.DataContext = b.DataContext;
            menu.PlacementTarget = b;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    /// Ready first, then drafts, the New row last; inside a group, the order the lines were typed.
    private sealed class StatusThenTyped(InvoiceEntry entry) : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (x is not SaleLine a || y is not SaleLine b) return 0;
            int byStatus = a.StatusOrder.CompareTo(b.StatusOrder);
            if (byStatus != 0) return byStatus;
            if (a.IsConfirmedSale) return IndexIn(entry.ConfirmedLines, a).CompareTo(IndexIn(entry.ConfirmedLines, b));
            return entry.Lines.IndexOf(b).CompareTo(entry.Lines.IndexOf(a));     // newest first (Nov 2026)
        }

        private static int IndexIn(IReadOnlyList<SaleLine> list, SaleLine line)
        {
            for (int i = 0; i < list.Count; i++) if (ReferenceEquals(list[i], line)) return i;
            return -1;
        }
    }

    /// Groups the table by status. Not live: see RegroupIfStale.
    private static void ApplyGrouping(InvoiceEntry entry)
    {
        if (CollectionViewSource.GetDefaultView(entry.VisibleLines) is not ListCollectionView view) return;
        // No group headings (Nov 2026, on request): the order alone says it -- New, Fix, Ready, Confirmed.
        view.GroupDescriptions.Clear();
        view.CustomSort = new StatusThenTyped(entry);
    }

    private object? _lastRowItem;

    /// Moving to another row lets a line that changed status move to its new group -- never while
    /// the caret is still in it, so typing is never interrupted by a row jumping away.
    private void Grid_CurrentCellChanged(object? sender, EventArgs e)
    {
        var item = Grid.CurrentItem;
        if (ReferenceEquals(item, _lastRowItem)) return;
        _lastRowItem = item;
        RegroupIfStale();
    }

    private void RegroupIfStale()
    {
        if (CollectionViewSource.GetDefaultView(_invoice.VisibleLines) is not ListCollectionView view) return;
        // Out of order once a line's status has moved: a later row with a lower status order.
        var rows = view.OfType<SaleLine>().ToList();
        bool stale = rows.Zip(rows.Skip(1)).Any(p => p.First.StatusOrder > p.Second.StatusOrder);
        if (!stale) return;

        Dispatcher.BeginInvoke(() =>
        {
            var cell = Grid.CurrentCell;
            if (Grid.IsKeyboardFocusWithin) Grid.CommitEdit(DataGridEditingUnit.Row, true);
            view.Refresh();
            if (cell.Item is not null && cell.Column is not null && view.Contains(cell.Item))
                Grid.CurrentCell = new DataGridCellInfo(cell.Item, cell.Column);
            RefreshActionStates();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// "Go to missing detail": the first Draft or Fix line, and the caret in the cell it is missing -- Size,
    /// Grade, Wt ct, Sel ct or Price/ct -- or Deal Details when what it lacks is the buyer or terms.
    /// </summary>
    private void FinishDraft_Click(object sender, RoutedEventArgs e)
    {
        var line = _invoice.RealLines.FirstOrDefault(l => l.EntryStatus == "Fix")
                ?? _invoice.RealLines.FirstOrDefault(l => l.EntryStatus == "Draft");
        if (line is null) return;

        if (line.Error is null && line.DealProblem is not null)
        {
            EditDeal_Click(new FrameworkElement { Tag = line }, e);    // the buyer or the terms
            return;
        }

        // View Draft (Nov 2026): only the lines still to fix, as the Fix tab shows them.
        TabDraft.IsChecked = true;
        EntryTab_Click(TabDraft, e);

        string reason = line.StatusReason ?? "";
        int column = Col(line.MissingSize ? "Size"
                   : line.MissingGrade ? "Grade"
                   : line.MissingWeight || reason.Contains("Weight") ? "Weight ct"
                   : reason.Contains("Selection") || reason.Contains("selection") ? "Selection"
                   : reason.Contains("Price") ? "Price"
                   : "Size");
        if (!_invoice.FilteredLines.Contains(line)) _invoice.ClearFilters();
        int at = _invoice.FilteredLines.ToList().IndexOf(line);
        if (at >= 0) _invoice.Page = at / _invoice.PageSize;
        ShowRow(line);
        Grid.CurrentCell = new DataGridCellInfo(line, Grid.Columns[column]);
        Grid.Focus();
        if (Grid.Columns[column] is DataGridTextColumn) Grid.BeginEdit();
    }

    // ── Edit sale, Save as Draft, View Draft, imported sales (Nov 2026) ─────────────────────

    /// Confirmed sale lines for the table (imported and typed here), or null until read.
    private List<SaleLine>? _importedSales;

    /// Confirmed lines taken off the table with Remove, this session (sales_line ids).
    private readonly HashSet<long> _hiddenConfirmed = [];

    /// <summary>
    /// Reads the imported (MIG-) sales and shows them at the end of the Invoice lines table as
    /// Confirmed, Entry Type "Imported Sale". Display only: they are never on the entry itself.
    /// </summary>
    private async Task LoadImportedSalesAsync()
    {
        var rows = await Read(Repo.PostedSalesLinesAsync);
        if (rows is null) return;

        var invoices = (_invoices ?? []).ToDictionary(i => i.InvoiceId);
        var lines = rows.Where(r => !_hiddenConfirmed.Contains(r.LineId))
                        .Select(r => ConfirmedLine(r, invoices.GetValueOrDefault(r.InvoiceId)))
                        .ToList();

        _importedSales = lines;
        _invoice.SetConfirmedLines(lines);
        ApplyGrouping(_invoice);
        ShowProgressSummary();
        RefreshActionStates();                // the Print memo count includes them
    }

    /// <summary>
    /// One posted line as a confirmed row. The broker and terms come from its invoice (Dec 2026):
    /// without them every confirmed row read "No broker", and an Edit saved from that would have
    /// taken the broker off the invoice.
    /// </summary>
    private SaleLine ConfirmedLine(VSalesLine r, VInvoice? inv)
    {
        var line = new SaleLine
        {
            IsPosted = true,
            IsImported = Repo.IsImported(r.InvoiceNo),
            SourceInvoiceNo = r.InvoiceNo,
            SourceInvoiceId = r.InvoiceId,
            SourceLineId = r.LineId,
            Grade = Catalogue.Grades.FirstOrDefault(g => g.GradeId == r.GradeId),
            Size = Catalogue.AllSizes.FirstOrDefault(z => z.SizeId == r.SizeId),
            GrossWeightCt = r.GrossWeightCt,
            SelectionCt = r.SelectionCt,
            PricePerCt = r.PricePerCt,
            ExRate = r.ExRate == 0 ? 1 : r.ExRate,
            Less1Pct = r.Less1Pct,
            Less2Pct = r.Less2Pct,
            Remark = r.Remark,
            // No id: a name typed on that invoice only (0064), kept as typed.
            DealBuyer = r.BuyerId is { } buyerId
                        ? _invoice.Buyers.FirstOrDefault(b => b.Id == buyerId) ?? new PartyRef(buyerId, inv?.BuyerName ?? "Imported buyer")
                        : PartyRef.Typed(inv?.BuyerName ?? "Imported buyer"),
            DealBroker = inv?.BrokerId is { } brokerId
                        ? _invoice.Brokers.FirstOrDefault(b => b.Id == brokerId) ?? new PartyRef(brokerId, inv.BrokerName ?? "Broker")
                        : inv?.BrokerName is { Length: > 0 } typedBroker ? PartyRef.Typed(typedBroker) : null,
            DealBrokerPct = r.BrokerPct,
            DealTermsDays = inv?.TermsDays ?? 0,
            DealDocType = inv?.DocType ?? "BILL",
        };
        line.SetInvoiceDate(r.InvoiceDate.ToDateTime(TimeOnly.MinValue));
        line.UseStoredFigures(r.RejectionCt, r.Amount);
        return line;
    }

    private static DraftLine ToDraftLine(SaleLine l) =>
        new(l.Grade!.GradeId, l.Size!.SizeId, l.GrossWeightCt, l.SelectionCt,
            l.PricePerCt, l.ExRate == 0 ? 1 : l.ExRate, l.Less1Pct, l.Less2Pct, l.Remark);

    private static DraftLine ToDraftLine(VSalesLine l) =>
        new(l.GradeId, l.SizeId, l.GrossWeightCt, l.SelectionCt,
            l.PricePerCt, l.ExRate == 0 ? 1 : l.ExRate, l.Less1Pct, l.Less2Pct, l.Remark);

    /// <summary>
    /// Saves a change to a CONFIRMED sale from its row's Edit / Remark / Remove (Dec 2026), through
    /// the same database steps Update invoice and Cancel invoice use: edit_posted_invoice gives the
    /// stock back, rewrites the lines and posts them again in one transaction; no lines left means
    /// cancel_invoice. No stock rule is new here. <paramref name="deal"/> is the edited header, or
    /// null to keep the invoice's own. Returns true when the database took it.
    /// </summary>
    private async Task<bool> SaveConfirmedAsync(long invoiceId, IReadOnlyList<DraftLine> lines,
                                                SaleLine? deal, string reason)
    {
        var inv = await Read(() => Repo.InvoiceAsync(invoiceId));
        if (inv is null) { Refuse("That invoice could not be read. Press Refresh and try again."); return false; }
        if (inv.Status != InvoiceStatus.POSTED)
        { Refuse($"{inv.InvoiceNo} is {inv.Status.ToLowerInvariant()}, not confirmed. Press Refresh."); return false; }

        string? failure;
        if (lines.Count == 0)
        {
            failure = await Repo.CancelAsync(invoiceId, reason);
        }
        else
        {
            if (Catalogue.BaseCurrencyId == 0) { Say("No INR row in the currency table — an invoice cannot be priced without it"); return false; }
            var draft = new DraftInvoice(
                invoiceId, Guid.NewGuid(),
                deal is null ? inv.InvoiceDate : DateOnly.FromDateTime(deal.DealDate),
                deal?.DealBuyer is { } buyer ? buyer.StoredId : inv.BuyerId,
                deal is null ? inv.BrokerId : deal.DealBroker?.StoredId,
                deal?.DealBrokerPct ?? inv.BrokerPct,
                deal?.DealTermsDays ?? inv.TermsDays,
                deal?.DealDocType ?? inv.DocType,
                Catalogue.BaseCurrencyId, lines.ToList(),
                // 0064: the typed names travel with the ids; an invoice's own is kept when untouched.
                deal?.DealBuyer is { } typedBuyer ? typedBuyer.StoredText : inv.BuyerId is null ? inv.BuyerName : null,
                deal is null ? (inv.BrokerId is null ? inv.BrokerName : null) : deal.DealBroker?.StoredText);
            failure = (await Repo.EditPostedAsync(draft, reason)).Failure;
        }

        if (failure is not null)
        {
            AppDialog.Refused(this,
                title: "Change refused",
                headline: $"{inv.InvoiceNo} and its stock are exactly as they were",
                subhead: inv.BuyerName,
                facts: [],
                listTitle: "What the database said",
                bullets: [Friendly.Message(failure)],
                note: "Nothing was written. The change is one transaction.");
            Say(failure, popup: false);
            return false;
        }

        await LoadInvoicesAsync();
        await LoadImportedSalesAsync();
        return true;
    }

    /// <summary>
    /// Remove on a CONFIRMED row, as on a Ready one (Dec 2026): the line comes off its invoice and
    /// its stock goes back. The invoice's last line cancels the invoice. Asked first.
    /// </summary>
    private async Task RemoveConfirmedAsync(SaleLine line)
    {
        var current = await Read(() => Repo.LinesAsync(line.SourceInvoiceId));
        if (current is null) return;
        var rest = current.Where(l => l.LineId != line.SourceLineId).ToList();
        string what = $"{line.Grade?.ShortName ?? "line"} · {line.GrossWeightCt:N2} ct";

        if (!AppDialog.Confirm(this, title: "Remove line",
                headline: $"Remove {what} from {line.SourceInvoiceNo}?",
                subhead: line.DealBuyerName,
                facts: [("Invoice", line.SourceInvoiceNo ?? "—"), ("Amount", Money.Exact(line.Amount))],
                emphasis: rest.Count == 0
                    ? "This is the invoice's only line, so the invoice is cancelled. Its stock goes back."
                    : "The line comes off this confirmed invoice and its stock goes back.",
                listTitle: null, bullets: null,
                primaryText: "Remove", secondaryText: "Keep"))
            return;

        if (await SaveConfirmedAsync(line.SourceInvoiceId, rest.Select(ToDraftLine).ToList(), null,
                                     $"Line removed from Sales entry ({what})"))
            Say(rest.Count == 0 ? $"{line.SourceInvoiceNo} cancelled · stock returned"
                                : $"Line removed from {line.SourceInvoiceNo} · stock returned", ok: true);
    }

    /// <summary>
    /// Edit on a CONFIRMED row (Dec 2026): the whole invoice in the Edit sale window, as on a Ready
    /// row, read fresh from the database so a row hidden from this table is not lost. Save rewrites
    /// the invoice and its stock in one step. No Save as Draft here: the sale is already posted.
    /// </summary>
    private async Task EditConfirmedAsync(SaleLine line)
    {
        var rows = await Read(() => Repo.LinesAsync(line.SourceInvoiceId));
        var inv = await Read(() => Repo.InvoiceAsync(line.SourceInvoiceId));
        if (rows is null || inv is null || rows.Count == 0)
        { Refuse("That invoice could not be read. Press Refresh and try again."); return; }
        var deal = rows.Select(r => ConfirmedLine(r, inv)).ToList();
        if (deal.Any(l => l.Grade is null || l.Size is null))
        { Refuse($"{inv.InvoiceNo} names a grade or size the catalogue no longer has. Restore it on Master data first."); return; }

        var dialog = new AddSaleDialog(_invoice, _ => { }, null, deal,
                                       title: $"Edit confirmed sale · {inv.InvoiceNo}", primaryText: "Save changes")
                     { Owner = this };
        dialog.ShowDialog();
        if (dialog.EditResult is not { Count: > 0 } result) return;

        if (await SaveConfirmedAsync(inv.InvoiceId, result.Select(r => ToDraftLine(r.Line)).ToList(),
                                     result[0].Line, "Edited from Sales entry"))
            Say($"{inv.InvoiceNo} updated · stock rewritten to match", ok: true);
    }

    /// Remark on a CONFIRMED row, saved onto that posted line (Dec 2026).
    private async Task SaveConfirmedRemarkAsync(SaleLine line, string? remark)
    {
        var current = await Read(() => Repo.LinesAsync(line.SourceInvoiceId));
        if (current is null) return;
        var lines = current.Select(l => l.LineId == line.SourceLineId
                                        ? ToDraftLine(l) with { Remark = remark }
                                        : ToDraftLine(l)).ToList();
        if (await SaveConfirmedAsync(line.SourceInvoiceId, lines, null, "Remark changed from Sales entry"))
            Say(remark is null ? "Remark removed" : "Remark saved", ok: true, popup: false);
    }

    /// An imported row is read-only: no cell of it ever goes into edit.
    private void Grid_BeginningEdit(object? sender, DataGridBeginningEditEventArgs e)
    {
        if (e.Row.Item is SaleLine { IsConfirmedSale: true }) e.Cancel = true;
    }

    /// <summary>
    /// Save as Draft, from Add sale or Edit sale: the deal and its lines become a draft memo in the
    /// database (sales_invoice status DRAFT, the same row Ctrl+S has always saved). No stock moves
    /// and nothing is held. Returns why it failed, or null.
    /// </summary>
    private async Task<string?> SaveDealDraftAsync(SaleLine deal, IReadOnlyList<SaleLine> lines) =>
        await SaveDealDraftAsync(deal, lines, null);

    /// The same, writing over an existing draft memo when invoiceId is given (Edit draft).
    private async Task<string?> SaveDealDraftAsync(SaleLine deal, IReadOnlyList<SaleLine> lines, long? invoiceId)
    {
        if (Catalogue.BaseCurrencyId == 0) return "No INR row in the currency table — a draft cannot be priced without it.";
        if (deal.DealBuyer is null) return "Pick a buyer.";

        var draft = new DraftInvoice(
            invoiceId, Guid.CreateVersion7(), DateOnly.FromDateTime(deal.DealDate),
            deal.DealBuyer.StoredId, deal.DealBroker?.StoredId, deal.DealBrokerPct,
            Math.Max(deal.DealTermsDays, 0), deal.DealDocType, Catalogue.BaseCurrencyId,
            lines.Select(l => new DraftLine(
                l.Grade!.GradeId, l.Size!.SizeId, l.GrossWeightCt, l.SelectionCt,
                l.PricePerCt, l.ExRate, l.Less1Pct, l.Less2Pct, l.Remark)).ToList(),
            deal.DealBuyer.StoredText, deal.DealBroker?.StoredText);
        try { await Repo.SaveDraftAsync(draft); }
        catch (Exception ex) { return ex.Message; }
        _ = LoadInvoicesAsync();                        // the Invoices page and View Draft see it
        return null;
    }

    private void SaidDraftSaved(string buyer)
    {
        Say($"Saved as draft for {buyer}", ok: true, popup: false);
        ShowEntryBanner($"Saved as draft — {buyer}",
            "It is under View Draft, not in this table, and holds no stock. Open View Draft and press Ready "
            + "when it should go on the invoice.");
    }

    /// <summary>
    /// Edit sale: the Add sale window, pre-filled with the whole deal this line belongs to -- every
    /// line on the table with the same buyer, broker, terms, type and date. Save writes the changes
    /// back onto those same lines (so their stock holds are corrected, not dropped and re-taken),
    /// adds the new rows and removes the ones taken out. Save as Draft moves the deal off the table
    /// into View Draft.
    /// </summary>
    private void EditSale_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SaleLine line) return;
        if (line.IsConfirmedSale) { _ = EditConfirmedAsync(line); return; }
        if (line.IsBlank) { AddLine_Click(sender, e); return; }
        Grid.CommitEdit();

        var deal = _invoice.RealLines.Where(l => l.DealKey == line.DealKey).ToList();
        var dialog = new AddSaleDialog(_invoice, AddLine, SaveDealDraftAsync, deal) { Owner = this };
        dialog.ShowDialog();

        if (dialog.SavedAsDraft)
        {
            foreach (var l in deal) _invoice.Lines.Remove(l);
            EnsureTypingRow();
            TickCountChanged();
            SaidDraftSaved(dialog.BuyerName);
            return;
        }
        if (dialog.EditResult is not { } result) return;

        foreach (var (edited, source) in result)
        {
            if (source is null) { AddLine(edited); continue; }
            ApplyFigures(edited, source);
            source.TakeDealFrom(edited);
        }
        foreach (var gone in deal.Except(result.Select(r => r.Source).OfType<SaleLine>()))
            _invoice.Lines.Remove(gone);

        EnsureTypingRow();
        _invoice.Recalculate();
        TickCountChanged();
        RefreshActionStates();
        RegroupIfStale();
        Say($"Sale for {dialog.BuyerName} saved · {result.Count} line(s)", ok: true, popup: false);
        ShowEntryBanner($"Sale saved — {dialog.BuyerName}", $"{result.Count} line(s) updated in the table below.");
    }

    /// <summary>
    /// View Draft: the draft memos, and Ready for the chosen ones. Each one's lines are read and
    /// checked against the catalogue first, the draft is removed from the database, and only then do
    /// its lines go into the table, where they hold stock like any other line. A draft that cannot
    /// be read or removed is left exactly where it was, and nothing of it reaches the table.
    /// </summary>
    private async void ViewDrafts_Click(object sender, RoutedEventArgs e)
    {
        using (Busy(ViewDraft, "Loading…", ViewDraft))
            await LoadInvoicesAsync();
        var drafts = (_invoices ?? [])
            .Where(i => i.Status == InvoiceStatus.DRAFT && i.LineCount > 0 && !Repo.IsImported(i.InvoiceNo))
            .OrderByDescending(i => i.InvoiceDate).ThenByDescending(i => i.InvoiceId)
            .ToList();

        var dialog = new ViewDraftDialog(drafts) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        // EDIT: the draft in the Add sale layout. Save as Draft writes over the same draft; the main
        // button moves it into the table exactly as Ready does. Back to the list afterwards.
        if (dialog.EditRequested is { } toEdit)
        {
            await EditDraftAsync(toEdit);
            ViewDrafts_Click(sender, e);
            return;
        }

        int moved = 0, lines = 0;
        var refused = new List<string>();
        using (Busy(ViewDraft, "Moving…", ViewDraft, AddLineButton, Post))
        {
            foreach (var inv in dialog.Chosen)
            {
                var stored = await Read(() => Repo.LinesAsync(inv.InvoiceId));
                if (stored is null) { refused.Add($"{inv.BuyerName}: could not be read"); continue; }

                var built = BuildDraft(inv, stored, _invoice.Buyers, _invoice.Brokers,
                                       Catalogue.Grades, Catalogue.AllSizes, out var unresolved);
                if (unresolved.Count > 0)
                {
                    refused.Add($"{inv.BuyerName}: {unresolved.Count} line(s) name a grade or size the catalogue no longer has");
                    continue;
                }

                try { await Repo.DeleteDraftAsync(inv.InvoiceId); }
                catch (Exception ex) { refused.Add($"{inv.BuyerName}: {ex.Message}"); continue; }

                foreach (var l in built.RealLines)
                {
                    var line = new SaleLine();
                    ApplyFigures(l, line);
                    line.TakeDealFrom(l);
                    AddLine(line);
                    lines++;
                }
                moved++;
            }
        }

        EnsureTypingRow();
        TickCountChanged();
        RegroupIfStale();
        _ = LoadInvoicesAsync();
        if (moved > 0)
            ShowEntryBanner($"{moved} draft(s) marked Ready",
                $"{lines} line(s) are now in the table below, holding their stock. Press Confirm when the sale is final.");
        if (refused.Count > 0)
            AppDialog.Refused(this, title: "View Draft", headline: "Some drafts were not moved",
                subhead: null, facts: [], listTitle: "Left in View Draft", bullets: refused,
                note: "Nothing of these drafts was put in the table.");
    }

    /// <summary>
    /// One draft memo, opened in the Add sale layout (Nov 2026). Save as Draft updates it in place;
    /// "Ready — add to invoice" removes the draft and puts the edited lines in the table.
    /// </summary>
    private async Task EditDraftAsync(VInvoice inv)
    {
        var stored = await Read(() => Repo.LinesAsync(inv.InvoiceId));
        if (stored is null) return;
        var built = BuildDraft(inv, stored, _invoice.Buyers, _invoice.Brokers,
                               Catalogue.Grades, Catalogue.AllSizes, out var unresolved);
        if (unresolved.Count > 0)
        {
            AppDialog.Refused(this, title: "Edit draft", headline: "This draft cannot be opened",
                subhead: inv.BuyerName, facts: [], listTitle: "Lines naming a grade or size the catalogue no longer has",
                bullets: unresolved, note: "Restore them on Master data, then open the draft again. Nothing was changed.");
            return;
        }

        var editor = new AddSaleDialog(_invoice, AddLine,
            (deal, lines) => SaveDealDraftAsync(deal, lines, inv.InvoiceId), built.RealLines,
            title: "Edit draft", primaryText: "Ready \u2014 add to invoice") { Owner = this };
        editor.ShowDialog();

        if (editor.SavedAsDraft) { Say($"Draft for {editor.BuyerName} saved", ok: true, popup: false); return; }
        if (editor.EditResult is not { } result) return;

        try { await Repo.DeleteDraftAsync(inv.InvoiceId); }
        catch (Exception ex)
        {
            AppDialog.Refused(this, title: "Edit draft", headline: "The draft was not moved",
                subhead: inv.BuyerName, facts: [], listTitle: null, bullets: null,
                note: ex.Message + " Nothing was put in the table.");
            return;
        }
        foreach (var (line, _) in result) AddLine(line);
        EnsureTypingRow();
        TickCountChanged();
        RegroupIfStale();
        _ = LoadInvoicesAsync();
        ShowEntryBanner($"Draft marked Ready — {editor.BuyerName}",
            $"{result.Count} line(s) are now in the table below, holding their stock. Press Confirm when the sale is final.");
    }

    /// Asks before lines are taken off the entry, in the app's own dialog: its close button works
    /// (the Windows Yes/No box greys its X out). Nothing is sold; any held stock is released.
    private bool AskRemove(string headline) =>
        AppDialog.Confirm(this, title: "Remove line", headline: headline, subhead: null, facts: [],
            emphasis: "Nothing is sold. Any stock it is holding is released.",
            listTitle: null, bullets: null, primaryText: "Remove", secondaryText: "Keep");

    /// <summary>
    /// What the header Print memo prints, and what its label counts: the ticked rows -- typed and
    /// confirmed alike -- or, with nothing ticked, every Ready line and every Confirmed line.
    /// </summary>
    private List<SaleLine> PrintScope()
    {
        var ticked = _invoice.SelectedLines.Concat(_invoice.ConfirmedLines.Where(l => l.Selected)).ToList();
        if (ticked.Count > 0) return ticked;
        return _invoice.RealLines.Where(l => l.EntryStatus == "Added").Concat(_invoice.ConfirmedLines).ToList();
    }

    /// The (i) beside a line to fix: what is wrong, and where to change it.
    private void FixInfo_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SaleLine line) return;
        string what = $"{line.Grade?.ShortName ?? "No grade"} \u00D7 {(line.Size is { } z ? SizeNames.Short(z.Code) : "no size")}";
        AppDialog.Info(this, title: "Fix this line", headline: line.StatusReason ?? "This line is not complete.",
            subhead: what, facts: [], listTitle: null, bullets: null,
            note: "Change it in the table, or press Edit on the line. It is confirmed only once it reads Ready.");
    }

    /// Prints a posted invoice's memo: the same print as Print bill on the Invoices page.
    private async Task PrintConfirmedAsync(string? invoiceNo)
    {
        if (invoiceNo is null) return;
        if (_invoices.FirstOrDefault(i => i.InvoiceNo == invoiceNo) is not { } inv)
        {
            await LoadInvoicesAsync();
            inv = _invoices.FirstOrDefault(i => i.InvoiceNo == invoiceNo);
        }
        if (inv is null) { Refuse($"{invoiceNo} could not be found — press Refresh and try again"); return; }
        await PrintInvoiceAsync(inv);
    }

    private async Task PrintInvoiceAsync(VInvoice invoice)
    {
        var lines = await Read(() => Repo.LinesAsync(invoice.InvoiceId));
        if (lines is null) return;
        Say(Reports.PrintInvoice(invoice, lines) ?? "", ok: true);
    }

    /// The Print memo icon on an Invoices row.
    private async void PrintInvoiceRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is VInvoice inv) await PrintInvoiceAsync(inv);
    }

    /// The mouse press on that icon prints straight away and is marked handled, so the row is NOT
    /// selected. Selecting it opened the drawer, the grid narrowed, the icon slid out from under
    /// the pointer before the button released, and the Click never came: sometimes a print,
    /// sometimes only the drawer (Dec 2026). Keyboard Enter/Space still go through Click.
    private async void PrintInvoiceRow_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.Tag is VInvoice inv) await PrintInvoiceAsync(inv);
    }

    /// A table column by its heading, so inserting a column never moves where the caret lands.
    private int Col(string header) =>
        Math.Max(0, Grid.Columns.ToList().FindIndex(c => c.Header?.ToString() == header));

    private void SumReady_Click(object sender, RoutedEventArgs e) => JumpToStatus("Added");
    private void SumDraft_Click(object sender, RoutedEventArgs e) => JumpToStatus("Draft");
    private void SumFix_Click(object sender, RoutedEventArgs e) => JumpToStatus("Fix");

    /// The first line with this status, on screen with the caret in its Size cell.
    private void JumpToStatus(string status)
    {
        var line = _invoice.RealLines.FirstOrDefault(l => l.EntryStatus == status);
        if (line is null) return;
        if (!_invoice.FilteredLines.Contains(line)) _invoice.ClearFilters();
        int at = _invoice.FilteredLines.ToList().IndexOf(line);
        if (at >= 0) _invoice.Page = at / _invoice.PageSize;
        ShowRow(line);
        Grid.CurrentCell = new DataGridCellInfo(line, Grid.Columns[Col("Size")]);
        Grid.Focus();
    }

    /// <summary>Print memo and Confirm sale: shown once there is a line, labelled with what they act on.</summary>
    private void ShowHeaderActions()
    {
        if (SaveDraft is null || Post is null) return;

        int all = _invoice.RealLines.Count;
        int ticked = _invoice.SelectedLines.Count;
        var shown = all > 0 ? Visibility.Visible : Visibility.Collapsed;
        Post.Visibility = shown;

        string rows = ticked > 0 ? (ticked == 1 ? "1 ticked line" : $"{ticked} ticked lines")
                                 : (all == 1 ? "1 line" : $"all {all} lines");

        // PRINT MEMO (Nov 2026): what it will print. Ticked rows (typed and confirmed), or with none
        // ticked every Ready and Confirmed line -- the same set PrintScope hands the printer.
        int printable = PrintScope().Count;
        int tickedAny = ticked + _invoice.ConfirmedLines.Count(l => l.Selected);
        SaveDraft.Visibility = printable > 0 || tickedAny > 0 ? Visibility.Visible : Visibility.Collapsed;
        // A count only once something is ticked (Nov 2026): "Print memo · 2 lines".
        SaveDraftLabel.Text = tickedAny > 0
            ? $"Print memo · {tickedAny} {(tickedAny == 1 ? "line" : "lines")}"
            : "Print memo";

        // ONE CONFIRM (Nov 2026). Its label is what it will post: the ticked lines; or every line
        // when all are ready; or, when some are still drafts, just the ready ones -- drafts are never
        // confirmed and stay here. ReadyOnlyScope decides the same thing when it is pressed.
        int ready = _invoice.RealLines.Count(l => l.EntryStatus == "Added");
        PostLabel.Text = ticked > 0
            ? $"Confirm sale · {ticked} {(ticked == 1 ? "line" : "lines")}"
            : "Confirm sale";

        // ONE MAIN BUTTON AT A TIME. Add sale is the step on an empty screen; once there are lines
        // the next step is Confirm sale, so Add sale steps back to a plain button.
        if (AddLineButton is not null)
            AddLineButton.Style = (Style)FindResource(all > 0 ? "DashButton" : "AppPrimaryButton");

        // The line filters only earn their room on a long entry -- or while one is in use, so a
        // filter can never be hidden while it is hiding rows.
        if (LineFilterBar is not null)
            LineFilterBar.Visibility = all >= 6 || _invoice.AnyFilter ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshActionStates()
    {
        ShowHeaderActions();

        // Never mid-operation: Busy() disabled these deliberately and re-enables them itself on
        // release. Re-enabling here would put a live Confirm sale under a running post.
        if (_inFlight > 0) return;

        // The button's OWN description is what it says when it can act. Replacing that with a
        // reason permanently would trade an explanation of what the button does for an explanation
        // of why it cannot -- useful while disabled, wrong the moment it is live again. Captured
        // once from the markup and put back.
        _moveTip ??= MoveToStock.ToolTip;
        _postTip ??= Post.ToolTip;

        // The reason is APPENDED, never substituted. A tooltip that says only why a button is
        // refusing has stopped teaching what the button is for -- and that description is the only
        // place some of these are explained. Both, on two lines: what it does, then what is in the
        // way.
        // A blank line between the two, built from Environment.NewLine rather than an escape: a
        // literal newline in this file is one bad edit away from ending the string early.
        string gap = Environment.NewLine + Environment.NewLine;

        // THE SAME PREDICATE MoveToStock_Click ITSELF USES. One gate, two doors -- the pattern
        // Confirm sale already follows two blocks below, so pressing a button and looking at a
        // button can never disagree about whether it may act.
        //
        // It read _held.Count > 0, and that is the bug. _held is a CLIENT-SIDE CACHE that is only
        // ever written after Repo.ReserveLineAsync returns success (HoldLineAsync). Every path
        // that fails to reserve returns early and leaves it empty -- a workspace that has not had
        // 0043 applied and so has no reserve_line, a desk that is offline, an RLS refusal -- and
        // once empty there was no route back to enabled for the rest of the session. The button
        // sat dead with a tooltip blaming the desk ("this entry is holding no carats") for a round
        // trip that had failed silently.
        //
        // The handler never agreed with it anyway: it builds its buckets from the LINES and
        // refuses on buckets.Count == 0, so a hold that never landed was never what decided
        // whether the press could do anything. The release it performs is keyed on the DATABASE,
        // not on this cache -- release_entry deletes only the rows this entry holds, so pressing
        // with nothing held returns nothing and says so, which is honest and costs one call.
        var reachable = MoveToStockBuckets();
        MoveToStock.IsEnabled = reachable.Count > 0;
        MoveToStock.ToolTip = reachable.Count > 0
            ? _moveTip
            : _moveTip + gap + "Nothing to look up: no line on this entry has a grade and a size yet.";

        // Validate() is the FIRST of Problems(), and Problems() reads the whole invoice: the buyer,
        // the terms, the broker percentage, and EVERY real line -- deliberately not just the first
        // faulty one. So this answers for the invoice as a whole however many lines are on it.
        // ConfirmProblems, not Problems: this button confirms a SALE, which carries the minimum
        // line count on top of everything else. Print memo and the Update modal keep using
        // Problems() and are unaffected.
        // Over what the button will actually act on (HeaderScope), so the chip never asks for a
        // tick that is no longer required. Null on an empty entry, which says "needs a line".
        var scope = HeaderScope();
        var problems = _invoice.ConfirmProblems(scope.Count > 0 ? scope : null);
        string? why = problems.FirstOrDefault();

        // ALWAYS LIVE, on the desk's word. Disabling it was the wrong call: the button went dead
        // with the reason four inches away in a chip, and a dead button reads as a broken screen
        // rather than as an invoice that is not ready. Pressing it still refuses -- ReadyToConfirm
        // runs the same ConfirmProblems() this reads, so nothing posts and no stock moves -- and
        // the refusal lands under the field at fault, which is where it can be acted on.
        Post.IsEnabled = true;
        if (why is null) Post.ToolTip = _postTip;
        else
        {
            string detail = problems.Count == 1
                ? "Not yet: " + why
                : $"Not yet ({problems.Count} to fix):" + Environment.NewLine
                  + string.Join(Environment.NewLine, problems.Select(x => "  " + x));
            Post.ToolTip = _postTip + gap + detail;
        }

        // And in the open, not only on hover. See BlockChip in the markup.
        if (BlockChip is not null)
        {
            // Not on an untouched screen: "An invoice needs at least one line" greeted the desk
            // before anything had been typed, a warning for not having started. The empty-state
            // hint already says what to do; the chip speaks once there is a line to be wrong.
            bool started = _invoice.LineCount > 0;
            // Replaced by the one Next message under the heading (Nov 2026); kept, collapsed.
            BlockChip.Visibility = Visibility.Collapsed;

            // A GUIDE in the header, progress per line (Nov 2026). One bar cannot show line 1 ready
            // and line 2 a draft at the same time, so the strip no longer lights up; the summary
            // and the Next line under Invoice lines say where each line is and what to do.
            SetEntryStep(0);
            ShowProgressSummary();
            BlockChipText.Text = problems.Count > 1 ? $"{why} (+{problems.Count - 1} more)" : why ?? "";
        }
    }

    /// <summary>
    /// True once RestoreEntryAsync has run -- whether it found an entry or not. Until then the
    /// screen holds a fresh blank entry that must never be written over the stored one. See the
    /// Closing handler in the constructor.
    /// </summary>
    private bool _entryRestored;

    /// The workspace this window's entry was typed in. Fixed at construction, because Db.Active is
    /// not: the sign-in after an idle timeout can land on the OTHER project, and the window then
    /// restarts -- saving on its way out. EntryStore names the file by Db.Active, so that save wrote
    /// Demo's entry over Priya's file: Priya's own entry lost its holds for good, and the restart
    /// re-held Demo's grade and size ids against Priya's catalogue, where they mean other buckets.
    private readonly string _entryWorkspace = Db.Active.Ref;

    private void SaveEntry()
    {
        // Another workspace's file is never this entry's to write. See _entryWorkspace.
        if (Db.Active.Ref != _entryWorkspace) return;

        var e = _invoice;
        EntryStore.Save(new EntryStore.StoredEntry(
            e.ClientRef, e.InvoiceDate, e.Buyer, e.Broker, e.BrokerPct, e.TermsDays, e.DocType,
            // Blank rows are not saved. The opening row is scaffolding, not work, and a file holding
            // only scaffolding would restore a screen indistinguishable from a fresh one.
            [.. e.Lines.Where(l => !l.IsBlank).Select(l => new EntryStore.StoredLine(
                l.LineKey, l.Grade?.GradeId, l.Size?.SizeId, l.GrossWeightCt, l.SelectionCt,
                l.PricePerCt, l.ExRate, l.Less1Pct, l.Less2Pct, l.Remark,
                // The line's own deal. An entry that wrote two invoices before it was closed has
                // to come back writing two, or the row that differed silently joins the other.
                l.DealBuyer?.Id, l.DealBroker?.Id, l.DealBrokerPct, l.DealTermsDays, l.DealDocType,
                l.DealDate, l.DealBuyer?.StoredText, l.DealBroker?.StoredText))]));
    }

    /// <summary>
    /// Puts back the Sales entry the app was closed on, and re-states its holds.
    ///
    /// RE-STATING IS NOT RE-RESERVING. reserve_line upserts on (client_ref, line_key); the restored
    /// entry carries the same pair, so each call corrects the hold that is already there. That is
    /// what makes it safe to send them rather than trusting the file: if the app died between a
    /// keystroke and its round trip, this is the pass that repairs it.
    ///
    /// Called after the catalogue and the buyer list have loaded, because a stored line names a
    /// grade and a size by id and there is nothing to resolve them against until then.
    /// </summary>
    private async Task RestoreEntryAsync()
    {
        // Set FIRST, and on both paths: nothing to restore is a settled state too, and the window
        // may be saved on close from here on either way.
        _entryRestored = true;

        if (EntryStore.Load() is not { } stored) return;

        var leaving = _invoice;
        var entry = new InvoiceEntry { ClientRef = stored.ClientRef };
        foreach (var b in leaving.Buyers) entry.Buyers.Add(b);
        foreach (var b in leaving.Brokers) entry.Brokers.Add(b);

        entry.InvoiceDate = stored.InvoiceDate;
        entry.BrokerPct   = stored.BrokerPct;
        entry.TermsDays   = stored.TermsDays;
        if (stored.DocType is { Length: > 0 } doc) entry.DocType = doc;
        entry.SelectedBuyer  = entry.Buyers.FirstOrDefault(p => p.Name == stored.Buyer);
        entry.SelectedBroker = entry.Brokers.FirstOrDefault(p => p.Name == stored.Broker);
        entry.Buyer  = stored.Buyer;
        entry.Broker = stored.Broker;

        entry.Lines.Clear();                                   // drop the constructor's opening row
        var storedDates = new List<(SaleLine Line, DateTime Date)>();
        foreach (var l in stored.Lines)
        {
            // The DEAL is set in the initialiser too, so the line already carries it by the time
            // it joins the collection -- OnLinesChanged fills a buyer-less line from the row above
            // or from the header, and a restored line must keep its own rather than be repaired
            // into somebody else's.
            //
            // By id, resolved against the loaded party lists. A file written before the deal moved
            // onto the line carries no ids at all, and those lines fall back to the header exactly
            // as they did -- so an entry saved by the previous build still restores.
            entry.Lines.Add(new SaleLine
            {
                LineKey        = l.LineKey,
                // A typed name (0064) is stored with id 0 and its text.
                DealBuyer      = l.BuyerName is { Length: > 0 } bn ? PartyRef.Typed(bn)
                               : l.BuyerId is { } bid ? entry.Buyers.FirstOrDefault(p => p.Id == bid) : null,
                DealBroker     = l.BrokerName is { Length: > 0 } rn ? PartyRef.Typed(rn)
                               : l.BrokerId is { } rid ? entry.Brokers.FirstOrDefault(p => p.Id == rid) : null,
                DealBrokerPct  = l.DealBrokerPct,
                DealTermsDays  = l.DealTermsDays,
                DealDocType    = l.DealDocType ?? "BILL",
                Grade          = Catalogue.Grades.FirstOrDefault(g => g.GradeId == l.GradeId),
                Size           = Catalogue.AllSizes.FirstOrDefault(z => z.SizeId == l.SizeId),
                GrossWeightCt  = l.GrossWeightCt,
                SelectionCt    = l.SelectionCt,
                PricePerCt     = l.PricePerCt,
                ExRate         = l.ExRate,
                Less1Pct       = l.Less1Pct,
                Less2Pct       = l.Less2Pct,
                Remark         = l.Remark,
            });
            if (l.DealDate is { } kept) storedDates.Add((entry.Lines[^1], kept));
        }
        // AFTER the adds: adding a line stamps it with the entry's date, which would undo an edit.
        foreach (var (line, date) in storedDates) line.SetInvoiceDate(date);
        // NO SPARE ROW ON A RESTORED ENTRY, on request. An entry that comes back with two lines
        // came back with two lines; a third, blank, added by the app read as the app having added
        // a line nobody asked for -- and it is Add line's job to add one. Enter at the end of the
        // last row still appends, exactly as it does while typing.
        //
        // Only when the file held nothing at all does one go in, because a grid with no rows has
        // nowhere to start typing and no way to get a row except the button.
        EnsureTypingRow(entry);   // the New row at the bottom, here as on a fresh entry

        _invoice = entry;
        WatchHolds(leaving, _invoice);
        DataContext = _invoice;

        // Every restored line MAY be holding in the database from the last session, so it is marked
        // as held before the repair pass. Without this a re-hold that failed (offline, or the shelf
        // shrank meanwhile) left the old row in stock_reservation with nothing here knowing about it:
        // removing the line skipped the release, and confirming it posted the SALE while the hold
        // stayed -- the same carats out twice. (0,0,0) never equals a real bucket, so the pass below
        // still sends every line, and it adds nothing to the held-carats chip.
        foreach (var line in _invoice.Lines) _held[line.LineKey] = (0, 0, 0m);

        // See the summary: this is the repair pass, and the unique key is what makes it cost
        // nothing when there was nothing to repair.
        foreach (var line in _invoice.Lines) await HoldLineAsync(line);

        // No box: this fires while the window is still opening, and a modal over a half-drawn
        // screen is not a confirmation of anything the desk just did.
        Say($"Picked up where you left off — {_invoice.RealLines.Count} line(s) still holding stock",
            ok: true, popup: false);
    }

    // async void, and deliberately: these are event handlers on a view model, there is no caller to
    // await them, and the work must not block the keystroke that raised it. Both callees swallow
    // their own failures into the status bar rather than throwing.
    private async void OnLineHoldChanged(SaleLine line) => await HoldLineAsync(line);
    private async void OnLineDropped(SaleLine line) => await DropLineAsync(line);



    /// The lines whose reservation is already what the line says, so an edit that changed nothing
    /// worth holding does not go back to the database. Keyed by LineKey, valued by what was sent.
    private readonly Dictionary<Guid, (long Grade, long Size, decimal Ct)> _held = [];

    /// One refusal box at a time. A line the shelf cannot cover is refused on every change to it,
    /// so without this a few keystrokes queue a stack of identical dialogs.
    private bool _refusalShowing;

    /// <summary>
    /// Holds this line's carats, or corrects the hold it already has.
    ///
    /// Called whenever a line changes. The database keys on (client_ref, line_key), so this is an
    /// UPDATE of the same hold rather than a second one -- correcting 10.00 to 1.00 leaves one
    /// reservation holding 1.00, which is what stops the bucket falling by 11.
    ///
    /// NOT awaited by the caller, and it must not be: this runs while somebody is typing, and a
    /// round trip between keystrokes would make the grid unusable. A refusal reaches the status
    /// bar; it does not interrupt.
    /// </summary>
    private async Task HoldLineAsync(SaleLine line)
    {
        if (line.Grade is not { } grade || line.Size is not { } size)
        {
            // Not a bucket yet. If this line was holding something under an earlier grade or size,
            // that hold has to go -- otherwise clearing the grade would strand the carats.
            await DropLineAsync(line);
            return;
        }

        // The SELECTION, not the gross: since 0055 only sold carats leave stock, so only they are
        // spoken for. Holding the rejected part too would show the bucket short by carats that stay.
        var want = (grade.GradeId, size.SizeId, line.SelectionCt);
        if (_held.TryGetValue(line.LineKey, out var have) && have == want) return;

        string? failure = await Repo.ReserveLineAsync(
            _invoice.ClientRef, line.LineKey, grade.GradeId, size.SizeId, line.SelectionCt);

        if (failure is not null)
        {
            // IN A BOX, not only along the bottom. This is the one refusal on this screen that
            // changes what the desk may do next -- "Insufficient stock for NO II x 1/6: required
            // 3.43 ct, available 0 ct" means the parcel cannot be sold, and the status strip sits
            // at the very bottom of a 900px window, a long way from the cell just typed. Read as a
            // line that quietly did not hold, which is exactly the silence 0053 set out to end.
            //
            // The bar FIRST and always, so the text is there to re-read after the box is gone.
            Say(failure, popup: false);

            // DEFERRED, because this arrives while the grid is committing the cell that caused it,
            // and a modal opened inside a commit re-enters the DataGrid. Background priority puts
            // it after the edit has landed.
            //
            // AND ONLY FOR A SHORTFALL. This was every failure, and that was wrong: ReserveLineAsync
            // also returns a message when the desk is offline, when RLS refuses, or when the
            // workspace has no reserve_line at all -- and none of those is a decision anybody can
            // act on mid-keystroke. Say's own comment says why making every refusal modal is a
            // mistake; a box that appears because the network blinked is exactly that mistake.
            //
            // The shortfall is different. It is a fact about the parcel, it will not clear itself,
            // and it changes what may be typed next. So the box is for that one message, named by
            // the text 0053 gives it, and everything else stays on the bar as before.
            bool shortfall = failure.Contains("Insufficient stock", StringComparison.OrdinalIgnoreCase);

            // AND ONE AT A TIME. A line that fails to hold keeps whatever _held already had, so the next
            // change to that line asks again and is refused again; without the guard a few
            // keystrokes would queue a stack of identical dialogs to click through.
            if (shortfall && !_refusalShowing)
            {
                _refusalShowing = true;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        try { ShowRefused(failure); }
                        finally { _refusalShowing = false; }
                    }));
            }
            return;
        }

        if (line.SelectionCt <= 0) _held.Remove(line.LineKey);
        else _held[line.LineKey] = want;

        SaveEntry();
        RefreshActionStates();

        ShowHeldOnEntry();
        RefreshStockIfShowing();
    }

    /// <summary>Gives one line's carats back. The row was removed, or emptied of its bucket.</summary>
    private async Task DropLineAsync(SaleLine line)
    {
        if (!_held.ContainsKey(line.LineKey)) return;      // it was holding nothing

        string? failure = await Repo.ReleaseLineAsync(_invoice.ClientRef, line.LineKey);
        if (failure is not null) { Say(failure); return; }

        // AFTER the round trip, never before. Forgetting the hold first meant a refused release
        // left the carats held in the database with nothing on this side that knew about them.
        _held.Remove(line.LineKey);
        SaveEntry();
        RefreshActionStates();

        ShowHeldOnEntry();
        RefreshStockIfShowing();
    }

    /// <summary>
    /// Gives back everything this entry holds. Move to stock, and starting a new invoice.
    ///
    /// It cannot return more than was taken -- the database deletes only the rows this entry
    /// holds -- so there is no figure here for this side to get wrong.
    /// </summary>
    private async Task<decimal> DropEntryAsync()
    {
        var (failure, returned, _) = await Repo.ReleaseEntryAsync(_invoice.ClientRef);
        if (failure is not null) { Say(failure); return 0m; }

        // ONLY once the database has actually let go. This ran first, and a release that was
        // refused -- offline, or a server error -- then left the carats held with the local record
        // of them already deleted: no file, no cache, no client_ref, and so no way back to them
        // from any screen. Keeping the record until the release succeeds means a failure is
        // retryable rather than permanent.
        _held.Clear();
        EntryStore.Clear();

        ShowHeldOnEntry();
        RefreshStockIfShowing();
        return returned;
    }

    /// The Stock page reads a balance that a reservation has just changed. Reloaded only when it
    /// is the page on screen: a round trip per keystroke to repaint a tab nobody is looking at is
    /// a cost with no reader.
    private void RefreshStockIfShowing()
    {
        if (Tabs.SelectedItem is TabItem { Header: "Stock" }) LoadStock_Click(this, new RoutedEventArgs());
    }

    /// <summary>
    /// What this entry is holding, on the entry screen itself.
    ///
    /// Reads _held and nothing else — the same cache the reservation calls keep, so the chip can
    /// only ever say what was actually sent to the database. It computes no reservation of its own
    /// and changes none: this is the figure being reported, one tab away from where it was the
    /// only thing on screen that showed it.
    /// </summary>
    private void ShowHeldOnEntry()
    {
        if (HoldChip is null) return;

        decimal ct = _held.Values.Sum(h => h.Ct);
        HoldChip.Visibility = ct > 0 ? Visibility.Visible : Visibility.Collapsed;
        HoldChipText.Text = $"{ct:N4} ct held in stock";
    }

    private async void NewInvoice_Click(object sender, RoutedEventArgs e)
    {
        // Starting a new invoice throws away whatever is on screen. Typed lines that were never
        // saved are gone with no way back, so they are worth one question first. Only asked when
        // there is something to lose: a saved draft has an InvoiceId, and a blank form has no
        // real lines. Post calls this too, and by then the invoice is saved.
        if (_invoice.InvoiceId is null && _invoice.RealLines.Count > 0
            && MessageBox.Show(this,
                   $"This invoice has {_invoice.RealLines.Count} line(s) that have not been saved.\n\n"
                   + "Start a new one and lose them?",
                   "Unsaved invoice", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        // Whatever this entry was holding goes back. An abandoned invoice must not keep carats
        // spoken for -- nobody would ever come back to release them, and the bucket would read
        // short for ever with nothing on screen to explain it.
        //
        // Before the entry is replaced, because DropEntryAsync releases against _invoice.ClientRef
        // and a new InvoiceEntry carries a different one.
        await DropEntryAsync();

        ResetEntry();
    }

    /// <summary>
    /// Puts a fresh invoice on screen. Shared by Clear and by Move to stock, which both END the
    /// entry -- one abandons it, the other hands its carats back -- and leaving the finished rows
    /// on screen after either said the invoice was still holding stock when it was holding nothing.
    ///
    /// Releases nothing itself. Both callers give the carats back before they get here, and they
    /// must: the release goes against the OLD ClientRef, and this is the line that replaces it.
    /// </summary>
    private void ResetEntry()
    {
        // Active only. Reopening a draft written to a since-deactivated buyer adds that buyer to
        // THAT invoice's picker so the name stays on screen -- carrying it into a brand new invoice
        // would make it selectable for new trade, which is the one thing deactivating it meant to
        // stop. See PartyRef.Active.
        var buyers = _invoice.Buyers.Where(b => b.Active).ToList();
        var brokers = _invoice.Brokers.Where(b => b.Active).ToList();

        var leaving = _invoice;
        _invoice = new InvoiceEntry();
        WatchHolds(leaving, _invoice);
        foreach (var b in buyers) _invoice.Buyers.Add(b);
        foreach (var b in brokers) _invoice.Brokers.Add(b);

        DataContext = _invoice;
        TickCountChanged();
        // A fresh entry holds nothing, so the chip must not still be claiming carats for the one
        // that just ended. Here rather than at each caller: this is the one line all three ends of
        // an entry -- Clear, Move to stock and a confirmed sale -- come through.
        ShowHeldOnEntry();
        Status.Text = "";
        RefreshActionStates();
    }

    /// <summary>
    /// Prints the invoice ON SCREEN. It saves nothing.
    ///
    /// That is the whole distinction from Confirm sale: this is the piece of paper that goes out
    /// with the parcel while the deal is still being agreed, and it must not book anything. No
    /// invoice row, no invoice number, no stock movement, and nothing to undo if the buyer walks
    /// away -- so there is also no record it could duplicate.
    ///
    /// The note is built from _invoice, never from the database, because there is nothing in the
    /// database to build it from. VInvoice and VSalesLine here are carriers for the printer, not
    /// rows: they are never saved, and their ids are deliberately zero.
    /// </summary>
    private void PrintMemo_Click(object sender, RoutedEventArgs e)
    {
        Grid.CommitEdit();

        // A CONFIRMED row prints its invoice: number, all its lines, as posted (Nov 2026).
        if ((sender as FrameworkElement)?.Tag is SaleLine { IsConfirmedSale: true } confirmedRow)
        {
            _ = PrintConfirmedAsync(confirmedRow.SourceInvoiceNo);
            return;
        }

        // THE ROW this icon sits on, or for the header button and Ctrl+P what its label counts:
        // the ticked rows, or every Ready and Confirmed line when none is ticked (Nov 2026).
        IReadOnlyList<SaleLine> chosen = (sender as FrameworkElement)?.Tag is SaleLine
            ? ActOn(sender)
            : PrintScope();
        if (chosen.Count == 0)
        {
            // A refusal, never a silent no-op: the button is only on screen once something is
            // ticked, but Ctrl+P and a stale click can both still reach it.
            Refuse(_invoice.RealLines.Count == 0
                    ? "Nothing to print — add a line first"
                    : "Tick the lines to print — nothing is selected");
            return;
        }

        // ONE MEMO PER DEAL. A memo is the paper the desk hands over, and it carries a buyer's name
        // at the top; two buyers' lines on one sheet is not a document anybody can act on. An entry
        // where every row names the same buyer still prints exactly one, as it always did.
        //
        // GATHERED, then printed ONCE. This used to call the printer inside the loop, so two buyers
        // meant two print dialogs and two separate documents. They are one document now, a page per
        // buyer in the order the deals appear on screen — the lines are still divided per deal
        // before they get near the printer, so no buyer's page can carry another's parcels.
        // GroupForApproval, not GroupDeals: a note is one page per BUYER AND BROKER, where an
        // invoice is one document per full deal. Two lines to the same buyer through the same
        // broker on different terms are two invoices and ONE sheet -- the goods travel together.
        // See GroupForApproval for what a merged sheet does with terms that disagree.
        // READY LINES ONLY (Nov 2026): a Draft or Fix line is missing something, so it is not
        // printed. Said, not silent.
        int skipped = chosen.Count(l => l.EntryStatus is not ("Added" or "Confirmed"));
        chosen = chosen.Where(l => l.EntryStatus is "Added" or "Confirmed").ToList();
        if (chosen.Count == 0)
        {
            Refuse("Nothing ready to print. Finish the Draft lines first (Go to missing detail).");
            return;
        }

        var deals = InvoiceEntry.GroupForApproval(chosen);
        var notes = new List<(VInvoice, List<VSalesLine>)>();

        foreach (var deal in deals)
        {
            var head = deal[0];

            var memo = new VInvoice
            {
                InvoiceNo    = "MEMO",
                InvoiceDate  = DateOnly.FromDateTime(head.DealDate),   // the line's own (edited) date, not the entry's
                BuyerName    = head.DealBuyerName,
                BrokerName   = head.DealBroker?.Name,
                BrokerPct    = head.DealBrokerPct,
                TermsDays    = Math.Max(head.DealTermsDays, 0),
                DocType      = head.DealDocType,
                Status       = InvoiceStatus.DRAFT,
                AmountTotal  = deal.Sum(l => l.Amount),
                CaratsSold   = deal.Sum(l => l.SelectionCt),
                Outstanding  = deal.Sum(l => l.Amount),
                BlendedRate  = DiamondCalc.Calc.BlendedRate(deal.Sum(l => l.Amount), deal.Sum(l => l.SelectionCt)),
            };

            var rows = deal.Select(l => new VSalesLine
            {
                GradeCode     = l.Grade?.ShortName ?? "",
                SizeCode      = l.Size?.Code ?? "",
                GrossWeightCt = l.GrossWeightCt,
                SelectionCt   = l.SelectionCt,
                RejectionCt   = l.RejectionCt,
                PricePerCt    = l.PricePerCt,
                ExRate        = l.ExRate,
                Less1Pct      = l.Less1Pct,
                Less2Pct      = l.Less2Pct,
                BrokerPct     = l.DealBrokerPct,
                Amount        = l.Amount,
                Remark        = l.Remark,
            }).ToList();

            notes.Add((memo, rows));
        }

        string? said = Reports.PrintApprovalNotes(notes);

        Say((deals.Count == 1
                ? $"{said ?? ""} · {chosen.Count} line(s)"
                : $"{deals.Count} memos printed, one page per deal · {chosen.Count} line(s)")
            + (skipped > 0 ? $" · {skipped} draft line(s) not printed" : ""), ok: true);
    }

    private async void SaveDraft_Click(object sender, RoutedEventArgs e)
    {
        // Saving a correction IS the correction. SaveDraftAsync filters its UPDATE on
        // status = DRAFT, so letting this through would answer "no longer an editable draft" for
        // an invoice the screen has deliberately opened for correction.
        if (CorrectingPosted)
        {
            if (await SaveCorrectionAsync()) NewInvoice_Click(sender, e);
            return;
        }

        using (Busy(SaveDraft, "Saving…", AddLineButton, SaveDraft, MoveToStock, Post))
            if (await SaveDraftAsync())
                ShowEntryBanner("Draft saved",
                    "Saved as a draft invoice: it is not confirmed and has not moved stock. The lines stay "
                    + "here; press Confirm sale when the deal is final.");
    }

    /// <summary>
    /// Disables the whole action row for the length of an operation and says what is happening on
    /// the button that started it. The `_saving` flag already stopped a double-click from booking
    /// two invoices — but silently: the buttons stayed lit and the second click just vanished, so
    /// a slow network looked like a dead app. This is the visible half of that guard.
    /// </summary>
    /// <param name="button">
    /// Whose caption changes. COUNTED, not simply set: two operations can own the same button at
    /// once and the outer one does not finish last.
    ///
    /// The header Refresh does exactly that. It reloads the catalogue and then the current page,
    /// and the page load is an async void that outlives it: the outer scope restored "Refresh",
    /// the page's own scope then restored what IT had captured on entry -- "Refreshing..." -- and
    /// the button sat there saying it was still working when nothing was. Only the outermost
    /// scope may put a caption back, and the caption it puts back is the one nobody had touched.
    /// </param>
    private IDisposable Busy(Button button, string label, params Button[] alsoDisable)
    {
        var row = alsoDisable.Length == 0 ? [button] : alsoDisable;

        _busy.Claim(button, button.Content);
        foreach (var b in row) _busy.Disable(b);

        foreach (var b in row) b.IsEnabled = false;
        button.Content = label;
        Mouse.OverrideCursor = Cursors.Wait;
        BeginBusy();                      // writes get the same bar as reads

        return new Scope(() =>
        {
            // MARSHALLED, for the same reason Say is. Every caller here is the using-block of an
            // `async void` handler, and if the await inside it resumed anywhere but the UI thread
            // this runs there too -- where Mouse.OverrideCursor throws "the calling thread must be
            // STA" from a finally block, turning a handled failure into an unhandled one that ends
            // the process.
            if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(Release); return; }
            Release();

            void Release()
            {
                Mouse.OverrideCursor = null;

                // Only the last holder puts a caption back, and it puts back the one the FIRST
                // holder found. Whoever finishes first leaves the button saying what is still
                // happening.
                if (_busy.Release(button, out object? original)) button.Content = original;

                foreach (var b in row.Where(_busy.Enable)) b.IsEnabled = true;

                EndBusy();
            }
        });
    }

    /// Who is holding which button, while operations overlap on it. See BusyLatch.
    private readonly BusyLatch _busy = new();

    /// ponytail: a two-line IDisposable beats threading try/finally through every async handler.
    private sealed class Scope(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private async Task<bool> SaveDraftAsync()
    {
        // Every save route — the button, Ctrl+S and Post — comes through here, so one guard closes
        // the hole for all three: the buttons stay live across the round trip, and a second click
        // arriving while the first insert is still in flight sees InvoiceId still null and books a
        // SECOND invoice for the same parcels.
        if (_saving) return false;

        Grid.CommitEdit();
        FieldError.ClearAll();

        // The same list Confirm sale uses, shown the same way: everything wrong at once, in a
        // dialog, with the caret sent to the first of them afterwards.
        if (!Complete("This memo cannot be saved")) return false;
        if (Catalogue.BaseCurrencyId == 0) { Say("No INR row in the currency table — an invoice cannot be priced without it"); return false; }

        // ONE MEMO PER DEAL, exactly as Confirm sale writes one invoice per deal. A memo that
        // lumped two buyers' lines onto one document would be a piece of paper that cannot become
        // the sale it is a memo for.
        //
        // Built by the entry itself, so the payload can be tested without a database. Same lines,
        // same order, same rule about what counts as one.
        var drafts = _invoice.ToDrafts(Catalogue.BaseCurrencyId);
        if (drafts.Count == 0) { Refuse("Nothing to save — add a line first"); return false; }

        // A RE-SAVE REPLACES, it does not add. The ids of whatever this entry saved last time are
        // carried over in order, so pressing save twice corrects those drafts instead of booking a
        // second set -- the same thing InvoiceId did when there was only ever one.
        var saved = new List<long>();
        try
        {
            _saving = true;
            for (int i = 0; i < drafts.Count; i++)
            {
                var draft = i < _draftIds.Count ? drafts[i] with { InvoiceId = _draftIds[i] } : drafts[i];
                saved.Add(await Repo.SaveDraftAsync(draft));
            }
        }
        catch (Exception ex) { Say(ex.Message); return false; }
        finally { _saving = false; _draftIds = saved; }

        _invoice.InvoiceId = saved.Count == 1 ? saved[0] : null;

        // No amount here on purpose: the saved invoice's total is Postgres', and it is shown on the
        // Invoices tab where it comes from v_invoice.
        Say(saved.Count == 1
                ? $"Saved · {_invoice.RealLines.Count} line(s)"
                : $"Saved · {saved.Count} memos · {_invoice.RealLines.Count} line(s)", ok: true);
        return true;
    }

    /// <summary>
    /// The drafts this entry last saved, one per deal, in deal order.
    ///
    /// InvoiceEntry.InvoiceId held this when an entry was always one invoice. It still does for the
    /// single-deal case, because a reopened draft and the Update modal both read it -- but it
    /// cannot answer for three, and a re-save that forgot the earlier ids would book a second set
    /// of memos every time Ctrl+S was pressed.
    /// </summary>
    private List<long> _draftIds = [];

    /// <summary>
    /// Shows the message where it belongs and puts the caret there.
    ///
    /// A header problem names its own field, so it is written under that control. A LINE problem
    /// cannot be: the offending value is a cell in a grid that scrolls, and a message pinned under
    /// the grid would point at nothing in particular. Those rows already colour themselves and
    /// carry the text on their tooltip, so the grid is scrolled to the offender and the sentence
    /// stays in the status bar, where it is at least next to the row it is about.
    /// </summary>
    private void FocusFirstProblem(string error)
    {
        // NOT A FIELD FAULT, AND NOT A ROW'S. Nothing on the invoice is wrong -- the desk has not
        // ticked anything. It fell through to the line branch below, which hunts for the first row
        // with an Error and pins the message to a cell of it, so "Tick the lines to confirm" was
        // written over a Size dropdown on whichever row happened to be unfinished: a sentence about
        // the wrong thing, in the wrong place, blaming a row that is not the problem.
        // popup: false. Every caller of this raises its own dialog listing EVERY problem; a box
        // from here would be a second modal about the first of them.
        if (error.StartsWith(InvoiceEntry.NothingTicked)) { Say(error, popup: false); return; }

        if (error.StartsWith("Buyer")) { Field(BuyerPicker, error); return; }
        if (error.StartsWith("Terms")) { Field(TermsBox, error); return; }
        if (error.StartsWith("Broker %")) { Field(BrokerPctBox, error); return; }

        if (_invoice.RealLines.FirstOrDefault(l => l.Error is not null) is { } bad)
        {
            ShowLineError(bad, error);

            // A MISSING BUYER OPENS THE DRAWER ON THAT LINE. It is the one line fault whose field
            // is not in the grid at all -- pointing at the row and saying "buyer is required"
            // would name a box that is not on screen. The drawer is where the buyer lives, so the
            // refusal takes the desk there, on the offending row.
            if (bad.DealBuyer is null && DealDrawer is not null)
            {
                EditDeal_Click(new Button { Tag = bad }, new RoutedEventArgs());
                ShowDealProblem("This line has no buyer, so it cannot be sold. Pick one.");
            }
            return;
        }

        // "needs at least one line" and anything else that is about the invoice rather than about
        // one cell. There is no field to pin it to, so the bar is the honest place for it.
        Say(error);

        // "needs at least one line" — the row is there, it is just empty.
        if (_invoice.Lines.FirstOrDefault() is { } first)
        {
            Grid.CurrentCell = new DataGridCellInfo(first, Grid.Columns[0]);
            Grid.Focus();
        }
    }

    /// <summary>
    /// WPF remembers whichever month you last paged to. Click "‹" to glance at June, close the
    /// picker, reopen it — and it is still on June while the field says 27-07-2026. Every open
    /// starts at the date the invoice actually carries.
    /// </summary>
    private void InvoiceDatePicker_CalendarOpened(object sender, RoutedEventArgs e)
    {
        var picker = (DatePicker)sender;
        picker.DisplayDate = picker.SelectedDate ?? DateTime.Today;
    }

    /// <summary>
    /// Catalogue.LoadAsync, with the entry screen's selections carried across it. Same reasoning as
    /// LoadPartiesAsync above, for the paths that reload the catalogue alone.
    /// </summary>
    private async Task ReloadCatalogueAsync()
    {
        _invoice.RememberCatalogue();
        await Catalogue.LoadAsync();
        _invoice.CatalogueChanged();
    }

    private async void ReloadCatalogue_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            await ReloadCatalogueAsync();
            Say(Catalogue.Grades.Count > 0
                ? $"Catalogue loaded · {Catalogue.Grades.Count} grades"
                : "Still no grades — the database returned an empty list", ok: Catalogue.Grades.Count > 0);
        }
        catch (Exception ex) { Say(ex.Message); }
        finally { button.IsEnabled = true; }
    }

    /// <summary>
    /// True while the entry screen is holding a POSTED invoice opened for correction.
    ///
    /// A draft on this screen is unfinished work; a posted invoice on it is a document the office
    /// has already acted on. The buttons say which, and Post routes to a different call entirely.
    /// </summary>
    private bool CorrectingPosted =>
        _invoice.InvoiceId is not null && _invoice.Status == InvoiceStatus.POSTED;

    /// <summary>
    /// Saves a correction to a POSTED invoice: 0040 gives the stock back, replaces the lines,
    /// re-checks the negative-stock policy against the new figures and writes the movements
    /// again, all in one transaction. A refusal anywhere in that leaves the invoice and its stock
    /// exactly as they were.
    ///
    /// Not SaveDraftAsync + PostAsync. Two calls would mean a window in which the carats had been
    /// returned but the corrected lines had not landed, and a crash in the gap would leave stock
    /// that no invoice accounts for.
    /// </summary>
    private async Task<bool> SaveCorrectionAsync()
    {
        if (_invoice.Validate() is { } error) { FocusFirstProblem(error); return false; }
        // SelectedBuyer, not BuyerId: a buyer typed on this invoice only (0064) has no id.
        if (_invoice.SelectedBuyer is not { } chosenBuyer) { Field(BuyerPicker, "Pick a buyer from the list"); return false; }
        if (_invoice.InvoiceId is not { } id) return false;
        if (Catalogue.BaseCurrencyId == 0) { Say("No INR row in the currency table — an invoice cannot be priced without it"); return false; }

        // Asked before anything is sent. The database requires it too, but a refusal after the
        // round trip would be a worse way to learn it.
        var answer = AppFormDialog.Show(this,
            "Update this invoice",
            $"Why is {_invoice.Buyer}'s invoice being updated?",
            "The reason is stored on every stock movement this update writes, so the ledger "
            + "says why the figures moved.",
            [new FormFieldSpec("Reason", "")],
            v => string.IsNullOrWhiteSpace(v[0]) ? "A reason is required." : null,
            "Save the update");

        if (answer is null) { Say("Update cancelled — nothing was changed", neutral: true); return false; }

        var draft = new DraftInvoice(
            id, _invoice.ClientRef, DateOnly.FromDateTime(_invoice.InvoiceDate),
            chosenBuyer.StoredId, _invoice.BrokerId, _invoice.BrokerPct, _invoice.TermsDays, _invoice.DocType,
            Catalogue.BaseCurrencyId,
            _invoice.RealLines.Select(l => new DraftLine(
                l.Grade!.GradeId, l.Size!.SizeId, l.GrossWeightCt, l.SelectionCt,
                l.PricePerCt, l.ExRate, l.Less1Pct, l.Less2Pct, l.Remark)).ToList(),
            chosenBuyer.StoredText, _invoice.SelectedBroker?.StoredText);

        WriteResult result;
        try
        {
            _saving = true;
            using (Busy(Post, "Updating…", AddLineButton, SaveDraft, MoveToStock, Post))
                result = await Repo.EditPostedAsync(draft, answer[0]);
        }
        finally { _saving = false; }

        if (!result.Ok)
        {
            // The database's own sentence, which names the buckets when the refusal is about stock.
            AppDialog.Refused(this,
                title: "Update refused",
                headline: "The invoice and its stock are exactly as they were",
                subhead: _invoice.Buyer,
                facts: [],
                listTitle: "What the database said",
                bullets: [Friendly.Message(result.Failure ?? "The update was refused.")],
                note: "Nothing was written. The whole update is one transaction, so the stock "
                    + "it would have returned was returned only inside it.");
            Say(result.Failure ?? "Update refused", popup: false);   // the box above already said it
            return false;
        }

        Say("Update saved · stock rewritten to match", ok: true);
        return true;
    }

    /// <summary>
    /// What the confirmation shows: the figures, and one line per parcel.
    ///
    /// Pure and static so the summary can be checked without a dialog on screen. The numbers here
    /// are the ones the carats will move by, so they are worth a test of their own -- a summary
    /// that agrees with the screen but not with what posts is worse than no summary.
    ///
    /// GROSS is the headline, not selection. The whole parcel leaves the bucket: what is sold and
    /// what is rejected both come out of the stock they were counted in, and post_invoice checks
    /// the balance against gross for exactly that reason. A summary leading with "2.00 ct sold"
    /// would understate what the desk is about to give up.
    /// </summary>
    /// "20 Nov 2026", or "03 Sep 2026 · NOT today" / "2 dates: …" -- what the confirmed invoice(s) will be dated.
    public static string InvoiceDateFact(IReadOnlyList<SaleLine> lines)
    {
        var dates = lines.Select(l => l.DealDate.Date).Distinct().OrderBy(d => d).ToList();
        if (dates.Count == 0) return "—";
        string text = dates.Count == 1 ? $"{dates[0]:dd MMM yyyy}"
                                       : $"{dates.Count} dates: " + string.Join(", ", dates.Select(d => d.ToString("dd MMM yyyy")));
        return dates.All(d => d == DateTime.Today) ? text : text + " · NOT today (Edit the line to change it)";
    }

    public static (List<(string Label, string Value)> Facts, List<string> Lines) SaleSummary(InvoiceEntry invoice)
        => SaleSummary(invoice, invoice.RealLines);

    /// <summary>
    /// The same summary over the rows actually being confirmed — the ticked ones. The desk must be
    /// approving the carats that will move, not the carats on screen.
    /// </summary>
    public static (List<(string Label, string Value)> Facts, List<string> Lines) SaleSummary(
        InvoiceEntry invoice, IReadOnlyList<SaleLine> lines)
    {
        decimal sold = lines.Sum(l => l.SelectionCt);
        decimal rejected = lines.Sum(l => l.RejectionCt);

        // The deal is the LINE's now, so the headline fact is how many DOCUMENTS this writes. An
        // entry whose rows all name one buyer still says "1 invoice" and reads exactly as it did.
        var deals = InvoiceEntry.GroupDeals(lines);

        var facts = new List<(string, string)>
        {
            // Buyer first, as it always was. One deal names it; several say how many documents
            // this writes, which is the fact that replaces it and the one the desk is approving.
            deals.Count == 1
                ? ("Buyer", deals[0][0].DealBuyerName)
                : ("Invoices", $"{deals.Count} · one per deal"),
            // 0055: only the sold carats leave stock; the rejected part is recorded and stays.
            ("Leaving stock", $"{sold:N2} ct sold"),
            ("Rejected", $"{rejected:N2} ct · stays in stock"),
            // The chosen lines' amount, not the entry's: confirming two of four must not headline
            // the four-row total.
            ("Amount", Money.Short(lines.Sum(l => l.Amount))),
            // The date the invoice will carry, and a plain warning when it is not today -- the
            // Invoices page filters by it, so an unseen old date reads as a sale that vanished.
            ("Invoice date", InvoiceDateFact(lines)),
            ("Due", deals.Count == 1
                ? deals[0][0].DealDueDate.ToString("dd MMM yyyy")
                : $"{deals.Min(d => d[0].DealDueDate):dd MMM yyyy} – {deals.Max(d => d[0].DealDueDate):dd MMM yyyy}"),
        };

        // GROUPED, and headed by the deal, because that grouping IS the thing being approved: two
        // rows that look adjacent on screen may be two separate bills, and the desk has to see
        // which before any stock moves.
        var bullets = new List<string>();
        foreach (var deal in deals)
        {
            var head = deal[0];
            if (deals.Count > 1)
                bullets.Add($"{head.DealBuyerName} · {head.DealTerms} · due {head.DealDueDate:dd MMM yyyy}"
                            + $"  —  {deal.Count} line(s), {Money.Short(deal.Sum(l => l.Amount))}");

            foreach (var l in deal)
                bullets.Add((deals.Count > 1 ? "    " : "")
                    + $"{l.Grade?.ShortName ?? "?"} × {l.Size?.Code ?? "?"}  —  {l.SelectionCt:N2} ct out"
                    + $"  ({l.RejectionCt:N2} rejected, stays in stock)"
                    + $"  @ {l.PricePerCt:N2}");
        }

        return (facts, bullets);
    }

    /// <summary>
    /// The sign-off before any carat moves. Cancel here writes nothing at all -- not a draft, not
    /// a movement -- because it is asked before SaveDraftAsync runs.
    /// </summary>
    private bool ConfirmSale(IReadOnlyList<SaleLine> chosen)
    {
        var (facts, bullets) = SaleSummary(_invoice, chosen);
        var deals = InvoiceEntry.GroupDeals(chosen);
        int n = chosen.Count;

        return AppDialog.Confirm(this,
            title: deals.Count == 1 ? "Confirm this sale" : $"Confirm {deals.Count} sales",
            headline: $"{chosen.Sum(l => l.SelectionCt):N2} ct will leave stock",
            subhead: deals.Count == 1
                ? deals[0][0].DealBuyerName
                : string.Join(", ", deals.Select(d => d[0].DealBuyerName).Distinct()),
            facts: facts,
            emphasis: "Only what is SOLD leaves the bucket it was counted in. The rejected part is "
                    + "recorded on the invoice and stays in stock. Nothing moves until you confirm, and "
                    + "the stock is taken in the same transaction that posts the invoice."
                    // Said outright, because the screen behind the dialog still shows every row and
                    // the rows NOT going are the ones somebody will assume went.
                    + (n < _invoice.RealLines.Count
                        ? $" Only the {n} ticked line(s) are being confirmed — the other "
                          + $"{_invoice.RealLines.Count - n} stay on this entry and keep their hold on stock."
                        : ""),
            listTitle: n == 1 ? "The line" : $"The {n} lines",
            bullets: bullets,
            primaryText: "Confirm sale",      // it takes the stones OUT of stock; "move to stock" said the opposite
            secondaryText: "Cancel");
    }

    /// <summary>
    /// The gate in front of the summary. True when the invoice can be confirmed; otherwise it says
    /// so and NOTHING is written -- this runs before SaveDraftAsync, so a refusal costs no draft,
    /// no movement and no invoice number.
    ///
    /// A dialog rather than the status bar alone. The bar is a single line at the very bottom edge
    /// of the window, a long way from the button that was just pressed, and it was the only thing
    /// answering a click on Confirm sale that could not go through -- so the click read as having
    /// done nothing at all. The bar and the field marker still happen underneath, because knowing
    /// WHERE the first problem is matters once the dialog closes.
    /// </summary>
    // The same gate the button state uses, so pressing Confirm sale and looking at Confirm sale
    // can never disagree about whether the sale may go.
    private bool ReadyToConfirm(IReadOnlyList<SaleLine>? chosen = null) =>
        Complete("This sale cannot be confirmed", _invoice.ConfirmProblems(chosen));

    /// <summary>
    /// One gate, two doors. Save memo and Confirm sale enforce the same rules and report them the
    /// same way -- the only difference between the two is what happens after they pass.
    /// </summary>
    private bool Complete(string title, IReadOnlyList<string>? checks = null)
    {
        // Save memo passes nothing and gets Problems(); Confirm sale passes ConfirmProblems(),
        // which is the same list plus the minimum line count.
        var problems = checks ?? _invoice.Problems();
        if (problems.Count == 0) return true;

        // THE MARKERS FIRST, and they stay. A red line under the box that is wrong is how the desk
        // finds WHICH box; the dialog below is how it learns there is more than one.
        FieldError.ClearAll();
        foreach (var problem in problems) MarkProblem(problem);

        // The caret lands on the first one, so the keyboard is already where the work is. Before
        // the dialog, so the field is already scrolled to and focused when it is dismissed.
        FocusFirstProblem(problems[0]);

        // IN A BOX, on request, and no longer only along the bottom edge.
        //
        // The status bar was the single line answering a refused press, at the very bottom of the
        // window and a long way from the button that had just been pressed -- so a click that could
        // not go through read as a click that had done nothing. It is also one line: an entry with
        // four faults could only ever show the first of them there.
        //
        // Refused, not Confirm: there is nothing to decide. One Done button, the warning face, and
        // EVERY problem listed at once -- being told "Buyer is required", fixing it, and then being
        // told about line 2 is two refusals for one click.
        AppDialog.Refused(this,
            title: "Not yet",
            headline: title,
            subhead: problems.Count == 1 ? "One thing to fix" : $"{problems.Count} things to fix",
            facts: [],
            listTitle: problems.Count == 1 ? "The problem" : "The problems",
            bullets: problems,
            note: "Nothing has been saved and no stock has moved. Each field at fault is marked on "
                + "the form behind this.");

        // The bar keeps the one-line version. It is the thing still on screen after the box is
        // dismissed, and what it says is about the PRESS rather than about any one field.
        //
        // popup: false, and it has to be. Say raises a box for a refusal now, and the dialog above
        // has just said this -- without it the desk dismisses one modal into another saying the
        // same thing.
        Say($"{title} — nothing has been saved and no stock has moved", popup: false);
        return false;
    }

    /// <summary>
    /// Writes ONE problem under the field it is about, without moving the caret.
    ///
    /// Split from FocusFirstProblem, which does the same matching and then also focuses and scrolls.
    /// Doing that for every problem would leave the caret wherever the LAST one happened to be;
    /// the two jobs are shown-all and focus-first, and only the second one moves anything.
    /// </summary>
    private void MarkProblem(string problem)
    {
        if (problem.StartsWith("Buyer")) { FieldError.Show(BuyerPicker, problem); return; }
        if (problem.StartsWith("Terms")) { FieldError.Show(TermsBox, problem); return; }
        if (problem.StartsWith("Broker %")) FieldError.Show(BrokerPctBox, problem);

        // A line problem names its row, and the row colours itself and carries the text on its
        // tooltip already. FocusFirstProblem pins the first of them to its actual cell.
    }

    /// The grade x size this invoice draws on, remembered across the reset that follows a post.
    private List<(string Grade, string Size)> _lastSaleBuckets = [];

    /// What a "Move to stock" press asked to see. Consumed by the Stock filter rebuild, once.
    private string? _pendingStockGrade, _pendingStockSize;

    /// <summary>
    /// PUTS THE CARATS BACK. This invoice's lines have been holding stock since they were typed
    /// (0043); this returns every one of those holds and then shows the buckets they went back to.
    ///
    /// It cannot return more than was taken. release_entry deletes only the rows this entry holds,
    /// and each holds exactly what its line last said -- no figure is sent for the database to get
    /// wrong. Pressing it twice returns the carats once and then nothing.
    ///
    /// It does NOT touch a confirmed sale. Once Confirm sale has run, the holds are gone and the
    /// carats are out on SALE and REJECTION movements instead; reversing one of those is Cancel
    /// invoice's job, and it writes its own reasoned entries on the ledger.
    ///
    /// One grade or one size only for the filter. A sale spanning four buckets cannot be expressed
    /// by two combo boxes, and guessing one of the four would be worse than showing the lot.
    /// </summary>
    /// <summary>
    /// The grade × size this press would look up: this entry's own buckets, or the ones the last
    /// confirmed sale came out of once the screen has been cleared.
    ///
    /// Its own method because the BUTTON STATE asks the same question. It used to ask a different
    /// one -- whether _held held anything -- and a cache that only fills on a successful round trip
    /// is not the same thing as whether there is anything to act on. See RefreshActionStates.
    /// </summary>
    private List<(string Grade, string Size)> MoveToStockBuckets() =>
        _invoice.RealLines.Count > 0
            ? _invoice.RealLines.Where(l => l.Grade is not null && l.Size is not null)
                                .Select(l => (Grade: l.Grade!.Code, Size: l.Size!.Code)).ToList()
            : _lastSaleBuckets;

    private async void MoveToStock_Click(object sender, RoutedEventArgs e)
    {
        Grid.CommitEdit();
        var buckets = MoveToStockBuckets();

        // Nothing to look up. This button exists to open Stock ALREADY FILTERED to the buckets on
        // the invoice, so with no line and no remembered sale there is no filter to carry -- it
        // used to switch tabs anyway and land on the whole unfiltered position, which looks like
        // the button did something and did it wrong. Said out loud instead, on the screen the press
        // came from, and the tab does not move.
        if (buckets.Count == 0)
        {
            // Under the Grade cell of the row it is about, not in the status bar. The bar is for
            // things that belong to the screen rather than to a control -- a transport failure, a
            // saved memo -- and it sits at the very bottom of the window, a long way from the empty
            // row that caused this. The message and the box to fix are the same place now.
            const string fix = "Pick a grade and size on this line first — there is nothing to look up in stock yet";

            FieldError.ClearAll();
            if (_invoice.Lines.FirstOrDefault() is { } first) ShowLineError(first, fix);
            else Say(fix);                       // no row at all: nothing to pin it to
            return;
        }

        var grades = buckets.Select(b => b.Grade).Distinct().ToList();
        var sizes = buckets.Select(b => b.Size).Distinct().ToList();
        _pendingStockGrade = grades.Count == 1 ? grades[0] : null;
        _pendingStockSize = sizes.Count == 1 ? sizes[0] : null;

        // THE RETURN, before the navigation. Read the buckets first (above) because releasing the
        // holds is what makes the lines stop pointing at them.
        decimal returned;
        using (Busy(MoveToStock, "Returning\u2026", AddLineButton, SaveDraft, MoveToStock, Post))
            returned = await DropEntryAsync();

        // The rows go with the carats. Leaving them on screen after the stock has gone back read
        // as an invoice still holding something, and the next thing typed would have joined an
        // entry whose earlier lines had already been returned.
        //
        // Only when something actually came back. A refused release must leave the lines exactly
        // where they are, or the one screen that could retry it has just been cleared.
        if (returned > 0) ResetEntry();

        // Names the ACT, not just the amount. "2.0000 ct returned to stock" beside a Stock page
        // reading exactly what it read before the line was typed looks like the press did nothing --
        // because the hold it undid was never named either. Saying a reservation was RELEASED is
        // what makes the unchanged figure the right answer rather than a fault.
        Say(returned <= 0
                ? "Nothing was being held \u2014 this invoice has moved no stock"
                : $"Reservation released — {returned:N4} ct back in available stock, and the entry is cleared",
            ok: true);

        // Selecting the tab is what loads the page -- Tabs_SelectionChanged calls LoadStock_Click.
        // Setting the filters here instead would only have them rebuilt over by that load.
        foreach (var tab in Tabs.Items.OfType<TabItem>())
            if (tab.Header as string == "Stock") { tab.IsSelected = true; return; }
    }

    private async void Post_Click(object sender, RoutedEventArgs e)
    {
        // A confirmed row's own Confirm: it is posted already, so nothing to post again (Dec 2026).
        if ((sender as FrameworkElement)?.Tag is SaleLine { IsConfirmedSale: true } alreadyPosted)
        {
            Say($"{alreadyPosted.SourceInvoiceNo} is already confirmed — nothing more to confirm", ok: true);
            return;
        }

        // A posted invoice on this screen is a correction, not a post. One call, one transaction.
        if (CorrectingPosted)
        {
            if (await SaveCorrectionAsync()) NewInvoice_Click(sender, e);
            return;
        }

        // THE ONE CONFIRM BUTTON, with drafts on the entry and nothing ticked: it posts the ready
        // lines and leaves the drafts, exactly as its label says. Same path as Confirm ready lines.
        if (ReferenceEquals(sender, Post) && _actOnOnce is null && _invoice.SelectedLines.Count == 0)
        {
            var ready = _invoice.RealLines.Where(l => l.EntryStatus == "Added").ToList();
            if (ready.Count > 0 && ready.Count < _invoice.RealLines.Count) _actOnOnce = ready;
        }

        // THE TICKED ROWS, or the row this icon sits on. Two of four ticked confirms those two and
        // leaves the other two — typing, holds and all — where they are.
        var chosen = ActOn(sender);

        // The empty New row's own Confirm: nothing to confirm, said plainly.
        if (chosen.Count == 0 && (sender as FrameworkElement)?.Tag is SaleLine)
        { Refuse("This row is empty — type a line in it first"); return; }

        // Validated BEFORE the summary, not after. A summary built from figures that cannot post
        // shows the desk a sale it is about to make and then refuses it, which reads as the app
        // changing its mind. Nothing ticked is one of the things ConfirmProblems refuses, so a
        // stale click on an empty selection says so rather than posting the whole entry.
        if (!ReadyToConfirm(chosen.Count == 0 ? null : chosen)) return;

        // Asked before SaveDraftAsync, so Cancel writes nothing at all: no draft, no movement,
        // no invoice number consumed.
        if (!ConfirmSale(chosen)) { Say("Not confirmed — nothing was posted and no stock moved", neutral: true); return; }

        // Post saves first, so the whole save-then-post round trip sits inside one busy scope —
        // otherwise the buttons came back to life in the gap between the two calls. That scope is
        // also what stops a second click landing while the first is in flight; post_invoice is
        // idempotent besides (it answers 'already_posted' rather than deducting twice), so a
        // duplicate movement is not expressible from here.
        using var busy = Busy(Post, "Posting…", AddLineButton, SaveDraft, MoveToStock, Post);

        if (Catalogue.BaseCurrencyId == 0)
        { Say("No INR row in the currency table — an invoice cannot be priced without it"); return; }

        var drafts = _invoice.ToDrafts(Catalogue.BaseCurrencyId, chosen);
        if (drafts.Count == 0) { Refuse("Nothing to confirm — tick the lines to sell"); return; }

        // ── THE HOLDS GO BACK FIRST ────────────────────────────────────────────
        //
        // post_invoice measures each bucket against v_stock_position.balance_ct, and since 0043
        // that balance is NET OF RESERVATIONS -- including the ones these very lines are holding.
        // Releasing first is what stops the entry being refused for carats it is itself holding:
        // with one invoice the release_on_post trigger handled it inside the same transaction, but
        // that trigger fires per invoice and keys on that invoice's client_ref, so with several it
        // would let the second post be measured against the first's leftovers.
        //
        // The cost is a window, between here and the last post, in which the carats are neither
        // held nor sold and another desk could take them. It is seconds long, and the failure it
        // can produce is post_invoice refusing with a shortfall -- a clear refusal, nothing
        // corrupted. The alternative, posting against a balance our own holds have already been
        // subtracted from, refuses a sale that is perfectly good.
        //
        // PER LINE, not the whole entry, and that is the whole point of ticking. DropEntryAsync
        // gave back everything, so confirming two of four rows released the other two's carats as
        // well and left them on screen holding nothing. release_line keys on (client_ref, line_key)
        // and touches one row.
        //
        // The release_on_post trigger cannot undo this either: it deletes reservations by the
        // POSTED invoice's client_ref, and ToDrafts gives every draft its own fresh one, so it
        // never matches the entry's holds.
        foreach (var line in chosen) await DropLineAsync(line);

        // Captured before anything clears the screen, so "Move to stock" can still show the
        // buckets the carats came out of.
        var buckets = chosen
            .Where(l => l.Grade is not null && l.Size is not null)
            .Select(l => (Grade: l.Grade!.Code, Size: l.Size!.Code)).Distinct().ToList();

        // ── one invoice per deal, in the order the deals appear on screen ──────
        //
        // NOT ONE TRANSACTION, and it cannot be from here: each is its own save-then-post pair
        // against PostgREST. So a failure part-way leaves the earlier ones POSTED, and the only
        // honest thing is to say exactly which. They are separate documents to separate buyers,
        // rolling back a confirmed sale to a different buyer because a later one was short of
        // stock would be worse than leaving it standing.
        var posted = new List<string>();
        foreach (var draft in drafts)
        {
            long id;
            try { id = await Repo.SaveDraftAsync(draft); }
            catch (Exception ex) { ReportPartial(posted, ex.Message); return; }

            var outcome = await Repo.PostAsync(id);

            // No override branch. Overselling is refused outright (negative_stock = block), and the
            // app must not offer a "post anyway" it cannot honour: under block the server raises
            // rather than returning needs_override, so a Yes here only produced a second refusal.
            if (!outcome.Ok)
            {
                if (outcome.Shortfalls.Count > 0)
                {
                    // ON SHELF, not deductible. Confirming a sale meets the shelf as it stands --
                    // there is no previous import holding anything back, so the figure here is the
                    // Stock page's own and is said in the Stock page's words. The import's
                    // "can be deducted" would be a different claim and wrong on this screen.
                    string short_ = string.Join(Environment.NewLine, outcome.Shortfalls.Select(sf =>
                        $"{GradeNames.Bucket(sf.GradeCode, sf.SizeCode)} needs "
                        + $"{sf.NeededCt:N4} ct — {Carats.Say(sf.BalanceCt, StockScope.OnShelf)}"));

                    MessageBox.Show(this,
                        $"{outcome.Message}{Environment.NewLine}{Environment.NewLine}"
                        + $"{short_}{Environment.NewLine}{Environment.NewLine}"
                        + "Take the stock in, or reduce the invoice, then confirm again.",
                        "Not enough stock", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                ReportPartial(posted, outcome.Message ?? "The sale was not confirmed");
                return;
            }

            posted.Add(outcome.InvoiceNo ?? $"#{id}");
        }

        _lastSaleBuckets = buckets;

        // ── ONLY THE ROWS THAT SOLD LEAVE THE SCREEN ──────────────────────────
        //
        // The rest keep their place, their typing and their carats: the release above was per line,
        // so nothing gave theirs back. Removing them raises LineDropped, whose DropLineAsync finds
        // them already out of _held and returns without a round trip.
        // What was sold, read before the lines leave the screen, for the confirmation below.
        var soldTo = chosen.Select(l => l.DealBuyerName).Distinct().ToList();
        decimal soldCt = chosen.Sum(l => l.SelectionCt), soldAmount = chosen.Sum(l => l.Amount);
        int soldLines = chosen.Count;
        string soldDate = InvoiceDateFact(chosen).Replace(" (Edit the line to change it)", "");

        foreach (var line in chosen) _invoice.Lines.Remove(line);

        // The saved drafts no longer line up with what is left. Their ids were per deal in deal
        // order, and one of those deals is an invoice now; a later Save memo that reused them would
        // correct a memo that half-describes a sale already on the books. Forgetting them means it
        // writes a fresh one for the rows still here instead.
        _draftIds = [];
        _invoice.InvoiceId = null;

        bool anyLeft = _invoice.RealLines.Count > 0;
        if (anyLeft)
        {
            // The grid always keeps one row to type into, and what is left must survive a restart:
            // those rows are still holding stock, and the file is the only thing that knows it.
            EnsureTypingRow();
            SaveEntry();
            TickCountChanged();
            RefreshActionStates();
            ShowHeldOnEntry();
        }
        else
        {
            // Everything sold. The per-line releases emptied _held, and release_on_post has nothing
            // left to delete; these two are what say the entry is FINISHED rather than merely
            // released, so an entry restored from disk here is not an entry already sold.
            _held.Clear();
            EntryStore.Clear();
        }

        // They are sales now, so they must leave the memo list and appear among the invoices. Both
        // come from the same list, so one reload settles both -- and a reload rather than a local
        // edit, so what is on screen is what the database actually holds.
        //
        // AWAITED, and before the dialog: the desk clicks OK and looks straight at a list that has
        // already caught up, rather than at one still a round trip behind.
        await LoadInvoicesAsync();

        // The invoice numbers are assigned at post, by post_invoice() — never by this app.
        string what = posted.Count == 1
            ? $"Sale {posted[0]} confirmed · stock deducted"
            : $"{posted.Count} sales confirmed · stock deducted · {string.Join(", ", posted)}";

        // What is STILL on the entry, because the screen no longer speaks for itself: the rows that
        // sold have gone from it, and the ones left look identical to the ones that just went.
        string kept = anyLeft
            ? $" · {_invoice.RealLines.Count} line(s) still on this entry, still holding stock"
            : "";

        Say(what + kept, ok: true, popup: false);   // the "Sale confirmed" box below says it

        // WHERE THE SALE IS NOW, said and offered (Nov 2026). The confirmed lines leave this
        // entry and become a posted invoice: the Invoices page shows it with its lines, and the
        // Sales report, Receivables and Stock all count it. "Open in Invoices" goes straight there
        // with the new invoice selected, so the lines just confirmed are on screen.
        List<(string, string)> facts =
        [
            (posted.Count == 1 ? "Invoice" : "Invoices", string.Join(", ", posted)),
            ("Buyer", string.Join(", ", soldTo)),
            ("Lines", $"{soldLines:N0}"),
            ("Carats (selection)", $"{soldCt:N2} ct"),
            ("Amount", Money.Exact(soldAmount)),
            ("Invoice date", soldDate),
        ];
        List<string> where =
        [
            "Invoices — the invoice and its lines (select it to see them).",
            "Sales report and Dashboard — counted in sales for its date.",
            "Receivables — the amount due, until a receipt is entered.",
            "Stock — these carats are deducted.",
        ];
        if (anyLeft)
            where.Add($"{_invoice.RealLines.Count} line(s) were not included and are still on this entry, still holding stock.");

        // Done, not Confirm: this reports a success, so it wears the green tick, not the amber warning.
        bool open = AppDialog.Done(this,
            title: posted.Count == 1 ? "Sale confirmed" : "Sales confirmed",
            headline: posted.Count == 1 ? $"Recorded as sale {posted[0]}" : $"Recorded as {posted.Count} sales",
            subhead: "The confirmed lines have left this entry",
            facts: facts,
            listTitle: "Where to find it now",
            bullets: where,
            primaryText: "Open in Invoices",
            secondaryText: "Stay on Sales entry");

        if (!anyLeft) NewInvoice_Click(sender, e);
        ShowEntryBanner(posted.Count == 1 ? $"Sale {posted[0]} confirmed" : $"{posted.Count} sales confirmed: {string.Join(", ", posted)}",
            $"{soldLines} line(s), {soldCt:N2} ct, {Money.Exact(soldAmount)} for {string.Join(", ", soldTo)}. "
            + "Status Confirmed — it is now on the Invoices page, counted in the Sales report, and its stock is deducted."
            + (anyLeft ? $" {_invoice.RealLines.Count} line(s) were not included and are still here." : ""));
        ShowLastConfirmed(posted, soldTo, soldAmount);
        RefreshConfirmedToday();          // _invoices was reloaded a few lines above
        if (open) await ShowPostedInvoicesAsync(posted);
    }

    /// <summary>
    /// A confirm that stopped part-way. Says which invoices ARE on the books, because the screen
    /// still shows every line and the desk's next move depends on knowing which of them already
    /// sold.
    ///
    /// The lines are deliberately left where they are. Clearing them would take away the only
    /// record of what has not gone through.
    /// </summary>
    /// <summary>
    /// The Invoices page, narrowed to the invoice just confirmed and with it selected, so its detail
    /// panel shows the lines. Several invoices: the page unfiltered with the first of them selected
    /// (newest are at the top).
    /// </summary>
    private async Task ShowPostedInvoicesAsync(IReadOnlyList<string> invoiceNos)
    {
        InvoiceDateFilter.SelectedDate = null;      // a date filter would hide an invoice not dated today
        if (InvoiceBuyer.Items.Count > 0) InvoiceBuyer.SelectedIndex = 0;
        InvoiceSearch.Text = invoiceNos.Count == 1 ? invoiceNos[0] : "";
        foreach (var tab in Tabs.Items.OfType<TabItem>())
            if (tab.Header as string == "Invoices") { tab.IsSelected = true; break; }

        await LoadInvoicesAsync();
        var hit = InvoiceGrid.Items.OfType<VInvoice>().FirstOrDefault(i => invoiceNos.Contains(i.InvoiceNo ?? ""));
        if (hit is null) return;
        InvoiceGrid.SelectedItem = hit;
        InvoiceGrid.ScrollIntoView(hit);
    }

    private void ReportPartial(List<string> posted, string failure)
    {
        if (posted.Count == 0) { Say(failure); return; }

        MessageBox.Show(this,
            $"{posted.Count} of the sales on this entry were confirmed before it stopped:"
            + $"{Environment.NewLine}{Environment.NewLine}{string.Join(Environment.NewLine, posted)}"
            + $"{Environment.NewLine}{Environment.NewLine}{failure}"
            + $"{Environment.NewLine}{Environment.NewLine}"
            + "Those are on the books and their stock has gone. The lines still on this screen "
            + "have not been sold — take the remaining rows off, or fix them and confirm again.",
            "Partly confirmed", MessageBoxButton.OK, MessageBoxImage.Warning);

        Say($"Stopped after {posted.Count} of {posted.Count + 1} — {failure}");
        _ = LoadInvoicesAsync();
    }

    // ── Invoices, receipts, receivables ─────────────────────────────────────

    /// Every invoice the screen shows. Repo.InvoicesAsync is unchanged.
    private List<VInvoice> _invoices = [];

    private async void LoadInvoices_Click(object sender, RoutedEventArgs e) => await LoadInvoicesAsync();

    /// <summary>
    /// The same reload, awaitable. Confirm Sale has to KNOW both lists have come back before it
    /// announces the sale: until this returns, the memo it just posted is still sitting in the memo
    /// list on Sales entry and still missing from the invoices. Fired and forgotten, that gap was
    /// whatever the round trip took -- and if the read failed it never closed at all.
    /// </summary>
    private async Task LoadInvoicesAsync()
    {
        List<VInvoice>? rows;
        using (Busy(RefreshCatalogue, Loading))
            rows = await Read(Repo.InvoicesAsync);
        if (rows is null) return;

        _invoices = rows;
        // Sales, to agree with the list underneath. Counting _invoices counted the memos too,
        // so the chip said "5 invoices" over a table showing 4.
        InvoiceChip.Text = Plural(_invoices.Count(i => i.Status != InvoiceStatus.DRAFT), "invoice");

        // The buyer list can only offer buyers that actually appear.
        object? keep = InvoiceBuyer.SelectedItem;
        InvoiceBuyer.ItemsSource = new[] { AllBuyers }
            .Concat(_invoices.Select(i => i.BuyerName).Distinct().OrderBy(b => b, StringComparer.Ordinal))
            .ToList();
        InvoiceBuyer.SelectedItem = keep is string s && InvoiceBuyer.Items.Contains(s) ? s : AllBuyers;

        ApplyInvoiceFilter();
    }

    private void InvoiceFilter_Changed(object sender, RoutedEventArgs e) => ApplyInvoiceFilter();

    private void ClearInvoiceSearch_Click(object sender, RoutedEventArgs e)
    {
        InvoiceSearch.Clear();
        InvoiceSearch.Focus();
    }

    private void ClearInvoiceFilters_Click(object sender, RoutedEventArgs e)
    {
        InvoiceDateFilter.SelectedDate = null;   // no date chosen means every date
        if (InvoiceBuyer.Items.Count > 0) InvoiceBuyer.SelectedIndex = 0;
        InvoiceSearch.Clear();
        ApplyInvoiceFilter();
    }

    /// <summary>
    /// Narrows what is listed. No query runs — the same invoices are already in memory, which is
    /// why the count above the list always describes the list under it.
    ///
    /// Status matches the badge word rather than the raw column: the grid shows "Overdue", and a
    /// filter that cannot find what is written on screen is not a filter.
    /// </summary>
    private void ApplyInvoiceFilter()
    {
        if (InvoiceGrid is null) return;

        string buyer = FilterChoice(InvoiceBuyer);
        string term = InvoiceSearch?.Text.Trim() ?? "";

        // A calendar, the same control Sales entry picks a date with. Nothing chosen means every
        // date, which is what Clear puts it back to -- so the page opens showing the lot.
        DateOnly? on = InvoiceDateFilter?.SelectedDate is { } picked
            ? DateOnly.FromDateTime(picked) : null;

        var shown = _invoices
            // ONLY CONFIRMED SALES REACH THIS PAGE, and this is the line that guarantees it. A memo
            // is work in progress, not a sale, and it is filtered out before anything else is
            // applied -- so no setting on this page can bring drafts back. Unconfirmed entries are
            // listed on Sales entry, which is where they are written.
            .Where(i => i.Status != InvoiceStatus.DRAFT)
            // Date, in place of the status filter that used to sit here. Measured against
            // invoice_date, the same column the DATE column prints, so a row that is on screen is
            // a row the filter agrees with.
            .Where(i => on is not { } day || i.InvoiceDate == day)
            .Where(i => buyer.Length == 0 || i.BuyerName == buyer)
            .Where(i => term.Length == 0
                        || (i.InvoiceNo ?? "").Contains(term, StringComparison.OrdinalIgnoreCase)
                        || (i.BuyerName ?? "").Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (InvoiceSearchClear is not null)
            InvoiceSearchClear.Visibility = string.IsNullOrEmpty(InvoiceSearch?.Text)
                ? Visibility.Collapsed : Visibility.Visible;

        InvoiceGrid.ItemsSource = shown;

        // The figures go in the page header, where every other page keeps its totals. They used to
        // sit on their own line between the filters and the table, which cost a row of invoices to
        // say what the header could say for free.
        // Cancelled invoices owe nothing. v_invoice still reports their full amount as
        // outstanding, which made this total disagree with Receivables and the Dashboard --
        // both of which already exclude them.
        decimal owed = shown.Sum(i => i.Outstanding);
        InvoiceSubtitle.Text = shown.Count == 0
            ? "Search, edit, post, receipts"
            : $"{Plural(shown.Count, "invoice")}{ImportedSplit(shown.Select(i => i.InvoiceNo))} "
              + $"· {Money.Short(owed)} outstanding";

        // The line above the table earns its space only when it has something the header cannot
        // say: that the filters matched nothing.
        InvoiceCount.Text = shown.Count == 0
            ? NoFilterMatch
            : "Select an invoice to record a receipt, print or cancel it";
    }

    /// <summary>
    /// Makes a star column re-share the width available to it. A DataGrid star column keeps the
    /// width it computed before the grid changed size, so a drawer opening beside it leaves the
    /// column either overflowing or — more often — well short, with dead space to its right.
    ///
    /// Two dispatcher passes, not one: setting Auto and star back to back in a single callback
    /// leaves the column exactly where it was, because the grid never measures the Auto state and
    /// the star has nothing to re-share from. Auto has to survive one layout pass first.
    /// </summary>
    private void ResharStar(DataGridColumn? column)
    {
        if (column is null) return;
        Dispatcher.BeginInvoke(() =>
        {
            column.Width = DataGridLength.Auto;
            Dispatcher.BeginInvoke(
                () => column.Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                DispatcherPriority.Loaded);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Fills the detail drawer from the selected row. Every summary figure is already on the
    /// VInvoice the grid is bound to, so the drawer opens without waiting; only the receipt history
    /// is fetched, and it is appended after the summary is already showing.
    /// </summary>
    private async void InvoiceRow_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (InvoiceDetailCard is null) return;

        bool open = InvoiceGrid.SelectedItem is VInvoice;
        InvoiceDetailCard.DataContext = InvoiceGrid.SelectedItem;
        InvoiceDetailCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;

        // Editing is a draft-only action, so the button is lit only for a draft. A posted invoice
        // has already moved stock and reopening it would let the same carats go out twice.
        if (EditDraftButton is not null)
        {
            var sel = InvoiceGrid.SelectedItem as VInvoice;
            bool draft = sel is { Status: InvoiceStatus.DRAFT };

            // Any POSTED invoice can be corrected, imported ones included (0040, 0042). An
            // imported invoice carries no stock movements of its own -- its carats are already
            // out of the imported opening balance -- so the database moves only the DIFFERENCE
            // its correction makes, as a signed ADJUST -- which is what makes this safe to enable.
            // before 0042 it would have deducted every carat on the invoice a second time.
            bool imported = Repo.IsImported(sel?.InvoiceNo);
            bool posted = sel is { Status: InvoiceStatus.POSTED };

            EditDraftButton.IsEnabled = draft || posted;
            // Off DRAFT, not off "is it enabled". posted is already false for an imported
            // invoice -- so keying the caption off it called MIG-2, a SALE, an "Edit memo",
            // which is the one thing it is not. The status decides the word; whether the
            // button is lit is a separate question the tooltip answers.
            EditDraftButton.Content = draft ? "Edit memo" : "Update invoice";
            EditDraftButton.ToolTip = (posted, imported, draft) switch
            {
                (true, true, _) =>
                    "Open this imported sale to update it. Its carats are already in the opening "
                    + "balance, so saving moves only the difference the correction makes.",
                (true, false, _) =>
                    "Open this posted invoice to update it. Saving rewrites its stock movements in one step.",
                (false, _, true) => "Open this memo in Sales entry",

                // Cancelled, and anything else that is neither. Names the path that DOES work:
                // the old text said only what was refused, which is no help to somebody holding
                // an invoice with a wrong figure on it.
                _ => "Only a memo or a posted sale can be edited. A cancelled invoice has already "
                     + "had its stock returned, so there is nothing to correct.",
            };
        }

        // Hand the layout to the size handler rather than setting the two column widths here.
        // It does the same thing AND re-shares the star column, which opening the drawer needs
        // just as much as a resize does: the split itself does not change width when the drawer
        // appears, so SizeChanged never fires, the star column kept whatever it had computed
        // during an intermediate pass, and the list sat 296px short of its own card.
        InvoiceSplit_SizeChanged(InvoiceSplit, null!);

        // A summary, not the invoice. Amount, what has been received against it, what is still
        // owed and when it was due — enough to decide whether to take a payment. Carats, rates,
        // broker splits and document details belong on the printed bill, which carries them all.
        if (InvoiceGrid.SelectedItem is not VInvoice inv)
        {
            InvoiceFacts.ItemsSource = null;
            ShowInvoiceLines(null);
            return;
        }

        // A receipt only means something on a posted invoice that still owes; the amount starts at
        // what is owed, as on Receivables. Receipt_Click checks all of this again.
        // Off this page on request (Nov 2026): payments are recorded on Receivables. Receipt_Click
        // and its controls stay in the tree, hidden.
        ReceiptPanel.Visibility = Visibility.Collapsed;

        var facts = new List<object>
        {
            new { Label = "Amount", Value = Money.Short(inv.AmountTotal) },
            new { Label = "Received", Value = Money.Short(inv.Received) },
            new { Label = "Outstanding", Value = Money.Short(inv.Outstanding) },
            new { Label = "Due", Value = DueLabel(inv) },
        };
        InvoiceFacts.ItemsSource = facts;

        InvoiceSplit_SizeChanged(InvoiceSplit, null!);

        // ── the lines, BEFORE the receipts ────────────────────────────────────
        //
        // Order is the whole fix. Both are detail reads for the same invoice, but the receipts read
        // below returns early twice -- once when it throws, once when the selection has moved on --
        // and with the lines behind those returns, either one left the PREVIOUS invoice's lines
        // sitting under this invoice's header. Click a one-line invoice, then a two-line one, and
        // the panel still read "1 LINE": exactly the "the second row was not saved" this panel was
        // added to answer, produced by the panel itself.
        //
        // Cleared first, so a read that fails or is overtaken leaves the panel EMPTY rather than
        // confidently wrong. An empty panel is visibly a panel that has not loaded; a stale one is
        // indistinguishable from a correct one.
        ShowInvoiceLines(null);

        List<VSalesLine> lines;
        // Swallowed into an empty list rather than a dialog: this runs on every click through the
        // list, and a connection that drops must not put a modal in front of somebody scrolling.
        try { lines = await Repo.LinesAsync(inv.InvoiceId); }
        catch { lines = []; }

        // The selection can have moved on while that round trip was in flight.
        if ((InvoiceGrid.SelectedItem as VInvoice)?.InvoiceId != inv.InvoiceId) return;
        ShowInvoiceLines(lines);

        // The receipt history, appended once it arrives. "Received 50,000" says a total and nothing
        // else — not when, not how, not whether it was one payment or six — even though receipt
        // carries all of it. This is the only place that reads the table back.
        //
        // Awaited after the summary is already on screen, so picking a row still feels instant, and
        // guarded on the selection not having moved on: on a fast scroll through the list the reads
        // return out of order, and the last one to arrive would otherwise win.
        long selected = inv.InvoiceId;
        List<Receipt> receipts;
        try { receipts = await Repo.ReceiptsAsync(selected); }
        catch (Exception) { return; }                       // the summary stands; no error banner for a detail read

        if ((InvoiceGrid.SelectedItem as VInvoice)?.InvoiceId != selected) return;

        foreach (var r in receipts)
            facts.Add(new
            {
                Label = $"Receipt · {r.ReceiptDate.ToString(DayMonthYear)}"
                        + (string.IsNullOrWhiteSpace(r.Method) ? "" : $" · {r.Method}"),
                Value = Money.Short(r.Amount),
            });

        // ItemsSource is a plain List, so it has to be re-set rather than mutated in place.
        InvoiceFacts.ItemsSource = null;
        InvoiceFacts.ItemsSource = facts;
        InvoiceSplit_SizeChanged(InvoiceSplit, null!);
    }

    // ── Deal Details drawer ─────────────────────────────────────────────────
    //
    // The deal is the LINE's since it stopped being six fields in the header, and this is where one
    // line's deal is edited. Beside the table, never over it: the desk is comparing this row's
    // terms against the rows around it, and an overlay would cover the thing being compared to.

    /// <summary>
    /// The line the drawer is editing. Null when it is shut.
    ///
    /// The row ITSELF, so Save knows where to write and so pressing Edit on another row can simply
    /// re-point at that one.
    /// </summary>
    private SaleLine? _dealLine;

    /// <summary>
    /// What the drawer's fields are bound to: a scratch line carrying a COPY of the deal.
    ///
    /// A copy, and this is the whole reason it exists. Bound straight to the row, every keystroke
    /// in the drawer would be an edit -- a half-typed buyer would redden the row, a changed weight
    /// would re-reserve stock, and Cancel would have nothing left to undo. Nothing reaches the line
    /// until Save Details.
    ///
    /// A SaleLine rather than six loose properties, so the drawer binds to exactly the names the
    /// grid does and TakeDealFrom moves the whole deal in one call.
    /// </summary>
    public SaleLine? DealDraft
    {
        get => _dealDraft;
        private set
        {
            _dealDraft = value;
            // The drawer's DataContext binds to this by name, so it has to announce itself.
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DealDraft)));
        }
    }

    private SaleLine? _dealDraft;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    /// 420px: two fields side by side, and the eleven-column table still readable beside it.
    private const double DealDrawerWidth = 360;   // was 420: the table beside it keeps more of its columns

    /// <summary>
    /// The drawer's broker list: "No broker" first, then the brokers. One collection, kept and only
    /// refilled when the brokers change, so PickerSearch's wrap over it is never undone (PointAt).
    /// </summary>
    private readonly System.Collections.ObjectModel.ObservableCollection<PartyRef> _brokerChoices = [];

    private System.Collections.ObjectModel.ObservableCollection<PartyRef> BrokerChoices()
    {
        var want = new[] { PartyRef.NoBroker }.Concat(_invoice.Brokers).ToList();
        if (!_brokerChoices.SequenceEqual(want))
        {
            _brokerChoices.Clear();
            foreach (var b in want) _brokerChoices.Add(b);
        }
        return _brokerChoices;
    }

    /// "No broker" means no broker's cut either: the percentage goes to 0 with it.
    private void BrokerPicker_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (BrokerPicker.SelectedItem is PartyRef { IsNoBroker: true } && DealDraft is { } draft)
            draft.DealBrokerPct = 0;
    }

    private void EditDeal_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SaleLine line) return;

        // Pressing Edit on a second row while the drawer is open re-points it rather than opening
        // a second one. Whatever was typed into the old row's draft is dropped, which is the same
        // thing Cancel does -- the title says which line is being edited, so nothing is ambiguous.
        _dealLine = line;

        // THE LISTS, FRESH, EVERY TIME THE DRAWER OPENS.
        //
        // Assigned rather than bound, like every other picker in this app -- and here it is not a
        // preference. PickerSearch answers a control's first use by replacing ItemsSource with its
        // own filtered view, and a local value overwrites a binding for good. Bound, these three
        // were left holding a view over whichever InvoiceEntry existed the first time they were
        // opened, while ResetEntry and LoadPartiesAsync went on clearing and refilling a different
        // one. Refreshing that stranded view is what threw NullReferenceException out of
        // ListCollectionView.InternalCount, over and over, until the app gave up.
        //
        // Re-pointing on every open costs nothing and means the lists can never be a screen behind
        // the entry they belong to.
        // WithTyped: a name typed on this line only (Dec 2026) rides on a copy, never the shared list.
        PointAt(BuyerPicker, PickerSearch.WithTyped(_invoice.Buyers, line.DealBuyer));
        PointAt(BrokerPicker, PickerSearch.WithTyped(BrokerChoices(), line.DealBroker));
        PointAt(DocTypePicker, _invoice.DocTypes);

        // FORGET THE LAST LINE. One drawer serves every row, so these controls carry state that
        // belongs to whichever line was open before -- the typed text, and PickerSearch's memory of
        // the last real selection. Left in place, opening a line WITH a buyer and then one WITHOUT
        // showed the first line's buyer in the box, and leaving the field put it back as a genuine
        // selection: a buyer nobody chose, written onto a line that had none.
        PickerSearch.Reset(BuyerPicker);
        PickerSearch.Reset(BrokerPicker);

        var draft = new SaleLine();
        draft.TakeDealFrom(line);
        ApplyFigures(line, draft);                    // the line's own fields too (Nov 2026)
        draft.Recalculate(draft.DealBrokerPct);
        draft.PropertyChanged += DraftFigure_Changed;
        DealDatePicker.BlackoutDates.Clear();
        DealDraft = draft;

        DealDrawerTitle.Text = $"Line #{_invoice.Lines.IndexOf(line) + 1} — Edit line";
        ShowDealProblem(null);
        OpenDealDrawer(true);

        // Keyboard-first: the buyer when the line has none (the usual reason to open it), else the
        // first field of the line.
        if (line.DealBuyer is null) BuyerPicker.Focus(); else EditSizePicker.Focus();
    }

    /// The fields the table shows, from one line to another. Grade before Size: a grade that does
    /// not use the size clears it, so the other order would lose the size.
    public static void ApplyFigures(SaleLine from, SaleLine to)
    {
        if (from.Grade is { } g) to.Grade = g;
        if (from.Size is { } z) to.Size = z;
        to.GrossWeightCt = from.GrossWeightCt;
        to.SelectionCt = from.SelectionCt;
        to.PricePerCt = from.PricePerCt;
        to.ExRate = from.ExRate;
        to.Less1Pct = from.Less1Pct;
        to.Less2Pct = from.Less2Pct;
        to.Remark = from.Remark;
    }

    private static bool FiguresDiffer(SaleLine a, SaleLine b) =>
        a.Grade != b.Grade || a.Size != b.Size || a.GrossWeightCt != b.GrossWeightCt
        || a.SelectionCt != b.SelectionCt || a.PricePerCt != b.PricePerCt || a.ExRate != b.ExRate
        || a.Less1Pct != b.Less1Pct || a.Less2Pct != b.Less2Pct || (a.Remark ?? "") != (b.Remark ?? "");

    /// Rej ct and Amount in the drawer follow what is typed, worked out exactly as the table does.
    private void DraftFigure_Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is SaleLine d && e.PropertyName is nameof(SaleLine.GrossWeightCt) or nameof(SaleLine.SelectionCt)
                or nameof(SaleLine.PricePerCt) or nameof(SaleLine.ExRate) or nameof(SaleLine.Less1Pct)
                or nameof(SaleLine.Less2Pct) or nameof(SaleLine.DealBrokerPct) or nameof(SaleLine.Grade)
                or nameof(SaleLine.Size))
            d.Recalculate(d.DealBrokerPct);
    }

    /// The Remark icon: Edit sale, or on a confirmed (imported) sale its remark, read-only.
    private void RemarkIcon_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SaleLine line) return;
        string what = $"{line.Grade?.ShortName ?? "No grade"} \u00D7 {(line.Size is { } z ? SizeNames.Short(z.Code) : "no size")}"
                    + $" \u00B7 {line.GrossWeightCt:N2} ct \u00B7 {line.DealBuyerName}"
                    + (line.SourceInvoiceNo is { } no ? $" \u00B7 {no}" : "");

        // A confirmed sale's remark is saved onto its posted line (Dec 2026).
        var dialog = new RemarkDialog(line.Remark, what) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if ((line.Remark ?? "") == (dialog.Remark ?? "")) return;
        if (line.IsConfirmedSale) { _ = SaveConfirmedRemarkAsync(line, dialog.Remark); return; }
        line.Remark = dialog.Remark;          // the same property the table and Edit sale write
        Say(dialog.Remark is null ? "Remark removed" : "Remark saved", ok: true, popup: false);
    }

    /// A date typed by hand that is not a date. Past dates are allowed again (30 Nov 2026).
    private void DealDate_Invalid(object? sender, DatePickerDateValidationErrorEventArgs e)
    {
        ShowDealProblem($"\"{e.Text}\" is not a date. Use dd-mm-yyyy, or pick it from the calendar.");
        e.ThrowException = false;
    }

    private void CancelDeal_Click(object sender, RoutedEventArgs e)
    {
        // CLOSING ASKS, and it offers the thing the desk usually meant.
        //
        // The drawer edits a copy, so Cancel and the ✕ both leave the line exactly as it was --
        // correct, and silent: type a buyer, press ✕, and the row still reads "No buyer" with
        // nothing said about why. A Yes/No over "lose the change?" was the wrong question too; the
        // answer wanted is nearly always "no, save it", and that was not on offer. Two doors, both
        // named after what they do, on request.
        if (_dealLine is { } line && DealDraft is { } draft)
        {
            int n = _invoice.Lines.IndexOf(line) + 1;
            bool changed = draft.DealKey != line.DealKey || FiguresDiffer(draft, line);

            if (AppDialog.Confirm(this,
                    title: $"Line #{n} — Edit line",
                    headline: changed ? "This line has been changed" : "Close without changing this line?",
                    subhead: draft.DealBuyerName,
                    facts:
                    [
                        ("Buyer", draft.DealBuyerName),
                        ("Broker", draft.DealBroker?.Name ?? "—"),
                        ("Terms", draft.DealTerms),
                        ("Date", draft.DealDate.ToString("dd MMM yyyy")),
                    ],
                    emphasis: changed
                        ? "Save writes these onto the line. Close leaves the line exactly as it was."
                        : "Nothing has been changed, so both doors leave the line as it is.",
                    listTitle: null, bullets: null,
                    primaryText: "Save",
                    secondaryText: "Close"))
            {
                // The SAME save the button runs, so a missing buyer is refused here exactly as it is
                // there -- the drawer stays open with the reason under the field rather than closing
                // on a deal that cannot be written.
                SaveDeal_Click(sender, e);
                return;
            }
        }

        // The drawer hides BEFORE the draft is dropped. Clearing first blanked every field for one
        // frame while the panel was still on screen, which read as the values having been wiped.
        OpenDealDrawer(false);
        if (DealDraft is { } dropped) dropped.PropertyChanged -= DraftFigure_Changed;
        _dealLine = null;
        DealDraft = null;
        Say("Edit closed — the line is unchanged", neutral: true);
        FocusGrid();
    }

    private void SaveDeal_Click(object sender, RoutedEventArgs e)
    {
        PickerSearch.Settle(BuyerPicker, BrokerPicker);   // a name typed and saved with Enter
        if (_dealLine is not { } line || DealDraft is not { } draft) return;

        // Checked HERE as well as on the line, because a drawer that accepts a value and then
        // leaves a red row behind has explained nothing. Same rules, said where the field is.
        if (draft.DealBuyer is null)
        { ShowDealProblem("Pick a buyer. Every line has to say who it is sold to."); BuyerPicker.Focus(); return; }
        if (draft.DealTermsDays is < 0 or > 365)
        { ShowDealProblem("Terms must be between 0 and 365 days."); TermsBox.Focus(); return; }
        if (draft.DealBrokerPct is < 0 or > 100)
        { ShowDealProblem("Broker % must be between 0 and 100."); BrokerPctBox.Focus(); return; }

        if (draft.DealBroker?.IsNoBroker == true) draft.DealBroker = null;   // a choice, never stored
        line.TakeDealFrom(draft);
        // The line's own fields, through the same properties the table cells set, so stock holds and
        // totals follow exactly as if they had been typed in the row. Only what changed is written.
        if (FiguresDiffer(draft, line))
        {
            if (draft.Grade is { } g && g != line.Grade) line.Grade = g;
            if (draft.Size is { } z && z != line.Size) line.Size = z;
            if (line.GrossWeightCt != draft.GrossWeightCt) line.GrossWeightCt = draft.GrossWeightCt;
            if (line.SelectionCt != draft.SelectionCt) line.SelectionCt = draft.SelectionCt;
            if (line.PricePerCt != draft.PricePerCt) line.PricePerCt = draft.PricePerCt;
            if (line.ExRate != draft.ExRate) line.ExRate = draft.ExRate;
            if (line.Less1Pct != draft.Less1Pct) line.Less1Pct = draft.Less1Pct;
            if (line.Less2Pct != draft.Less2Pct) line.Less2Pct = draft.Less2Pct;
            if ((line.Remark ?? "") != (draft.Remark ?? "")) line.Remark = draft.Remark;
        }
        draft.PropertyChanged -= DraftFigure_Changed;

        // The same deal goes to every line that has NO BUYER YET, on request: several lines typed
        // for one buyer take it from the first save. A line already sold to someone keeps its own
        // deal, so one entry can still bill several buyers.
        int alsoFilled = 0;
        foreach (var other in _invoice.Lines.Where(l => l != line && l.DealBuyer is null))
        {
            other.TakeDealFrom(draft);
            if (!other.IsBlank) alsoFilled++;
        }

        _invoice.Recalculate();          // the percentage is part of the deal, so amounts move with it
        RefreshActionStates();

        int n = _invoice.Lines.IndexOf(line) + 1;
        OpenDealDrawer(false);
        _dealLine = null;
        DealDraft = null;

        // Names what it will MEAN, not just that it saved: how many invoices this entry now writes
        // is the one consequence of a deal change that is not visible on the row itself.
        int deals = _invoice.Deals.Count;
        Say($"Line {n} saved · {line.DealBuyerName} · {line.DealTerms}"
            + (alsoFilled > 0 ? $" · also applied to {alsoFilled} line(s) with no buyer" : "")
            + (deals > 1 ? $" — this entry now writes {deals} invoices" : ""), ok: true);
        ShowEntryBanner($"Line {n} saved — {line.DealBuyerName}",
            $"{line.DealSummary}"
            + (alsoFilled > 0 ? $". Also applied to {alsoFilled} line(s) that had no buyer" : "")
            + (deals > 1 ? $". This entry will create {deals} invoices, one per deal" : "") + ".");

        RegroupIfStale();
        FocusGrid();
    }

    /// <summary>
    /// Points a picker at a list, and only when it is not already showing it.
    ///
    /// ONLY WHEN IT DIFFERS, and that is the whole point. PickerSearch answers a control's first
    /// use by replacing ItemsSource with its own filtered view; assigning the raw list again on
    /// every open would undo that wrap each time, so the search would be off until the drop-down
    /// had been opened once more. Comparing against the view's SOURCE sees through the wrap, so a
    /// re-open leaves a working picker alone and a NEW entry still re-points it.
    /// </summary>
    private static void PointAt(ComboBox picker, System.Collections.IEnumerable list)
    {
        object? showing = picker.ItemsSource is System.ComponentModel.ICollectionView view
            ? view.SourceCollection
            : picker.ItemsSource;

        if (!ReferenceEquals(showing, list)) picker.ItemsSource = list;
    }

    private void ShowDealProblem(string? message)
    {
        if (DealProblem is null) return;
        DealProblemText.Text = message ?? "";
        DealProblem.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenDealDrawer(bool open)
    {
        if (DealDrawer is null) return;
        DealDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        EntrySplit_SizeChanged(EntrySplit, null!);
    }

    /// <summary>
    /// Gives the drawer its column, or takes it away when the window is too narrow to carry both.
    ///
    /// Same shape as the Invoices and Stock splits. The floor is what the lines table needs before
    /// its own columns start mangling; below it the drawer stands down rather than squeezing the
    /// grid it exists to sit beside.
    /// </summary>
    private void EntrySplit_SizeChanged(object sender, SizeChangedEventArgs? e)
    {
        if (DealDrawer is null || DealDrawerCol is null) return;

        bool open = DealDrawer.Visibility == Visibility.Visible;
        double width = e?.NewSize.Width ?? EntrySplit.ActualWidth;
        if (width <= 0) return;

        bool room = width - DealDrawerWidth - 16 >= 720;
        bool showing = open && room;

        DealDrawerCol.Width = new GridLength(0);   // the drawer floats over the table now (Nov 2026)
        DealDrawerGap.Width = new GridLength(0);

        // OPEN BUT WITH NOWHERE TO GO. Collapsing it silently would make Edit look broken, so it
        // says why, once, and the drawer stays "open" so widening the window brings it back.
        _ = showing;                               // no column to give, so nothing to refuse
    }

    /// The caret goes back to the table after the drawer closes: this screen is keyboard-first and
    /// leaving focus on a hidden control means the next keystroke goes nowhere.
    private void FocusGrid()
    {
        if (Grid.Items.Count > 0 && Grid.CurrentCell.Column is null)
            Grid.CurrentCell = new DataGridCellInfo(Grid.Items[0], Grid.Columns[0]);

        // Back to the left edge. Edit lives in Deal Details at the far right, so opening the drawer
        // scrolled the table there and closing it left it there: the tick and Size columns off
        // screen and Grade cut to "rade", which read as a broken table.
        if ((Grid.CurrentItem ?? (Grid.Items.Count > 0 ? Grid.Items[0] : null)) is { } row)
            Grid.ScrollIntoView(row, Grid.Columns[0]);
        Grid.Focus();
    }

    /// <summary>
    /// The lines on the selected invoice, and how many of them. Null clears the panel.
    ///
    /// Its own method, and the ROWS are the argument rather than an invoice id, so "two lines draw
    /// as two rows" can be checked without a database. That is the half of the round trip that had
    /// no test at all -- the payload side has counted its rows since the report came in the first
    /// time -- and it is the half the "only one row was saved" report was actually about.
    /// </summary>
    private void ShowInvoiceLines(IReadOnlyList<VSalesLine>? lines)
    {
        if (InvoiceLinesGrid is null) return;

        InvoiceLinesGrid.ItemsSource = lines;
        InvoiceLinesHeading.Text = lines?.Count switch
        {
            null => "LINES",
            1 => "1 LINE",
            _ => $"{lines.Count} LINES",
        };

        CapInvoiceLinesHeight(lines?.Count ?? 0);
    }

    /// <summary>Ten rows, then the table holds its height and scrolls. On request, Sept 2026.</summary>
    private const int InvoiceLinesVisibleRows = 10;

    /// <summary>
    /// Holds the lines table at ten rows and lets it scroll past that.
    ///
    /// MEASURED, NOT A NUMBER IN THE MARKUP. A MaxHeight in XAML is a guess at the row height, and
    /// a guess that is wrong by a few pixels shows a half row at the bottom -- which reads as a
    /// clipped table rather than a scrolling one, and would break again the first time the theme
    /// changes a font size or a cell padding. The header and the first realised row report their
    /// own heights, so the cap is exactly ten rows whatever they are.
    ///
    /// AFTER LAYOUT, at Loaded priority: the containers do not exist until the grid has arranged
    /// the items just assigned, and ActualHeight is zero before that.
    ///
    /// UNDER TEN ROWS THE CAP IS REMOVED, not merely unreached. Leaving a MaxHeight on a short
    /// table is invisible until somebody changes the row height, and then a three-line invoice
    /// starts scrolling for no reason.
    ///
    /// THE WHEEL, which is the reason the previous cap was taken out (see the markup): a scrollbar
    /// inside the drawer's own scrollbar fought it for the wheel, and the drawer stopped moving
    /// whenever the pointer was over the table. The grid keeps CanContentScroll="False" so it
    /// scrolls by pixel, and InnerWheel -- the same handler the Bucket ledger uses -- hands the
    /// wheel back to the drawer once this table has reached its end.
    /// </summary>
    private void CapInvoiceLinesHeight(int rows)
    {
        if (InvoiceLinesGrid is null) return;

        if (rows <= InvoiceLinesVisibleRows)
        {
            InvoiceLinesGrid.MaxHeight = double.PositiveInfinity;
            ScrollViewer.SetVerticalScrollBarVisibility(InvoiceLinesGrid, ScrollBarVisibility.Disabled);
            return;
        }

        ScrollViewer.SetVerticalScrollBarVisibility(InvoiceLinesGrid, ScrollBarVisibility.Auto);

        // ON EVERY LAYOUT PASS UNTIL IT WORKS, not once after a delay.
        //
        // A single deferred attempt is not enough, and the reason is worth stating: the rows have
        // no height until the grid has ARRANGED them, and it cannot arrange them while the detail
        // panel is still collapsed. Selecting an invoice fills the lines and reveals the panel, and
        // nothing guarantees which of those the layout system gets to first -- measured at row
        // height 0, which left MaxHeight at infinity and the cap silently never applied.
        //
        // LayoutUpdated fires after each pass, so this simply waits for the one where the rows are
        // real, sets the height and unhooks itself. It detaches the previous attempt first: a
        // handler per invoice click would otherwise pile up on the same grid.
        InvoiceLinesGrid.LayoutUpdated -= _capInvoiceLines;
        _capInvoiceLines = (_, _) =>
        {
            if (InvoiceLinesGrid?.ItemContainerGenerator.ContainerFromIndex(0)
                    is not DataGridRow first || first.ActualHeight <= 0) return;   // not arranged yet

            // The column headers sit above the rows and are not scrolled away, so they are part of
            // the height the table must be given, not part of the ten.
            double header =
                Descendant<System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter>(InvoiceLinesGrid)
                    ?.ActualHeight ?? 0;

            InvoiceLinesGrid.MaxHeight = header + (first.ActualHeight * InvoiceLinesVisibleRows);
            InvoiceLinesGrid.LayoutUpdated -= _capInvoiceLines;
        };
        InvoiceLinesGrid.LayoutUpdated += _capInvoiceLines;
    }

    /// The pending height measurement, held so a second invoice click replaces it rather than
    /// stacking another handler on the same grid.
    private EventHandler? _capInvoiceLines;

    /// <summary>
    /// Once the lines table has scrolled as far as it can, the wheel goes back to the drawer.
    ///
    /// Without this the drawer stops dead whenever the pointer is over the table: a ScrollViewer
    /// that cannot scroll further does not pass the wheel up, so the detail panel became unusable
    /// around its own middle. It is why the previous ten-row cap was removed rather than fixed.
    ///
    /// Same shape as InnerWheel, which does this for the Dashboard, but pointed at this drawer:
    /// InnerWheel names DashScroll outright and would scroll the wrong panel from here.
    /// </summary>
    private void InvoiceLinesWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || InvoiceDetailScroll is null) return;

        if (Descendant<ScrollViewer>((DependencyObject)sender) is { } inner)
        {
            bool up = e.Delta > 0 && inner.VerticalOffset > 0.5;
            bool down = e.Delta < 0 && inner.VerticalOffset < inner.ScrollableHeight - 0.5;
            if (up || down) return;                      // the table still has room of its own
        }

        e.Handled = true;
        InvoiceDetailScroll.ScrollToVerticalOffset(InvoiceDetailScroll.VerticalOffset - e.Delta);
    }

    /// The due date, with the lateness appended only when there is any — a bare "0 days overdue"
    /// on a bill due today reads as a fault.
    private static string DueLabel(VInvoice inv)
    {
        string due = inv.DueDate.ToString(DayMonthYear);
        return inv.IsOverdue ? $"{due} · {inv.DaysOverdue:N0} days overdue" : due;
    }

    // 280, not 330: the drawer is a four-line summary and two actions now, and every pixel it
    // gives back is a pixel of invoice list.
    private const double InvoiceDrawerWidth = 280;

    private void CloseInvoiceDetail_Click(object sender, RoutedEventArgs e) => InvoiceGrid.UnselectAll();

    /// The drawer keeps its width; the list gives way, down to the MinWidth on its column.
    private void InvoiceSplit_SizeChanged(object sender, SizeChangedEventArgs? e)
    {
        if (InvoiceDetailCard is null) return;

        bool open = InvoiceDetailCard.Visibility == Visibility.Visible;
        double width = e?.NewSize.Width ?? InvoiceSplit.ActualWidth;
        if (width <= 0) return;

        // Below this the list would be narrower than its own columns, so the drawer stands down.
        // 490, not 420: the LINES column (0046) added 70px of floor, and this figure has to move
        // with the columns or the drawer opens onto a list that can no longer draw its own cells.
        bool room = width - InvoiceDrawerWidth - 16 >= 490;
        bool showing = open && room;
        InvoiceDetailCol.Width = new GridLength(showing ? InvoiceDrawerWidth : 0);
        InvoiceDetailGap.Width = new GridLength(showing ? 16 : 0);
        InvoiceDetailCard.Visibility = showing ? Visibility.Visible : Visibility.Collapsed;

        // All seven columns fit beside the drawer — 700px of fixed columns plus a star for the
        // buyer — but only if the star actually re-shares. A DataGrid star column keeps the width
        // it computed before the grid narrowed, so opening the drawer left Buyer at its old size
        // and pushed Amount, Outstanding and Due off the right edge behind a scrollbar.
        //
        // Auto makes the column re-derive; star then divides what is left. Queued at Loaded so it
        // runs after this layout pass rather than inside it.
        ResharStar(ColBuyer);
    }

    private async void Receipt_Click(object sender, RoutedEventArgs e)
    {
        if (InvoiceGrid.SelectedItem is not VInvoice invoice) { Field(InvoiceGrid, "Select an invoice first"); return; }
        // A cancelled invoice has had its stock returned and owes nothing. Cash booked against it
        // lands in the receipt ledger against a document that no longer exists.
        if (invoice.Status == InvoiceStatus.CANCELLED) { Say("That invoice is cancelled — nothing can be received against it"); return; }

        // A draft is not a debt yet: it carries no invoice number and its amount is still being
        // typed. Cash was being booked against one holding 0.00, which put the outstanding at -1.00
        // and left the receivables ledger owing money to a document that had never been issued.
        if (invoice.Status != InvoiceStatus.POSTED)
        { Say("That invoice is not posted yet — post it before recording a receipt"); return; }

        if (!decimal.TryParse(ReceiptAmount.Text, out decimal amount) || amount <= 0)
        { Field(ReceiptAmount, "Enter a receipt amount"); return; }

        // Paying more than is owed is allowed (Dec 2026): the outstanding goes negative and shows
        // as a credit. A settled invoice still takes nothing more.
        if (invoice.Outstanding <= 0)
        {
            Say($"{invoice.InvoiceNo} is already settled — nothing is outstanding");
            ReceiptAmount.Focus();
            ReceiptAmount.SelectAll();
            return;
        }

        string method = (ReceiptMethod.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "CASH";

        string? failure;
        using (Busy(RecordReceipt, "Recording…", RefreshCatalogue, RecordReceipt, CancelInvoiceButton))
        {
            failure = await Repo.ReceiptAsync(invoice.InvoiceId, amount, method);
        }
        if (failure is not null) { Say(failure); return; }

        ReceiptAmount.Text = "";
        Say($"Receipt recorded · {amount:N2} {method}", ok: true);
        LoadInvoices_Click(sender, e);
    }

    private async void CancelInvoice_Click(object sender, RoutedEventArgs e)
    {
        if (InvoiceGrid.SelectedItem is not VInvoice invoice) { Field(InvoiceGrid, "Select an invoice first"); return; }

        // Already cancelled: the RPC would refuse it anyway, and asking for a reason first makes
        // the user do work before being told no.
        if (invoice.Status == InvoiceStatus.CANCELLED) { Say("That invoice is already cancelled"); return; }

        // Name the invoice being reversed. "Cancel invoice" alone, with the selection off-screen on
        // a long list, is how the wrong one gets cancelled.
        //
        // AppDialog.Confirm, like every other destructive prompt in the app. This was the last
        // plain MessageBox left, and it guarded the one action that cannot be undone — so the least
        // legible prompt in the app sat in front of the most irreversible step. A facts table also
        // shows the figures the decision actually turns on: what is owed, and whether the buyer has
        // already paid against it.
        var facts = new List<(string, string)>
        {
            ("Invoice", invoice.InvoiceNo ?? "—"),
            ("Buyer", invoice.BuyerName ?? "—"),
            ("Amount", Money.Exact(invoice.AmountTotal)),
            ("Outstanding", Money.Exact(invoice.Outstanding)),
        };

        var bullets = new List<string>
        {
            "The invoice is marked CANCELLED. It stops counting towards Receivables and the Dashboard.",
            "The carats it sold are returned to stock as compensating entries — the original "
            + "movements stay in the ledger, which is append-only.",
            "Nothing can be received against it afterwards, and the invoice number is not reused.",
        };

        // Money already received is the one fact that turns a routine cancellation into a
        // conversation with the buyer, so it is said outright rather than left to be inferred from
        // Amount minus Outstanding.
        decimal received = invoice.AmountTotal - invoice.Outstanding;
        if (received > 0)
            bullets.Add($"{Money.Exact(received)} has already been received against this invoice. "
                      + "Cancelling does not refund it.");

        if (!AppDialog.Confirm(this,
                title: "Cancel invoice",
                headline: $"Cancel {invoice.InvoiceNo}?",
                subhead: invoice.BuyerName,
                facts: facts,
                emphasis: "This cannot be undone.",
                listTitle: "What happens",
                bullets: bullets,
                primaryText: "Cancel invoice",
                secondaryText: "Keep it"))
            return;

        // AppFormDialog, not Prompt.Ask: the raw prompt was an unstyled box with a single OK and no
        // way out but the title bar, and a blank answer closed it, dropped the cancellation and
        // reported the refusal in the status bar — behind a dialog that had already gone. This one
        // validates in place and stays open, so the reason is typed once.
        //
        // The RPC rejects a blank reason, so the same rule is enforced here rather than round-
        // tripping to be told no.
        var answers = AppFormDialog.Show(this,
            title: "Cancel invoice",
            headline: $"Why is {invoice.InvoiceNo} being cancelled?",
            subhead: "Recorded against the cancellation and shown in the audit trail. "
                   + "Write what someone reading this in a year would need to know.",
            fields: [new FormFieldSpec("Reason", MaxLength: 200)],
            validate: v => string.IsNullOrWhiteSpace(v[0])
                ? "A cancellation reason is required."
                : null,
            primaryText: "Cancel invoice");

        // Null means the user backed out of the form, which is not a refusal to explain — it is a
        // decision not to cancel. Saying "a reason is required" there would be scolding them for
        // changing their mind.
        if (answers is null) return;

        string reason = answers[0];

        string? failure;
        using (Busy(CancelInvoiceButton, "Cancelling…", RefreshCatalogue, RecordReceipt, CancelInvoiceButton))
        {
            failure = await Repo.CancelAsync(invoice.InvoiceId, reason);
        }
        Say(failure ?? $"Cancelled {invoice.InvoiceNo} · stock returned", ok: failure is null);
        LoadInvoices_Click(sender, e);
    }

    private async void LoadReceivables_Click(object sender, RoutedEventArgs e)
    {
        List<VReceivablesAgeing>? rows;
        using (Busy(RefreshCatalogue, Loading, RefreshCatalogue, ReceivablesExport))
            rows = await Read(Repo.ReceivablesAsync);

        if (rows is null) return;

        _receivables = rows;
        ReceivablesChip.Text = $"{rows.Count:N0} invoice{(rows.Count == 1 ? "" : "s")}";

        // An empty run used to leave the previous total on screen, which reads as stale data rather
        // than as "nothing is owed".
        ReceivablesSummary.Text = rows.Count == 0
            ? "Nothing outstanding"
            : $"Total {Money.Short(rows.Sum(r => r.Outstanding))} across "
              + $"{rows.Select(r => r.BuyerName).Distinct().Count():N0} buyer(s)";

        // Age: always all five bands, the same five as the tiles above, even when one holds no
        // invoices -- a band missing from the list read as a band the app does not have. Any band
        // the server sends that is not one of the five is still offered, after them.
        // Buyer: only the buyers that actually came back.
        object? keepBucket = ReceivablesBucket.SelectedItem;
        ReceivablesBucket.ItemsSource = new[] { "All ages" }
            .Concat(AgeBands.Concat(rows.Select(r => r.AgeBucket)).Distinct().OrderBy(Age)).ToList();
        ReceivablesBucket.SelectedItem =
            keepBucket is string kb && ReceivablesBucket.Items.Contains(kb) ? kb : "All ages";

        object? keepBuyer = ReceivablesBuyer.SelectedItem;
        ReceivablesBuyer.ItemsSource = new[] { AllBuyers }
            .Concat(rows.Select(r => r.BuyerName).Distinct().OrderBy(b => b, StringComparer.Ordinal)).ToList();
        ReceivablesBuyer.SelectedItem =
            keepBuyer is string kn && ReceivablesBuyer.Items.Contains(kn) ? kn : AllBuyers;

        ApplyReceivablesFilter();
    }

    /// Every receivable the screen shows. Repo.ReceivablesAsync is unchanged.
    private List<VReceivablesAgeing> _receivables = [];

    /// <summary>
    /// Ages in the order a collections person reads them. Sorting the bucket labels as text happens
    /// to work for these by accident — "100+" would land before "31-60", and "not due" before both.
    ///
    /// The band names come from v_receivables_ageing and are the same five Android and the server
    /// agree on (CALC-AGE). Keep this in step with DiamondCalc.Calc.AgeBucket.
    /// </summary>
    /// The five receivables age bands, in order: the server's v_receivables_ageing names.
    public static readonly IReadOnlyList<string> AgeBands = ["not due", "1-30", "31-60", "61-90", "90+"];

    private static int Age(string bucket) => bucket switch
    {
        "not due" => 0, "1-30" => 1, "31-60" => 2, "61-90" => 3, "90+" => 4, _ => 5,
    };

    private void ReceivablesFilter_Changed(object sender, RoutedEventArgs e) => ApplyReceivablesFilter();

    private void ClearReceivablesSearch_Click(object sender, RoutedEventArgs e)
    {
        ReceivablesSearch.Clear();
        ReceivablesSearch.Focus();
    }

    private void ClearReceivablesFilters_Click(object sender, RoutedEventArgs e)
    {
        if (ReceivablesBucket.Items.Count > 0) ReceivablesBucket.SelectedIndex = 0;
        if (ReceivablesBuyer.Items.Count > 0) ReceivablesBuyer.SelectedIndex = 0;
        ReceivablesSearch.Clear();
        ApplyReceivablesFilter();
    }

    /// <summary>
    /// Narrows the list and re-totals the ageing tiles from what is shown. No query runs — the same
    /// rows are already in memory, so the tiles always describe the list beneath them.
    /// </summary>
    private void ApplyReceivablesFilter()
    {
        if (ReceivablesGrid is null) return;

        string bucket = FilterChoice(ReceivablesBucket);
        string buyer = FilterChoice(ReceivablesBuyer);
        string term = ReceivablesSearch?.Text.Trim() ?? "";

        var shown = _receivables
            .Where(r => bucket.Length == 0 || r.AgeBucket == bucket)
            .Where(r => buyer.Length == 0 || r.BuyerName == buyer)
            .Where(r => term.Length == 0
                        || (r.InvoiceNo ?? "").Contains(term, StringComparison.OrdinalIgnoreCase)
                        || r.BuyerName.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (ReceivablesSearchClear is not null)
            ReceivablesSearchClear.Visibility = string.IsNullOrEmpty(ReceivablesSearch?.Text)
                ? Visibility.Collapsed : Visibility.Visible;

        ReceivablesGrid.ItemsSource = shown;

        void Tile(string age, TextBlock value, TextBlock caption)
        {
            var inBucket = shown.Where(r => r.AgeBucket == age).ToList();
            value.Text = Money.Short(inBucket.Sum(r => r.Outstanding));
            caption.Text = $"{inBucket.Count:N0} invoice{(inBucket.Count == 1 ? "" : "s")}";

            // The caption that used to split "not yet due" out of this tile is gone: the view now
            // has a band for it, so the figure is separated where it belongs instead of being
            // annotated after the fact. Keeping both would report the same money twice.
        }

        Tile("not due", RecKpiNotDue, RecKpiNotDueCount);
        Tile("1-30", RecKpiFresh, RecKpiFreshCount);
        Tile("31-60", RecKpi3060, RecKpi3060Count);
        Tile("61-90", RecKpi6190, RecKpi6190Count);
        Tile("90+", RecKpi90, RecKpi90Count);

        ReceivablesCount.Text = shown.Count == 0
            ? NoFilterMatch
            : $"{Plural(shown.Count, "invoice")}{ImportedSplit(shown.Select(r => r.InvoiceNo))} · "
              + $"{Money.Short(shown.Sum(r => r.Outstanding))} outstanding";
    }

    /// <summary>
    /// " · 1,438 imported · 5 entered here", or "" when the list is all one kind.
    ///
    /// A single total blends two populations that are compared against different things: the
    /// import dialog reports 1,438, the page said 1,443, and nothing on screen accounted for the
    /// difference. The same misreading as the stock page's 62 against 63 — a count that is true of
    /// one scope, read as the answer for another.
    ///
    /// Shown only when the list actually holds both. On a book with no import, or before any
    /// invoice has been typed, the split is noise.
    /// </summary>
    private static string ImportedSplit(IEnumerable<string?> invoiceNumbers)
    {
        var numbers = invoiceNumbers.ToList();
        int imported = numbers.Count(Repo.IsImported);
        int entered = numbers.Count - imported;

        return imported == 0 || entered == 0
            ? ""
            : $" · {imported:N0} imported · {entered:N0} entered here";
    }

    /// <summary>
    /// Shows the selected row's buyer in full: every unpaid invoice of theirs, the oldest, and the
    /// split by age. Grouped from rows already loaded — picking a row fetches nothing.
    /// </summary>
    private void ReceivablesRow_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (ReceivablesDetailCard is null) return;

        bool open = ReceivablesGrid.SelectedItem is VReceivablesAgeing;
        ReceivablesDetailCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;

        if (ReceivablesGrid.SelectedItem is VReceivablesAgeing row)
        {
            // Their whole position, not just this invoice — the filters above do not narrow it,
            // because a part of what is owed is not what a collections call is about.
            // A typed buyer (0064) has no id: the same typed name is the same buyer.
            var mine = _receivables.Where(r => r.BuyerId == row.BuyerId
                                            && (r.BuyerId is not null || r.BuyerName == row.BuyerName)).ToList();
            var oldest = mine.MaxBy(r => r.DaysOverdue);

            PayInvoice.Text = $"Against {row.InvoiceNo} · {Money.Exact(row.Outstanding)} outstanding";
            PayAmount.Text = row.Outstanding.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

            ReceivablesDetailName.Text = row.BuyerName;
            ReceivablesDetailTotal.Text = Money.Short(mine.Sum(r => r.Outstanding));
            ReceivablesDetailMeta.Text =
                $"{mine.Count:N0} unpaid invoice{(mine.Count == 1 ? "" : "s")}"
                + (oldest is null ? "" : $" · oldest {oldest.DaysOverdue:N0} days");

            ReceivablesFacts.ItemsSource = new[]
                {
                    new { Label = "This invoice", Value = row.InvoiceNo ?? "—" },
                    new { Label = "Outstanding", Value = Money.Short(row.Outstanding) },
                    new { Label = "Due", Value = row.DueDate.ToString(DayMonthYear) },
                    new { Label = "Days overdue", Value = row.IsOverdue ? row.DaysOverdue.ToString("N0") : "not yet due" },
                    new { Label = "Age", Value = row.AgeBucket },
                }
                .Concat(mine.GroupBy(r => r.AgeBucket).OrderBy(g => Age(g.Key))
                    .Select(g => new
                    {
                        Label = $"{g.Key} days",
                        Value = $"{Money.Short(g.Sum(r => r.Outstanding))}  ({g.Count()})",
                    }))
                .ToList();
        }

        ReceivablesSplit_SizeChanged(ReceivablesSplit, null!);
    }

    /// Why a typed payment cannot be saved, or null. Not posted is filtered out by the view already.
    public static string? PaymentProblem(string typed, decimal outstanding, string? invoiceNo)
    {
        if (!decimal.TryParse(typed, System.Globalization.NumberStyles.Number,
                              System.Globalization.CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            return "Enter the amount received (more than 0).";
        if (outstanding <= 0) return $"{invoiceNo} is already paid. Nothing is outstanding.";
        // More than is owed is allowed (Dec 2026): the remainder shows as a negative outstanding.
        return null;
    }

    /// Record payment on Receivables: the same receipt write as Receipt_Click, asked first because
    /// the app has no screen to undo a receipt.
    private async void RecordPayment_Click(object sender, RoutedEventArgs e)
    {
        if (ReceivablesGrid.SelectedItem is not VReceivablesAgeing row) { Say("Select an invoice first"); return; }

        if (PaymentProblem(PayAmount.Text.Trim(), row.Outstanding, row.InvoiceNo) is { } problem)
        {
            Field(PayAmount, problem);
            return;
        }
        decimal amount = decimal.Parse(PayAmount.Text.Trim(), System.Globalization.NumberStyles.Number,
                                       System.Globalization.CultureInfo.InvariantCulture);
        string method = (PayMethod.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "CASH";

        if (!AppDialog.Confirm(this,
                title: "Record payment",
                headline: $"Record {Money.Exact(amount)} from {row.BuyerName}?",
                subhead: row.InvoiceNo,
                facts: new List<(string, string)>
                {
                    ("Invoice", row.InvoiceNo ?? "—"),
                    ("Outstanding now", Money.Exact(row.Outstanding)),
                    ("Payment", $"{Money.Exact(amount)} · {method}"),
                    ("Outstanding after", Money.Exact(row.Outstanding - amount)),
                },
                emphasis: null, listTitle: null, bullets: null,
                primaryText: "Record payment", secondaryText: "Cancel"))
            return;

        string? failure;
        using (Busy(RecordPayment, "Recording…", RecordPayment, RefreshCatalogue))
            failure = await Repo.ReceiptAsync(row.InvoiceId, amount, method);
        if (failure is not null) { Say(failure); return; }

        Say($"Payment recorded · {row.InvoiceNo} · {Money.Exact(amount)} {method}", ok: true);
        LoadReceivables_Click(sender, e);
    }

    private const double ReceivablesDrawerWidth = 320;

    private void CloseReceivablesDetail_Click(object sender, RoutedEventArgs e) =>
        ReceivablesGrid.UnselectAll();

    private void ReceivablesSplit_SizeChanged(object sender, SizeChangedEventArgs? e)
    {
        if (ReceivablesDetailCard is null) return;

        double width = e?.NewSize.Width ?? ReceivablesSplit.ActualWidth;
        if (width <= 0) return;

        bool open = ReceivablesDetailCard.Visibility == Visibility.Visible;
        bool room = width - ReceivablesDrawerWidth - 16 >= 420;
        bool showing = open && room;

        ReceivablesDetailCol.Width = new GridLength(showing ? ReceivablesDrawerWidth : 0);
        ReceivablesDetailGap.Width = new GridLength(showing ? 16 : 0);
        ReceivablesDetailCard.Visibility = showing ? Visibility.Visible : Visibility.Collapsed;

        // Same DataGrid quirk as the Invoices list: a star column keeps the width it computed
        // before the grid narrowed, so the drawer would push the right-hand columns off the edge.
        // Auto forces it to re-derive; star then re-shares what is left.
        ResharStar(RecColBuyer);
    }

    // ── RPT-001 · export · RPT-002 · print ──────────────────────────────────

    private void ExportInvoices_Click(object sender, RoutedEventArgs e)
        => Say(Reports.ExportGrid(InvoiceGrid, "sales") ?? "", ok: true);

    private void ExportReceivables_Click(object sender, RoutedEventArgs e)
        => Say(Reports.ExportGrid(ReceivablesGrid, "receivables") ?? "", ok: true);

    /// The export is DATA, so it stays per real grade: the table is swapped to its ungrouped rows
    /// for the copy and put straight back, and the "II" grouping never reaches the file.
    private void ExportStock_Click(object sender, RoutedEventArgs e)
    {
        var shown = StockGrid.ItemsSource;
        StockGrid.ItemsSource = _stockShownReal;
        try { Say(Reports.ExportGrid(StockGrid, "stock") ?? "", ok: true); }
        finally { StockGrid.ItemsSource = shown; }
    }

    /// The real rows behind the Stock table, before FL, NO II and COL are drawn as "II".
    private List<VStockPosition> _stockShownReal = [];

    /// Adds a party this invoice needs but the picker no longer offers, and hands it straight back.
    private static PartyRef Retired(ObservableCollection<PartyRef> into, PartyRef party)
    {
        into.Add(party);
        return party;
    }

    /// <summary>
    /// Rebuild an entry screen from a saved draft.
    ///
    /// Pure and static so it can be tested without a database: the two views in, an InvoiceEntry
    /// out, and every line the catalogue cannot account for named in <paramref name="unresolved"/>
    /// rather than quietly dropped. A draft that comes back one line short and posts anyway is a
    /// parcel sold that nobody billed for.
    ///
    /// ORDER IS NOT COSMETIC. SelectedBuyer fills in the party's default terms when TermsDays is
    /// still 0, and SelectedBroker does the same for BrokerPct — helpful when a person picks a
    /// party, wrong when a saved invoice is being restored. So the parties go on first and the
    /// saved figures overwrite them afterwards. Grade before Size for the same kind of reason:
    /// setting Grade clears a Size that grade does not trade in.
    /// </summary>
    public static InvoiceEntry BuildDraft(
        VInvoice inv, IReadOnlyList<VSalesLine> lines,
        IEnumerable<PartyRef> buyers, IEnumerable<PartyRef> brokers,
        IReadOnlyList<Grade> grades, IReadOnlyList<SizeBucket> sizes,
        out List<string> unresolved)
    {
        var entry = new InvoiceEntry { InvoiceId = inv.InvoiceId, Status = inv.Status };

        foreach (var b in buyers) entry.Buyers.Add(b);
        foreach (var b in brokers) entry.Brokers.Add(b);

        entry.InvoiceDate = inv.InvoiceDate.ToDateTime(TimeOnly.MinValue);
        // Before the assignment, not after: the picker must already hold the value or the binding
        // nulls it on the way in.
        //
        // A blank falls back to the catalogue's first type rather than staying blank. An empty
        // picker is not a neutral display: sales_invoice.doc_type is written back on save, so a
        // box showing nothing would store nothing, and an invoice that merely arrived without a
        // type would lose the chance of having one. BILL is the same default the importer itself
        // applies (0022: coalesce(doc_type, 'BILL')), so this agrees with how the row was made.
        entry.KeepDocType(inv.DocType);
        entry.DocType = string.IsNullOrWhiteSpace(inv.DocType)
                      ? entry.DocTypes.FirstOrDefault()
                      : inv.DocType;

        // If the party has been deactivated since the draft was written it is not in the picker's
        // list -- correctly, nothing NEW may be billed to it. But this invoice already was, and a
        // buyer that quietly empties itself on reopening is a draft that posts to nobody. Put it
        // back on this invoice alone, flagged so New does not inherit it.
        //
        // A name typed on this invoice only (0064, no id) goes on this invoice's own list the same way.
        entry.SelectedBuyer = inv.BuyerId is not { } buyerId
            ? Retired(entry.Buyers, PartyRef.Typed(inv.BuyerName))
            : entry.Buyers.FirstOrDefault(p => p.Id == buyerId)
              ?? Retired(entry.Buyers, new PartyRef(buyerId, inv.BuyerName,
                                                    inv.TermsDays, null, Active: false));
        entry.SelectedBroker = inv.BrokerId is { } brokerId
            ? entry.Brokers.FirstOrDefault(p => p.Id == brokerId)
              ?? Retired(entry.Brokers, new PartyRef(brokerId, inv.BrokerName ?? "(inactive broker)",
                                                     null, inv.BrokerPct, Active: false))
            : inv.BrokerName is { Length: > 0 } typedBroker ? Retired(entry.Brokers, PartyRef.Typed(typedBroker))
            : null;

        // After the parties, so what was saved wins over what they default to.
        entry.TermsDays = inv.TermsDays;
        entry.BrokerPct = inv.BrokerPct;

        // The constructor seeds one blank line for typing into. A restored invoice brings its own.
        entry.Lines.Clear();

        unresolved = [];
        foreach (var l in lines)
        {
            var grade = grades.FirstOrDefault(g => g.GradeId == l.GradeId);
            var size = sizes.FirstOrDefault(s => s.SizeId == l.SizeId);

            // Retired or deleted since the draft was written. Named, never guessed at.
            if (grade is null || size is null)
            {
                unresolved.Add(GradeNames.Bucket(l.GradeCode, l.SizeCode));
                continue;
            }

            entry.Lines.Add(new SaleLine
            {
                Grade = grade,
                Size = size,
                GrossWeightCt = l.GrossWeightCt,
                SelectionCt = l.SelectionCt,
                PricePerCt = l.PricePerCt,
                ExRate = l.ExRate == 0 ? 1m : l.ExRate,
                Less1Pct = l.Less1Pct,
                Less2Pct = l.Less2Pct,
                Remark = l.Remark,
            });
        }

        // Never leave the grid with no row at all: the screen has no way to start one.
        EnsureTypingRow(entry);   // the New row at the bottom, here as on a fresh entry

        return entry;
    }

    /// <summary>
    /// Open the selected DRAFT back on the entry screen, ready to be posted.
    ///
    /// Only a draft. A POSTED invoice has already moved stock, and reopening one to post it again
    /// would deduct the same carats twice. The database refuses it independently — SaveDraftAsync
    /// filters its UPDATE on status = DRAFT and treats zero rows as the refusal — so this is the
    /// second lock rather than the only one.
    /// </summary>
    /// <summary>
    /// Update a confirmed sale: load it, show it in its own modal pre-filled, and on Save hand the
    /// corrected figures to 0040 in one transaction.
    ///
    /// Nothing is written unless Save is pressed, and a refusal inside that transaction rolls the
    /// whole of it back -- the invoice, its lines and every stock movement stay as they were.
    /// </summary>
    private async Task UpdateSaleAsync(VInvoice inv)
    {
        List<VSalesLine>? lines;
        using (Busy(EditDraftButton, "Opening…", EditDraftButton, PrintBill, RecordReceipt, CancelInvoiceButton))
            lines = await Read(() => Repo.LinesAsync(inv.InvoiceId));
        if (lines is null) return;

        var entry = BuildDraft(inv, lines, _invoice.Buyers, _invoice.Brokers,
                               Catalogue.Grades, Catalogue.AllSizes, out var unresolved);

        // The same refusal opening a memo gets, for the same reason: correcting what DID resolve
        // would rewrite the invoice without the lines that did not, and silently drop them.
        if (unresolved.Count > 0)
        {
            AppDialog.Refused(this,
                title: "Sale cannot be updated",
                headline: $"{unresolved.Count} line(s) name a grade or sieve the catalogue no longer has",
                subhead: inv.BuyerName,
                facts: [],
                listTitle: "Which lines",
                bullets: unresolved,
                note: "Restore them on Master data, then update the sale again. Nothing was changed.");
            return;
        }

        var form = new UpdateInvoiceDialog(entry, inv.InvoiceNo ?? "this invoice", Resources) { Owner = this };
        if (form.ShowDialog() != true)
        {
            return;
        }

        entry.InvoiceId = inv.InvoiceId;

        if (entry.SelectedBuyer is not { } chosenBuyer) { Say("Pick a buyer"); return; }   // typed (0064) has no id
        if (Catalogue.BaseCurrencyId == 0)
        {
            Say("No INR row in the currency table — an invoice cannot be priced without it");
            return;
        }

        var draft = new DraftInvoice(
            inv.InvoiceId, entry.ClientRef, DateOnly.FromDateTime(entry.InvoiceDate),
            chosenBuyer.StoredId, entry.BrokerId, entry.BrokerPct, entry.TermsDays, entry.DocType,
            Catalogue.BaseCurrencyId,
            entry.RealLines.Select(l => new DraftLine(
                l.Grade!.GradeId, l.Size!.SizeId, l.GrossWeightCt, l.SelectionCt,
                l.PricePerCt, l.ExRate, l.Less1Pct, l.Less2Pct, l.Remark)).ToList(),
            chosenBuyer.StoredText, entry.SelectedBroker?.StoredText);

        WriteResult result;
        using (Busy(EditDraftButton, "Saving…", EditDraftButton, PrintBill, RecordReceipt, CancelInvoiceButton))
            result = await Repo.EditPostedAsync(draft, form.Reason);

        if (!result.Ok)
        {
            // The database's own sentence, which names the buckets when the refusal is about stock.
            AppDialog.Refused(this,
                title: "Update refused",
                headline: "The invoice and its stock are exactly as they were",
                subhead: inv.BuyerName,
                facts: [],
                listTitle: "What the database said",
                bullets: [Friendly.Message(result.Failure ?? "The update was refused.")],
                note: "Nothing was written. The whole update is one transaction, so the stock it "
                    + "would have returned was returned only inside it.");
            Say(result.Failure ?? "Update refused", popup: false);   // the box above already said it
            return;
        }

        Say($"{inv.InvoiceNo} updated · stock adjusted to match", ok: true);
        LoadInvoices_Click(this, new RoutedEventArgs());
    }

    private async void EditDraft_Click(object sender, RoutedEventArgs e)
    {
        if (InvoiceGrid.SelectedItem is not VInvoice inv) { Field(InvoiceGrid, "Select an invoice first"); return; }

        if (inv.Status is not (InvoiceStatus.DRAFT or InvoiceStatus.POSTED))
        {
            AppDialog.Refused(this,
                title: "Not a memo",
                headline: $"{inv.InvoiceNo ?? "This invoice"} is {StatusWordConverter.Word(inv.Status)}, so it cannot be edited",
                subhead: inv.BuyerName,
                facts: [],
                listTitle: null,
                bullets: null,
                note: "This invoice has already taken its carats out of stock. Editing and confirming it "
                    + "again would take them out a second time. Nothing was opened.");
            return;
        }

        // A confirmed sale is corrected in its own modal, pre-filled, with Save and Cancel. It is
        // not the same act as opening a memo: its carats have already left stock, so saving means
        // giving them back and taking the new figures out again, and that belongs in a window that
        // says so rather than in the entry screen quietly changing under the user.
        if (inv.Status == InvoiceStatus.POSTED) { await UpdateSaleAsync(inv); return; }

        // The same question New asks, for the same reason: typed lines that were never saved are
        // gone with no way back. A draft already on screen has an InvoiceId and is safe to replace.
        if (_invoice.InvoiceId is null && _invoice.RealLines.Count > 0
            && MessageBox.Show(this,
                   $"The invoice on screen has {_invoice.RealLines.Count} line(s) that have not been saved.\n\n"
                   + $"Open the memo for {inv.BuyerName} and lose them?",
                   "Unsaved invoice", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        // Whatever the entry being replaced was holding goes back, exactly as Clear does. Without
        // this, typing a line and then opening a different memo left the carats spoken for by an
        // invoice no longer on any screen -- the same stranding, reached by a different door.
        //
        // Before the swap, because DropEntryAsync releases against _invoice.ClientRef and the memo
        // about to be opened carries a different one.
        //
        // EVERY entry, an opened memo included. This read `if (_invoice.InvoiceId is null)`, and a
        // memo on screen holds too: a line edited on it is reserved under the memo's own fresh
        // client_ref and saved to the entry file. Opening the next memo then overwrote that file
        // and skipped the release, stranding those carats with nothing on any screen to return them.
        await DropEntryAsync();

        await OpenInvoiceAsync(inv);
    }

    /// <summary>
    /// Loads an invoice into Sales entry. Shared by Edit memo and the memo picker, because they
    /// are one act reached two ways -- and a second copy of this would be a second place for the
    /// unresolved-line refusal to be forgotten.
    /// </summary>
    private async Task OpenInvoiceAsync(VInvoice inv)
    {
        List<VSalesLine>? lines;
        using (Busy(EditDraftButton, "Opening…", EditDraftButton, PrintBill, RecordReceipt, CancelInvoiceButton))
            lines = await Read(() => Repo.LinesAsync(inv.InvoiceId));
        if (lines is null) return;

        var entry = BuildDraft(inv, lines, _invoice.Buyers, _invoice.Brokers,
                               Catalogue.Grades, Catalogue.AllSizes, out var unresolved);

        // A draft that cannot be rebuilt in full is not opened at all. Posting what DID resolve
        // would bill for part of a parcel and leave the rest unexplained on nobody's screen.
        if (unresolved.Count > 0)
        {
            AppDialog.Refused(this,
                title: "Memo cannot be reopened",
                headline: $"{unresolved.Count} line(s) name a grade or sieve the catalogue no longer has",
                subhead: inv.BuyerName,
                facts: [],
                listTitle: "Which lines",
                bullets: unresolved,
                note: "Restore them on Master data, then open the memo again. Nothing was opened "
                    + "and the memo is untouched.");
            Say($"Memo not opened — {unresolved.Count} line(s) reference a missing grade or size",
                popup: false);                                       // the box above already said it
            return;
        }

        var leaving = _invoice;
        _invoice = entry;
        WatchHolds(leaving, _invoice);
        DataContext = _invoice;
        TickCountChanged();

        Tabs.SelectedItem = SalesEntryTab;

        Say($"{(inv.Status == InvoiceStatus.DRAFT ? "Memo" : "Sale")} for {inv.BuyerName} opened · "
            + $"{_invoice.RealLines.Count} line(s)", ok: true);
    }

    private async void PrintInvoice_Click(object sender, RoutedEventArgs e)
    {
        if (InvoiceGrid.SelectedItem is not VInvoice invoice) { Field(InvoiceGrid, "Select an invoice first"); return; }

        var lines = await Read(() => Repo.LinesAsync(invoice.InvoiceId));
        if (lines is null) return;

        Say(Reports.PrintInvoice(invoice, lines) ?? "", ok: true);
    }

    // ── Stock ───────────────────────────────────────────────────────────────

    /// Every bucket, filtered or not. The summary totals this, never the filtered view — a company
    /// position that changes when you tick a display checkbox would be worse than useless.
    private List<VStockPosition> _stock = [];

    /// The grade filter's labels, and the code each one stands for. The combo shows the label; the
    /// filter still compares codes, which is what v_stock_position carries.
    private Dictionary<string, string> _stockGradeCodes = [];

    /// The same, for the sieve filter: "1/5" on screen, "0.2" in the comparison.
    private Dictionary<string, string> _stockSizeCodes = [];

    /// The mark the printed sheet uses — "1BB", "#", "OW". The grade is passed for the sake of a
    /// catalogue that may know a name this app does not, but the mark wins: the filter, the table's
    /// GRADE column and the paper on the desk all have to read the same.
    private static string GradeLabel(string code, Grade? grade) =>
        grade is not null ? grade.ShortName : GradeNames.Short(code);

    /// The same mark where no catalogue row is to hand — the printed sheet's own spelling.
    private static string GradeLabel(string code) => GradeLabel(code, null);

    private async void LoadStock_Click(object sender, RoutedEventArgs e)
    {
        // The traded-buckets read that used to happen here went with the filter that needed it:
        // "Hide empty buckets" now means ticked, whatever a bucket's history (see ApplyStockFilter),
        // so the second round trip fetched a set nothing consulted.
        List<VStockPosition>? rows;
        List<VStockMovement>? rejections;
        List<VStockMovement>? imported;
        List<VStockMovement>? sold;
        using (Busy(RefreshCatalogue, Loading, RefreshCatalogue, StockExport, RunInvariants))
        {
            rows = await Read(Repo.StockAsync);
            // Inside the same busy scope: the breakdown card sits above the list and a second
            // round trip after the buttons came back would repaint it a moment later, which reads
            // as the figure correcting itself.
            rejections = await Read(Repo.RejectionsAsync);
            imported = await Read(Repo.ImportedStockAsync);
            sold = await Read(Repo.SalesAsync);
        }

        if (rows is null) return;

        _stock = rows;
        _rejections = rejections ?? [];
        _importedStock = imported ?? [];
        _sales = sold ?? [];

        StockChip.Text = Plural(rows.Count, "bucket");

        // Both lists offer only what actually came back.
        //
        // Labelled "No. 1 Clean (NO 1)", not "NO 1". Every other grade picker in the app shows the
        // display name, so a filter that showed only the code read as a different vocabulary — and
        // the code still has to be visible here, because it is what the table's GRADE column shows.
        // The label is what the combo displays; _stockGradeCodes maps it back for the filter, so
        // the comparison is still against the code and nothing about the filtering changed.
        object? keepGrade = StockGradeFilter.SelectedItem;
        var listed = rows.Select(r => r.GradeCode).Distinct()
            .Select(code => (Code: code, Grade: Catalogue.Grades.FirstOrDefault(g => g.Code == code)))
            .OrderBy(x => x.Grade?.SortOrder ?? int.MaxValue).ThenBy(x => x.Code, StringComparer.Ordinal)
            .ToList();

        // Built by hand rather than with ToDictionary, because the key is now a MARK and marks are
        // shorter than display names -- two catalogue rows could be edited into the same one, and
        // ToDictionary answers that with an exception on a screen that was only being refreshed.
        // The code settles it, and an entry reading "2 (NO 2)" is a catalogue to tidy, not a crash.
        _stockGradeCodes = [];
        foreach (var x in listed)
        {
            string label = GradeLabel(x.Code, x.Grade);
            _stockGradeCodes[_stockGradeCodes.ContainsKey(label) ? $"{label} ({x.Code})" : label] = x.Code;
        }

        // A "Move to stock" press asked for one bucket. Honoured once, then forgotten, so the next
        // visit to this page keeps whatever the user themselves last chose.
        if (_pendingStockGrade is { } wantGrade)
            keepGrade = _stockGradeCodes.FirstOrDefault(kv => kv.Value == wantGrade).Key ?? keepGrade;
        _pendingStockGrade = null;

        StockGradeFilter.ItemsSource = new[] { "All grades" }.Concat(_stockGradeCodes.Keys).ToList();
        StockGradeFilter.SelectedItem =
            keepGrade is string kg && StockGradeFilter.Items.Contains(kg) ? kg : "All grades";

        object? keepSize = StockSizeFilter.SelectedItem;

        // The CATALOGUE's sizes, in the catalogue's order -- not only the ones currently holding
        // stock. Built from the rows, a sieve everybody trades but that happens to be empty today
        // simply vanished from the filter, so there was no way to ask "what is in 1/4" and be told
        // "nothing". A size that holds nothing is an answer; a size missing from the list is a
        // question about whether the app knows it exists.
        //
        // Union rather than replace: a retired size can still hold stock, and a filter that cannot
        // reach its own rows would be worse than the fault being fixed.
        // Labelled the way the sheet writes them -- "1/5", not the 0.2 the catalogue stores -- and
        // mapped back to codes the same way the grade filter is, so the comparison below is still
        // against v_stock_position's own SizeCode and nothing about the filtering changed.
        _stockSizeCodes = [];
        foreach (string code in Catalogue.AllSizes.Select(z => z.Code)
                                    .Concat(rows.Select(r => r.SizeCode))
                                    .Distinct(StringComparer.Ordinal))
        {
            string label = SizeNames.Short(code);
            _stockSizeCodes[_stockSizeCodes.ContainsKey(label) ? $"{label} ({code})" : label] = code;
        }

        if (_pendingStockSize is { } wantSize)
            keepSize = _stockSizeCodes.FirstOrDefault(kv => kv.Value == wantSize).Key ?? keepSize;
        _pendingStockSize = null;

        StockSizeFilter.ItemsSource = new[] { "All sizes" }.Concat(_stockSizeCodes.Keys).ToList();
        StockSizeFilter.SelectedItem =
            keepSize is string kz && StockSizeFilter.Items.Contains(kz) ? kz : "All sizes";

        ApplyStockFilter();

        // Blank rather than a stale total when nothing comes back — a leftover figure over an empty
        // grid reads as data that failed to draw.
        // "ct" alone did not say WHICH carats, and this figure is the available one. The hold is
        // named beside it when there is one, so a total that has moved with nothing sold explains
        // itself here rather than on the tiles below the fold.
        decimal onHold = rows.Sum(r => r.ReservedCt);
        string reserved = onHold > 0 ? $"   ·   {onHold:N4} ct reserved" : "";
        StockSummary.Text = rows.Count == 0
            ? ""
            : $"{rows.Sum(r => r.BalanceCt):N4} ct available" + reserved
              + $"   ·   value {Money.Short(rows.Sum(r => r.StockValue))}";
    }

    private void HideEmpty_Changed(object sender, RoutedEventArgs e) => ApplyStockFilter();

    private void StockFilter_Changed(object sender, RoutedEventArgs e) => ApplyStockFilter();

    private void ClearStockSearch_Click(object sender, RoutedEventArgs e)
    {
        StockSearch.Clear();
        StockSearch.Focus();
    }

    private void ClearStockFilters_Click(object sender, RoutedEventArgs e)
    {
        if (StockGradeFilter.Items.Count > 0) StockGradeFilter.SelectedIndex = 0;
        if (StockSizeFilter.Items.Count > 0) StockSizeFilter.SelectedIndex = 0;
        StockSearch.Clear();
        ApplyStockFilter();
    }

    /// <summary>
    /// What a filter combo is actually asking for, or "" for "no opinion".
    ///
    /// IT READS THE LABEL, NOT THE INDEX, and that is the whole of this. Every one of these lists
    /// is built as { "All …" } + the values, so index 0 meant "no opinion" — until a picker learned
    /// to search. PickerSearch narrows the control's own view, and the view renumbers: type "+6.5"
    /// into the size filter and the one row that survives IS index 0, so choosing it was read as
    /// "All sizes" and the grid went on showing every size on the page. The box said +6.5 and the
    /// table disagreed with it.
    ///
    /// The timing made it worse than a search quirk. SelectionChanged fires while the filter is
    /// still applied, so even a pick that ends up at index 1 was index 0 at the instant this ran,
    /// and nothing runs it again afterwards.
    ///
    /// A label cannot renumber. The sentinel is the one string the list was built with, and no
    /// grade, size, buyer, age band, entity or role is named "All …".
    /// </summary>
    private static string FilterChoice(ComboBox? box) =>
        box?.SelectedItem as string is { } label
        && !label.StartsWith("All ", StringComparison.Ordinal)
            ? label
            : "";

    /// <summary>
    /// The Stock page's rows with FL, NO II and COL drawn as one "II" row per sieve, where the first
    /// of them stood. Display only: the figures are their sums, the grade's tooltip lists each
    /// member's carats, and the real rows travel with it (Members) so Show movements can load them.
    /// A sieve with only one of the three keeps that grade's own row. TOP-COL is never a member.
    /// </summary>
    public static List<VStockPosition> GroupRomanTwo(IReadOnlyList<VStockPosition> rows)
    {
        var bySize = rows.Where(r => ReportRomanTwo.Contains(r.GradeCode))
                         .GroupBy(r => r.SizeCode)
                         .Where(g => g.Count() > 1)
                         .ToDictionary(g => g.Key, g => g.OrderBy(r => ReportRomanTwo.ToList().IndexOf(r.GradeCode)).ToList());

        var result = new List<VStockPosition>();
        var placed = new HashSet<string>();
        foreach (var r in rows)
        {
            if (!bySize.TryGetValue(r.SizeCode, out var members) || !members.Contains(r)) { result.Add(r); continue; }
            if (!placed.Add(r.SizeCode)) continue;

            decimal balance = members.Sum(m => m.BalanceCt), value = members.Sum(m => m.StockValue);
            result.Add(new VStockPosition
            {
                GradeId = 0, GradeCode = "II", SizeId = r.SizeId, SizeCode = r.SizeCode,
                BalanceCt = balance, LedgerCt = members.Sum(m => m.LedgerCt), ReservedCt = members.Sum(m => m.ReservedCt),
                StockValue = value, AvgCost = balance > 0 ? Math.Round(value / balance, 2) : null,
                OldestIntake = members.Min(m => m.OldestIntake), AgeDays = members.Max(m => m.AgeDays),
                GradeName = ReportGroupTip($"II × {SizeNames.Short(r.SizeCode)}", members.Select(m => m.GradeCode).ToList(),
                                           g => members.First(m => m.GradeCode == g).BalanceCt),
                Members = members,
            });
        }
        return result;
    }

    private void ApplyStockFilter()
    {
        // IsChecked="True" in the markup raises Checked while InitializeComponent is still parsing,
        // and the checkbox sits above the grid in the tree — so this runs once with StockGrid still
        // null. Unhandled, that took the whole window down before it ever appeared. The filter
        // boxes are parsed after the checkbox too, so they are guarded with it.
        if (StockGrid is null || StockGradeFilter is null || StockSizeFilter is null) return;

        string gradeLabel = FilterChoice(StockGradeFilter);
        string grade = StockGradeCode(gradeLabel);
        string sizeLabel = FilterChoice(StockSizeFilter);
        string size = sizeLabel;
        if (sizeLabel.Length == 0) size = "";
        else if (_stockSizeCodes.TryGetValue(sizeLabel, out var sc)) size = sc;
        string term = StockSearch?.Text.Trim() ?? "";

        // Grade, size and search FIRST; "hide empty" last. The order used to be the other way
        // round, and it cost this screen its only honest answer: picking a grade that holds
        // nothing -- Unknown Grade, whose rows the sheet prints 0.00 against -- emptied the grid
        // and said "No bucket matches these filters", which is not true. The buckets match. They
        // are empty, and that is a different sentence. Counting them needs them filtered but not
        // yet hidden.
        var matched = _stock
            .Where(r => grade.Length == 0 || r.GradeCode == grade)
            .Where(r => size.Length == 0 || r.SizeCode == size)
            .Where(r => term.Length == 0
                        || r.GradeCode.Contains(term, StringComparison.OrdinalIgnoreCase)
                        // The mark as well as the code and the full name. All three name the same
                        // grade and any of them may be what the user has in front of them.
                        || GradeNames.Short(r.GradeCode).Contains(term, StringComparison.OrdinalIgnoreCase)
                        || (r.GradeName ?? "").Contains(term, StringComparison.OrdinalIgnoreCase)
                        || r.SizeCode.Contains(term, StringComparison.OrdinalIgnoreCase)
                        // "1/5" finds the bucket the catalogue calls 0.2, which is the only name
                        // for it anyone outside this database uses.
                        || SizeNames.Short(r.SizeCode).Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Ticked means ticked: a bucket holding nothing is hidden, whatever its history. The rule
        // used to keep zero-balance buckets that had a ledger -- NO 1 BB against -2 sits at zero
        // because its only invoice was cancelled -- but a row badged "Empty" showing under a
        // ticked "Hide empty buckets" reads as a broken filter. Untick to get those buckets back.
        var show = HideEmptyBuckets.IsChecked == true
            ? matched.Where(r => r.BalanceCt != 0).ToList()
            : matched;

        // What the TICK took away, as against what the filters never matched. That difference is
        // the whole of the message below.
        int emptied = matched.Count - show.Count;

        if (StockSearchClear is not null)
            StockSearchClear.Visibility = string.IsNullOrEmpty(StockSearch?.Text)
                ? Visibility.Collapsed : Visibility.Visible;

        // FL, NO II and COL as one "II" row per sieve, display only. Every figure on this page
        // below (tiles, totals, reserved, rejection) is still summed from the real rows.
        _stockShownReal = show;
        StockGrid.ItemsSource = GroupRomanTwo(show);
        // MATCHED as well as SHOW, for the reserved carats alone. A bucket emptied to exactly zero
        // while a sales entry still holds carats in it is dropped by "hide empty" -- and its
        // reservation went with it, so the tile read 0.0000 where the header said 1.0000, and
        // "out since" ran a carat high because the same sum feeds the arithmetic beneath it.
        // The balances are unaffected either way: a hidden bucket is hidden for holding nothing.
        // Same fault the rejection card was already fixed for, one line further down.
        ShowStockKpis(show, matched);
        ShowStockBreakdown(grade, size, term, show, matched);

        StockCount.Text = show.Count == 0
            ? NoFilterMatch
            : $"{Plural(show.Count, "bucket")} shown of {_stock.Count:N0}";

        bool filtered = grade.Length != 0 || size.Length != 0 || term.Length != 0;
        // The hint is the grid's EMPTY state, so the count only means anything when the grid is
        // empty. Passed as zero otherwise rather than left to a caller to remember.
        StockHint.Text = StockEmptyHint(filtered, show.Count == 0 ? emptied : 0);

        if (_stock.Count != 0 && show.Count != _stock.Count)
            Say($"Showing {show.Count} of {_stock.Count} buckets", ok: true, popup: false);
    }

    /// <summary>
    /// The breakdown card: carats held, and carats rejected to date.
    ///
    /// The two are NOT parts of one whole. Held comes from v_stock_position; rejected is the sum
    /// of REJECTION rows in v_stock_movement, which since 0055 are a record and move no stock (a
    /// rejection from before 0055 is held out separately, as an ADJUST). Subtracting one from the
    /// other, or showing them as a split of the same bar, would
    /// deduct the same carats twice.
    ///
    /// Filtered by grade and size against the buckets currently on screen, so picking a grade
    /// narrows both figures together and the card never describes a set the list is not showing.
    /// </summary>
    /// <param name="matched">
    /// The rows before "hide empty" dropped any, for the reserved figure alone — see
    /// <see cref="ShowStockKpis"/>. It feeds the arithmetic in the caption, so a hold lost here
    /// makes "out since" overstate what actually left the ledger.
    /// </param>
    private void ShowStockBreakdown(string grade, string size, string term,
                                    List<VStockPosition> show, List<VStockPosition> matched)
    {
        if (StockBreakdownTotal is null) return;
        bool filtered = grade.Length != 0 || size.Length != 0 || term.Length != 0;

        // Filtered by the SAME grade/size/search the list uses -- but not by which buckets survived
        // "hide empty". Matching against the displayed rows lost every rejection whose bucket has
        // since been emptied: NO 1 BB x -2 holds nothing today and 3.87 ct were rejected out of it,
        // so the card read 200.47 where the ledger says 204.34. A rejection does not stop having
        // happened because the bucket it came from is now empty.
        var rejected = _rejections
            .Where(m => grade.Length == 0 || m.GradeCode == grade)
            .Where(m => size.Length == 0 || m.SizeCode == size)
            .Where(m => term.Length == 0
                        || m.GradeCode.Contains(term, StringComparison.OrdinalIgnoreCase)
                        || m.SizeCode.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToList();

        StockBreakdownTotal.Text = $"{show.Sum(r => r.BalanceCt):N4} ct";

        // Says what the figure IS relative to the workbook, because that is the question the
        // office actually asks: their sheet reads 2,950.84 and the app reads 2,748.74, and without
        // a word here the two look like a disagreement rather than a position that has moved.
        // The number itself is unchanged -- this is the caption under it.
        // Both numbers, on one line, with the arithmetic between them. The office reads their
        // sheet's BALANCE STOCK and this screen's total; naming the relationship in words was not
        // enough, because the figure they wanted to reconcile against was not on screen at all.
        decimal held = show.Sum(r => r.BalanceCt);
        decimal atImport = _importedStock
            .Where(m => grade.Length == 0 || m.GradeCode == grade)
            .Where(m => size.Length == 0 || m.SizeCode == size)
            .Where(m => term.Length == 0
                        || m.GradeCode.Contains(term, StringComparison.OrdinalIgnoreCase)
                        || m.SizeCode.Contains(term, StringComparison.OrdinalIgnoreCase))
            .Sum(m => m.WeightCt);

        // "Out since" counts MOVEMENTS, and reservations are not movements. Measured against the
        // available balance it read 26.0000 ct out where 21.0000 had actually left the ledger, and
        // the office reconciles this line against their own sheet -- so the five held carats made
        // the reconciliation fail against a figure nothing had shipped.
        //
        // The hold is named separately instead, which also closes the arithmetic on screen:
        // at import, less what moved, less what is spoken for, is the total above.
        decimal reserved = matched.Sum(r => r.ReservedCt);
        decimal moved = held + reserved - atImport;

        string direction = moved < 0 ? "out since" : "in since";
        string spokenFor = reserved > 0 ? $" · {reserved:N4} ct reserved" : "";
        string only = filtered ? " · filtered" : "";
        StockBreakdownTotalNote.Text = atImport == 0m
            ? "Carats on hand" + only
            : $"Workbook at import: {atImport:N4} ct · {Math.Abs(moved):N4} ct "
              + direction + spokenFor + only;

        // The list behind the number, kept as the number is written so the two cannot disagree.
        _rejectionsShown = rejected;
        _rejectionScope = new[] { grade, size, term.Length == 0 ? "" : $"“{term}”" }
            .Where(x => x.Length > 0).DefaultIfEmpty("Every bucket")
            .Aggregate((a, b) => $"{a} · {b}");

        // The five tiles above are counted under the same filters, so they say the same thing.
        _kpiScope = _rejectionScope;

        decimal ct = rejected.Sum(m => m.WeightCt);
        StockBreakdownRejection.Text = $"{ct:N4} ct";
        StockBreakdownRejectionNote.Text = rejected.Count == 0
            ? "Nothing rejected from these buckets"
            : $"{Plural(rejected.Count, "rejection")} to date · a record, not a deduction";

        // Where they came from, because a rejection off an invoice line and one entered by hand
        // are different acts and the split is the first thing anyone asks about.
        int onSales = rejected.Count(m => m.RefType == "sales_line");
        StockBreakdownScope.Text = rejected.Count == 0
            ? ""
            : $"{onSales:N0} on sales lines · {rejected.Count - onSales:N0} recorded by hand";
    }

    /// The combo shows "No. 1 Clean (NO 1)"; v_stock_position carries the code. Empty label means
    /// no grade filter. A label with no mapping falls back to itself rather than filtering to
    /// nothing, so a grade present only in the stock data still filters.
    private string StockGradeCode(string gradeLabel)
    {
        if (gradeLabel.Length == 0) return "";
        return _stockGradeCodes.TryGetValue(gradeLabel, out var code) ? code : gradeLabel;
    }

    /// The tiles report what is on screen, so they never describe a set the list is not showing.
    /// <param name="matched">
    /// The same rows before "hide empty" dropped any. Reserved carats are read off this, never off
    /// <paramref name="show"/>: a bucket at exactly zero balance can still be holding carats for a
    /// sales entry, and hiding the bucket must not hide the hold.
    /// </param>
    /// <summary>
    /// The rows the five Stock figures were counted from, kept as they are counted.
    ///
    /// Same reason the rejection card keeps its own: a figure and the list behind it must be the
    /// same rows, or opening one answers a different question from the one the number asked. The
    /// tiles are computed from two lists -- <c>show</c> for the four that report what is on screen,
    /// <c>matched</c> for Reserved, which counts holds in buckets the "hide empty" tick may have
    /// dropped -- so both are kept, and each figure opens the one it used.
    /// </summary>
    private List<VStockPosition> _kpiShow = [];
    private List<VStockPosition> _kpiMatched = [];

    private void ShowStockKpis(List<VStockPosition> show, List<VStockPosition> matched)
    {
        _kpiShow = show;
        _kpiMatched = matched;

        // The tiles report what is on screen. That is right — but silently, the caption read
        // "across 3 buckets" whether that was the company position or one grade's slice of it,
        // while the header above kept totalling all 207. Two different numbers, both unlabelled.
        // Say which one this is.
        bool filtered = show.Count != _stock.Count;

        StockKpiCarats.Text = show.Sum(r => r.BalanceCt).ToString("N4");
        StockKpiCaratsNote.Text = filtered
            ? $"Free to sell · across {show.Count:N0} of {_stock.Count:N0} buckets · filtered"
            : $"Free to sell · across {Plural(show.Count, "bucket")}";

        // The other half of the same sentence, and the reason the tile beside it can fall without
        // anything having been sold. Nothing is recomputed here: reserved_ct is the figure
        // v_stock_position already subtracts to reach the available balance (0044).
        decimal reserved = matched.Sum(r => r.ReservedCt);
        StockKpiReserved.Text = reserved.ToString("N4");
        StockKpiReservedNote.Text = (reserved == 0m
            ? "Nothing held by a sales entry"
            : $"Held by sales entries and memos across {Plural(matched.Count(r => r.ReservedCt > 0), "bucket")}")
            + (filtered ? " · filtered" : "");

        StockKpiValue.Text = Money.Short(show.Sum(r => r.StockValue));
        StockKpiValueNote.Text = filtered ? "At average cost · filtered" : "At average cost";

        StockKpiActive.Text = show.Count(r => r.BalanceCt > 0).ToString("N0");
        StockKpiActiveNote.Text = "Holding a balance";

        int negative = show.Count(r => r.BalanceCt < 0);
        StockKpiNegative.Text = negative.ToString("N0");
        StockKpiNegativeNote.Text = negative == 0
            ? "Nothing to reconcile"
            : "Stock left that never arrived";
    }

    /// <summary>
    /// One line per bucket, for the figures whose rows ARE buckets.
    ///
    /// Pure and shared, for the reason RejectionLines is: the wording is what these dialogs are
    /// for, a click handler is async void and swallows its own faults, and four figures saying the
    /// same thing four slightly different ways is how a screen stops being trustworthy.
    ///
    /// <paramref name="figure"/> decides what the line leads with, because the number that was
    /// clicked is the number the reader is looking for.
    /// </summary>
    public static List<string> BucketLines(IEnumerable<VStockPosition> rows, string figure) =>
        rows.Select(r => figure switch
            {
                "value" => $"{Money.Short(r.StockValue)} · {GradeNames.Bucket(r.GradeCode, r.SizeCode)} · "
                         + $"{r.BalanceCt:N4} ct at {Money.Short(r.AvgCost ?? 0)} per ct",
                "reserved" => $"{r.ReservedCt:N4} ct held · {GradeNames.Bucket(r.GradeCode, r.SizeCode)} · "
                            + $"{r.LedgerCt:N4} ct in the ledger, {r.BalanceCt:N4} ct still free to sell",
                "negative" => $"{r.LedgerCt:N4} ct · {GradeNames.Bucket(r.GradeCode, r.SizeCode)} · "
                            + "more has left this bucket than ever arrived in it",
                _ => $"{r.BalanceCt:N4} ct · {GradeNames.Bucket(r.GradeCode, r.SizeCode)}"
                   + (r.OldestIntake is { } d ? $" · oldest intake {d:dd MMM yyyy}" : ""),
            })
            .ToList();

    /// <summary>
    /// Reserved carats: which buckets a half-typed sales entry is holding, and how much.
    ///
    /// The figure has always been the reason the tile beside it can fall without anything being
    /// sold, and it named no bucket. Counted from `matched` rather than what is on screen, because
    /// a hold in a bucket the "hide empty" tick dropped is still a hold.
    /// </summary>
    private void ReservedCarats_Click(object sender, MouseButtonEventArgs e)
    {
        var held = _kpiMatched.Where(r => r.ReservedCt > 0)
                              .OrderByDescending(r => r.ReservedCt).ToList();

        AppDialog.Info(this,
            title: "Reserved carats",
            headline: held.Count == 0
                ? "Nothing is being held"
                : $"{held.Sum(r => r.ReservedCt):N4} ct held by sales entries and memos",
            subhead: _kpiScope,
            facts: held.Count == 0 ? [] :
            [
                ("Buckets holding", $"{held.Count:N0}"),
                ("Still free to sell", $"{held.Sum(r => r.BalanceCt):N4} ct"),
            ],
            listTitle: held.Count == 0 ? null : "Which buckets, and how much of each",
            bullets: held.Count == 0 ? null : BucketLines(held, "reserved"),
            note: "A sales entry holds its carats from the moment a line is typed. They return to "
                + "stock when the entry is cleared, and become a sale when it is confirmed.");
    }

    /// <summary>Stock value: which buckets carry it, dearest first.</summary>
    private void StockValue_Click(object sender, MouseButtonEventArgs e)
    {
        var worth = _kpiShow.Where(r => r.StockValue != 0)
                            .OrderByDescending(r => r.StockValue).ToList();

        AppDialog.Info(this,
            title: "Stock value",
            headline: $"{Money.Short(worth.Sum(r => r.StockValue))} at average cost",
            subhead: _kpiScope,
            facts:
            [
                ("Buckets with a value", $"{worth.Count:N0}"),
                ("Carats behind it", $"{worth.Sum(r => r.BalanceCt):N4} ct"),
            ],
            listTitle: worth.Count == 0 ? null : "Where the value sits, dearest first",
            bullets: worth.Count == 0 ? null : BucketLines(worth, "value"),
            note: "Average cost is what was paid into each bucket, so a bucket that has never been "
                + "bought into carries no value however many carats it holds.");
    }

    /// <summary>Buckets in stock: which ones are holding a balance.</summary>
    private void BucketsInStock_Click(object sender, MouseButtonEventArgs e)
    {
        var holding = _kpiShow.Where(r => r.BalanceCt > 0)
                              .OrderByDescending(r => r.BalanceCt).ToList();

        AppDialog.Info(this,
            title: "Buckets in stock",
            headline: $"{holding.Count:N0} bucket(s) holding {holding.Sum(r => r.BalanceCt):N4} ct",
            subhead: _kpiScope,
            facts:
            [
                ("Largest", holding.Count == 0 ? "—"
                    : $"{GradeNames.Bucket(holding[0].GradeCode, holding[0].SizeCode)} · {holding[0].BalanceCt:N4} ct"),
                ("Empty buckets in view", $"{_kpiShow.Count(r => r.BalanceCt == 0):N0}"),
            ],
            listTitle: holding.Count == 0 ? null : "Every bucket holding a balance, largest first",
            bullets: holding.Count == 0 ? null : BucketLines(holding, "balance"),
            note: "A bucket is one grade in one sieve. The catalogue carries every pairing; only "
                + "the ones that have been bought into hold anything.");
    }

    /// <summary>
    /// Negative balances: the buckets more has left than ever arrived in, and how they got there.
    ///
    /// The most worth opening of the five. "Stock left that never arrived" is a fault, and the tile
    /// said how many there were and not which -- so the only way to find one was to sort the grid
    /// and read down it.
    /// </summary>
    private void NegativeBalances_Click(object sender, MouseButtonEventArgs e)
    {
        var below = _kpiShow.Where(r => r.BalanceCt < 0)
                            .OrderBy(r => r.BalanceCt).ToList();

        AppDialog.Info(this,
            title: "Negative balances",
            headline: below.Count == 0
                ? "Nothing to reconcile"
                : $"{below.Count:N0} bucket(s) below zero, {below.Sum(r => r.LedgerCt):N4} ct in all",
            subhead: _kpiScope,
            facts: below.Count == 0 ? [] :
            [
                ("Deepest", $"{GradeNames.Bucket(below[0].GradeCode, below[0].SizeCode)} · {below[0].LedgerCt:N4} ct"),
            ],
            listTitle: below.Count == 0 ? null : "Which buckets, and by how much",
            bullets: below.Count == 0 ? null : BucketLines(below, "negative"),
            note: below.Count == 0
                ? "Every bucket holds at least what has been taken out of it."
                : "A bucket goes below zero when a sale or rejection took carats the count never "
                + "showed. Select the row and press Show movements to see how it got there.");
    }

    /// <summary>What the Stock filters were narrowed to when the figures were counted.</summary>
    private string _kpiScope = "Every bucket";

    /// Which empty this is decides what to do about it, so the hint says which one it is.
    /// <param name="emptied">
    /// How many buckets DID match the filters and were then dropped for holding nothing. Any
    /// number above zero means the grid is empty because of the tick, not because of the filters
    /// -- and telling the office "no bucket matches" about a grade that plainly exists is how a
    /// screen loses its credibility.
    /// </param>
    private string StockEmptyHint(bool filtered, int emptied)
    {
        const string nothingLoaded = "No stock positions.\nPress Refresh, or record an intake first.";

        if (_stock.Count == 0) return nothingLoaded;

        if (emptied > 0)
            return $"{Plural(emptied, "bucket")} here, and every one of them is empty. "
                   + "Untick Hide empty buckets to see them.";

        if (filtered) return "No bucket matches these filters.\nPress Clear to see them all.";
        if (HideEmptyBuckets.IsChecked == true)
            return $"No bucket is holding a balance.\nAll {_stock.Count:N0} are empty — "
                   + "untick Hide empty buckets to list them.";
        return nothingLoaded;
    }

    /// "NO II × -6.5 · oldest intake 91 days". The age is appended only when the bucket has one.
    private static string BucketSubtitle(VStockPosition? row)
    {
        if (row is null) return "Select a bucket in the list";
        string bucket = GradeNames.Bucket(row.GradeCode, row.SizeCode);
        return row.AgeDays is { } age ? $"{bucket} · oldest intake {age:N0} days" : bucket;
    }

    /// Opens the drawer on the selected bucket. Nothing is fetched here — the movements still load
    /// only when Show movements is pressed.
    private void StockRow_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (MovementSubtitle is null) return;

        var row = StockGrid.SelectedItem as VStockPosition;

        // The ledger belongs to the row it was loaded for. Left in place across a selection change
        // it would sit under another bucket's heading, reading as that bucket's history.
        MovementList.ItemsSource = null;
        MovementHint.Text = "Press Show movements\nto load this bucket's ledger.";

        StockMoveCard.DataContext = row;
        MovementSubtitle.Text = BucketSubtitle(row);

        StockMoveCard.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        StockSplit_SizeChanged(StockSplit, null!);
    }

    /// Trims a grid to a whole number of rows. A DataGrid fills whatever height it is given, so the
    /// last row is sliced wherever the card happens to end — and the slice reads as a second rule
    /// under the table, with a strip of nothing between the two.
    private void SnapGridHeight(object sender, SizeChangedEventArgs e)
    {
        var grid = (DataGrid)sender;
        if (grid.RowHeight <= 0 || e.NewSize.Height <= 0) return;

        double chrome = grid.ColumnHeaderHeight + grid.BorderThickness.Top + grid.BorderThickness.Bottom;
        // Measure against the height the grid was offered, not the height it was trimmed to, or
        // each pass would shave another row off the one before.
        double offered = ((FrameworkElement)grid.Parent).ActualHeight;
        int rows = (int)Math.Floor((offered - chrome) / grid.RowHeight);
        if (rows < 1) { grid.MaxHeight = double.PositiveInfinity; return; }

        double wanted = chrome + rows * grid.RowHeight;
        if (Math.Abs(grid.MaxHeight - wanted) > 0.5) grid.MaxHeight = wanted;
    }

    private const double StockDrawerWidth = 340;

    private void CloseStockDetail_Click(object sender, RoutedEventArgs e) => StockGrid.UnselectAll();

    /// The drawer keeps its width; the list gives way, down to the MinWidth on its column. Same
    /// shape as InvoiceSplit_SizeChanged.
    private void StockSplit_SizeChanged(object sender, SizeChangedEventArgs? e)
    {
        if (StockMoveCard is null) return;

        bool open = StockGrid?.SelectedItem is VStockPosition;
        double width = e?.NewSize.Width ?? StockSplit.ActualWidth;
        if (width <= 0) return;

        // Below this the list would be narrower than its own columns, so the drawer stands down.
        // 740 is what the list's own columns need — 675px of them plus the card's padding and a
        // scrollbar. Below it the star VALUE column starts taking width off the Auto ones and the
        // cells mangle ("In stoc", "60,000.0"), which is the failure the Auto columns ended. The
        // constraint lives here rather than as a MinWidth on the column, because a MinWidth is a
        // floor on the grid: it would report itself wide enough and justify the drawer it cannot fit.
        //
        // It was 640 against 575px of columns. RESERVED CT added 100px of floor, and the figure has
        // to move with them or the drawer opens onto a list that can no longer draw its own cells.
        bool room = width - StockDrawerWidth - 16 >= 740;
        bool showing = open && room;

        StockDetailCol.Width = new GridLength(showing ? StockDrawerWidth : 0);
        StockDetailGap.Width = new GridLength(showing ? 16 : 0);
        StockMoveCard.Visibility = showing ? Visibility.Visible : Visibility.Collapsed;

        // Same DataGrid quirk as the Invoices list: a star column keeps the width it computed
        // before the grid narrowed, so opening the drawer would push VALUE off the right edge.
        // Auto forces it to re-derive; star then re-shares what is left.
        ResharStar(StockColValue);
    }

    private async void Movements_Click(object sender, RoutedEventArgs e)
    {
        if (StockGrid.SelectedItem is not VStockPosition row) { Field(StockGrid, "Select a grade × size row"); return; }

        // A combined "II" row has no ledger of its own: it shows its members' together, newest first.
        var buckets = row.Members ?? [row];
        List<VStockMovement>? rows;
        using (Busy(ShowMovements, Loading, ShowMovements, RefreshCatalogue))
            rows = await Read(async () =>
            {
                var all = new List<VStockMovement>();
                foreach (var b in buckets) all.AddRange(await Repo.MovementsAsync(b.GradeCode, b.SizeCode));
                return all.OrderByDescending(m => m.MovementId).ToList();
            });

        MovementList.ItemsSource = rows;
        if (rows is null) return;                       // Read already reported the failure

        // A bucket that has never been traded loads successfully and returns nothing. Leaving the
        // "press Show movements" prompt up made that look like the button had failed.
        if (rows.Count == 0)
            MovementHint.Text = $"No movements for {GradeNames.Bucket(row.GradeCode, row.SizeCode)}.\n" +
                                "Nothing has been taken in, sold or adjusted here.";

        // No Say here. The drawer is open on the bucket, headed with its grade and size, and either
        // lists the entries or says there are none — repeating that in the status bar said the same
        // sentence twice on one screen.
    }

    /// <summary>
    /// One line per rejection: what left, which bucket, off which invoice, when, and what became
    /// of it.
    ///
    /// PURE, and separate from the click handler on purpose. A click handler is async void, and an
    /// exception inside one of those disappears without trace -- which makes the wording impossible
    /// to check by driving the screen. The sentence is the part worth being sure of, so it is built
    /// here where it can be called with rows and compared.
    ///
    /// THE ORDER IS THE ORDER THE QUESTIONS GET ASKED: how much, out of where, off what, when, and
    /// only then why.
    ///
    /// WHERE THERE IS NO WHY IT SAYS SO. A disposition is the only record of what became of a
    /// rejection, and the sales importer writes none -- the workbook keeps its destinations in cell
    /// comments the importer never reads. So an imported rejection genuinely has no destination,
    /// and that is a fact about the data worth reading rather than a blank to leave.
    /// </summary>
    public static List<string> RejectionLines(
        IEnumerable<VStockMovement> rejections,
        IReadOnlyCollection<RejectionDisposition> dispositions,
        IReadOnlyDictionary<long, string> gradeNames,
        IReadOnlyDictionary<long, string> invoiceOfLine)
    {
        var byMovement = dispositions.GroupBy(d => d.MovementId)
                                     .ToDictionary(g => g.Key, g => g.ToList());

        return rejections
            .OrderByDescending(m => m.MovementDate).ThenByDescending(m => m.MovementId)
            .Select(m =>
            {
                string from = "recorded by hand";
                if (m.RefType == "sales_line")
                    from = m.RefId is { } id && invoiceOfLine.TryGetValue(id, out string? no) && no.Length > 0
                        ? $"off invoice {no}" : "off an invoice line";

                string why;
                if (byMovement.TryGetValue(m.MovementId, out var d))
                    why = string.Join("; ", d.Select(x =>
                        (x.ToGradeId is { } to && gradeNames.TryGetValue(to, out string? g)
                            ? $"{x.WeightCt:N4} ct to {g}" : $"{x.WeightCt:N4} ct")
                        + (string.IsNullOrWhiteSpace(x.Note) ? "" : $" ({x.Note.Trim()})")));
                else
                    why = m.RefType == "sales_line"
                        ? "no destination recorded (the sales importer records none)"
                        : "no destination recorded";

                return $"{m.WeightCt:N4} ct · {GradeNames.Bucket(m.GradeCode, m.SizeCode)} · {from} "
                     + $"· {m.MovementDate:dd MMM yyyy} — {why}";
            })
            .ToList();
    }

    /// <summary>
    /// Every rejection behind the figure on the card: what left, which bucket, which invoice, and
    /// what became of it.
    ///
    /// WHY IT EXISTS. The card carried a total and a count, and that was the whole of what this app
    /// said about rejections anywhere. 414.84 ct had left the ledger on the client's database and
    /// the only way to find one was to guess a bucket, select its row and press Show movements --
    /// which works if you already know where to look, and is useless if the question is "what has
    /// been rejected". A number nobody can open is a number nobody can act on.
    ///
    /// FILTERED WITH THE CARD. The figure already respects the grade, size and search boxes, and
    /// the list behind it uses the very rows the figure was computed from, so opening it cannot
    /// answer a different question from the one the number asked.
    /// </summary>
    private async void Rejections_Click(object sender, MouseButtonEventArgs e)
    {
        var rejected = _rejectionsShown;

        if (rejected.Count == 0)
        {
            AppDialog.Info(this,
                title: "Rejections",
                headline: "Nothing has been rejected",
                subhead: _rejectionScope,
                facts: [], listTitle: null, bullets: null,
                note: "A rejection is carats taken out of a bucket as rejected, either off an "
                    + "invoice line or recorded by hand on Intake & movements.");
            return;
        }

        // The destinations and the invoice numbers. A failed read is not fatal: the rejections are
        // already in hand, and a list that cannot say what became of them still answers what left
        // and from where -- it just has to be honest about the half it is missing.
        var dispositions = await Read(Repo.DispositionsAsync) ?? [];
        var lines = await Read(Repo.ImportedSaleLinesAsync) ?? [];

        var bullets = RejectionLines(
            rejected, dispositions,
            Catalogue.Grades.ToDictionary(g => g.GradeId, g => g.ShortName),
            lines.ToDictionary(l => l.LineId, l => l.InvoiceNo ?? ""));

        int onSales = rejected.Count(m => m.RefType == "sales_line");
        var placedIds = dispositions.Select(d => d.MovementId).ToHashSet();
        int placed = rejected.Count(m => placedIds.Contains(m.MovementId));

        AppDialog.Info(this,
            title: "Rejections",
            headline: $"{rejected.Sum(m => m.WeightCt):N4} ct rejected",
            subhead: _rejectionScope,
            facts:
            [
                ("Rejections", $"{rejected.Count:N0}"),
                ("Off invoice lines", $"{onSales:N0}"),
                ("Recorded by hand", $"{rejected.Count - onSales:N0}"),
                ("With a destination recorded", $"{placed:N0} of {rejected.Count:N0}"),
            ],
            listTitle: "What was rejected, from where, and what became of it",
            bullets: bullets,
            note: placed == rejected.Count
                ? "These carats have left their buckets. A destination records where they went; it "
                + "does not move them back."
                : "These carats have left their buckets. The ones with no destination recorded left "
                + "with nothing saying where they went — the sales importer does not read the "
                + "workbook's destination comments.");
    }

    /// <summary>
    /// Exactly the rejections the card counted, and the filter it counted them under.
    ///
    /// Captured where the figure is worked out rather than derived again when the card is clicked.
    /// The grade and size boxes hold LABELS that have to be resolved to codes, and that resolution
    /// lives in ShowStockBreakdown's caller -- a second copy here would be a second thing to keep
    /// in step, and the one guarantee this list must give is that it shows what the number said.
    /// </summary>
    private List<VStockMovement> _rejectionsShown = [];
    private string _rejectionScope = "Every bucket";

    private async void Invariants_Click(object sender, RoutedEventArgs e)
    {
        List<VReconciliation>? rows;
        using (Busy(RunInvariants, "Checking…", RunInvariants, RefreshCatalogue))
            rows = await Read(Repo.ReconciliationAsync);

        if (rows is null) return;

        var broken = rows.Where(r => !r.Reconciles).ToList();

        // AppDialog, not MessageBox: the same shell every other dialog in the app uses, with the
        // findings in a scrolling list instead of sixty lines crammed into a system alert that
        // cannot be scrolled or read. Same query, same pass rule, same outcome wording.
        decimal shortfall = broken.Sum(r => Math.Abs(r.DiffCt));

        AppDialog.Info(this, "Ledger integrity",
            broken.Count == 0
                ? "Everything reconciles"
                : $"{Plural(broken.Count, "bucket")} do not reconcile",
            broken.Count == 0
                ? "Stock moved out matches stock invoiced, on every grade × size."
                : "These buckets have carats on invoices that were never moved out of stock, or the other way round.",
            new (string, string)[]
            {
                ("Buckets checked", $"{rows.Count:N0}"),
                ("Reconciled", $"{rows.Count - broken.Count:N0}"),
                ("Off", $"{broken.Count:N0}"),
                ("Total difference", $"{shortfall:N4} ct"),
            },
            broken.Count == 0 ? null : "Where they differ",
            broken.Count == 0 ? null
                : broken.OrderByDescending(r => Math.Abs(r.DiffCt)).Select(r =>
                    $"{GradeNames.Bucket(r.GradeCode, r.SizeCode)} — moved {r.MovedOutCt:N4} ct, "
                    + $"invoiced {r.SoldOnInvoicesCt:N4} ct, off by {r.DiffCt:N4} ct"),
            broken.Count == 0 ? null : "Nothing has been changed. This is a read-only check.");

        Say(broken.Count == 0
            ? $"Invariants pass · {rows.Count} buckets"
            : $"{broken.Count} bucket(s) do not reconcile", ok: broken.Count == 0);
    }

    /// <summary>
    /// Who may do what. Reading is open to everyone signed in; the writes that move stock or money
    /// are not.
    ///
    /// Until now the only gate in the app was the Users tab, so any signed-in account could adjust
    /// a bucket by any weight with a free-text reason — the single most consequential write there
    /// is, because it can create or destroy carats outright. Intake, conversion and rejection sit
    /// with it. Cancelling an invoice reverses a posted document, and the two imports replace whole
    /// datasets, so both are owner-or-manager as well.
    ///
    /// Recording a receipt is left open: it books cash against an invoice that already exists, and
    /// the person taking payment is not always the person who may adjust stock.
    ///
    /// This is the UI half only. The database half is RLS, which is not in this repository —
    /// disabling a button stops the honest mistake, not a determined caller.
    /// </summary>
    private void ApplyRolePermissions()
    {
        bool mayWriteStock = Db.IsManagerOrOwner;

        foreach (var b in new[] { IntakeButton, ConvertButton, RejectButton, AdjustButton })
        {
            b.IsEnabled = mayWriteStock;
            if (!mayWriteStock)
                b.ToolTip = "Only a manager or owner may record stock movements.";
        }

        CancelInvoiceButton.IsEnabled = mayWriteStock;
        if (!mayWriteStock)
            CancelInvoiceButton.ToolTip = "Only a manager or owner may cancel an invoice.";

        // Replacing a whole dataset is administration, not day-to-day entry.
        // Creating and managing accounts is the owner's alone. The Edge Function checks this again
        // server-side -- this only keeps the button from offering what the server will refuse.
        NewUserButton.IsEnabled = Db.IsOwner;
        if (!Db.IsOwner) NewUserButton.ToolTip = "Only the owner may manage user accounts.";

        bool mayImport = Db.IsOwner;
        foreach (var b in new[] { ImportExcel, ImportStock })
        {
            b.IsEnabled = mayImport;
            if (!mayImport)
                b.ToolTip = "Only the owner may replace imported data.";
        }
    }

    // ── Intake, conversion, rejection, adjustment ───────────────────────────

    private static void FillSizes(ComboBox gradeBox, ComboBox sizeBox)
    {
        sizeBox.ItemsSource = Catalogue.SizesFor(gradeBox.SelectedItem as Grade);
        sizeBox.SelectedIndex = 0;
    }

    /// Conversion asks for the size BEFORE the grade (Dec 2026), so picking the grade keeps the size
    /// already chosen. One this grade does not come in is cleared, never swapped for another.
    public static void KeepSize(ComboBox gradeBox, ComboBox sizeBox)
    {
        long? chosen = (sizeBox.SelectedItem as SizeBucket)?.SizeId;
        var sizes = Catalogue.SizesFor(gradeBox.SelectedItem as Grade).ToList();
        sizeBox.ItemsSource = sizes;
        sizeBox.SelectedItem = sizes.FirstOrDefault(z => z.SizeId == chosen);
    }

    private void IntakeGrade_Changed(object sender, SelectionChangedEventArgs e) => FillSizes(IntakeGrade, IntakeSize);
    private void ConvFromGrade_Changed(object sender, SelectionChangedEventArgs e) => KeepSize(ConvFromGrade, ConvFromSize);
    private void ConvToGrade_Changed(object sender, SelectionChangedEventArgs e) => KeepSize(ConvToGrade, ConvToSize);
    private void RejGrade_Changed(object sender, SelectionChangedEventArgs e) => FillSizes(RejGrade, RejSize);
    private void AdjGrade_Changed(object sender, SelectionChangedEventArgs e) => FillSizes(AdjGrade, AdjSize);
    private void LedgerGrade_Changed(object sender, SelectionChangedEventArgs e) => FillSizes(LedgerGrade, LedgerSize);

    /// <summary>
    /// Reloads the catalogue the pickers are built from, and the bucket ledger if one is open.
    /// The session counters above are left alone deliberately — they report what this session
    /// recorded, and zeroing them on a refresh would erase the only record of it.
    /// </summary>
    private async void RefreshMovements_Click(object sender, RoutedEventArgs e)
    {
        await ReloadCatalogueAsync();

        if (LedgerGrade.SelectedItem is Grade && LedgerSize.SelectedItem is SizeBucket)
            LedgerLoad_Click(sender, e);

        Say("Catalogue reloaded", ok: true, popup: false);
    }

    // What this session has posted. Counts, not totals: this page writes to the ledger, it does not
    // report on it, and a figure that looked like a stock total would be read as one.
    private int _opIntakes, _opConversions, _opRejections, _opAdjustments;

    private static void CountOp(TextBlock tile, ref int tally)
    {
        tally++;
        tile.Text = tally.ToString("N0");
    }

    /// The ledger panel sits beside the forms when there is room for both, and drops underneath
    /// when there is not. Same shape as DashSplit_SizeChanged on the Dashboard.
    private void IntakeSplit_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IntakeLedgerCard is null) return;

        // 380 for the ledger, 16 for the gap, and the forms need about 700 before their fields
        // start wrapping to a third row.
        bool narrow = e.NewSize.Width < 1096;

        System.Windows.Controls.Grid.SetColumn(IntakeLedgerCard, narrow ? 0 : 2);
        System.Windows.Controls.Grid.SetRow(IntakeLedgerCard, narrow ? 2 : 0);
        System.Windows.Controls.Grid.SetColumnSpan(IntakeLedgerCard, narrow ? 3 : 1);

        IntakeGapCol.Width = new GridLength(narrow ? 0 : 16);
        IntakeLedgerCol.Width = new GridLength(narrow ? 0 : 380);
        IntakeStackGap.Height = new GridLength(narrow ? 14 : 0);
        IntakeStackRow.Height = narrow ? new GridLength(240) : new GridLength(0);
    }

    /// The same per-bucket read the Stock page uses. There is no all-movements query and this page
    /// is not the place to add one, so the ledger is scoped to the bucket you name.
    private async void LedgerLoad_Click(object sender, RoutedEventArgs e)
    {
        var (grade, size) = Pick(LedgerGrade, LedgerSize);
        if (grade is null || size is null) { Field(LedgerGrade, PickGradeSize); return; }

        List<VStockMovement>? rows;
        using (Busy(LedgerLoad, Loading))
            rows = await Read(() => Repo.MovementsAsync(grade.Code, size.Code));

        LedgerList.ItemsSource = rows;
        if (rows is null) return;                       // Read already reported the failure

        LedgerSubtitle.Text = rows.Count == 0
            ? $"{grade.Code} × {size.Code}"
            : $"{grade.Code} × {size.Code} · {Plural(rows.Count, "movement")}";

        // A bucket that has never been traded loads successfully and returns nothing. One message
        // for both states makes a finished load look like a button that did nothing.
        if (rows.Count == 0)
            LedgerHint.Text = $"No movements for {grade.Code} × {size.Code}."
                            + "\nNothing has been taken in, sold or adjusted here.";
    }

    /// Reloads the ledger after an operation that wrote to the bucket it is showing, so the panel
    /// never sits there contradicting what was just posted.
    private void RefreshLedgerIfShowing(Grade grade, SizeBucket size)
    {
        if (LedgerList.ItemsSource is null) return;
        var (shown, shownSize) = Pick(LedgerGrade, LedgerSize);
        if (shown?.Code == grade.Code && shownSize?.Code == size.Code)
            LedgerLoad_Click(LedgerLoad, new RoutedEventArgs());
    }

    private async void Intake_Click(object sender, RoutedEventArgs e)
    {
        var (grade, size) = Pick(IntakeGrade, IntakeSize);
        if (grade is null || size is null) { Field(IntakeGrade, PickGradeSize); return; }
        if (!decimal.TryParse(IntakeWeight.Text, out decimal weight) || weight <= 0)
        { Field(IntakeWeight, "Weight must be positive"); return; }
        // rough_intake.price_per_ct is not nullable and feeds v_stock_position's avg_cost and
        // stock_value. A blank box parsed to 0 booked the parcel at zero value and dragged the
        // grade's average cost down with it, silently. Zero is fine — but it has to be typed.
        if (!decimal.TryParse(IntakePrice.Text, out decimal price) || price < 0)
        { Field(IntakePrice, "Enter the price per carat — it sets this parcel's cost basis"); return; }

        if (Bounds.TooLarge(weight, WeightField) is { } tooHeavy) { Say(tooHeavy); IntakeWeight.Focus(); return; }
        if (Bounds.TooLarge(price, "Price per carat") is { } tooDear) { Say(tooDear); IntakePrice.Focus(); return; }
        if (!ConfirmLarge(weight, price)) return;

        string? failure;
        using (Busy((Button)sender, "Recording…"))
            failure = await Repo.IntakeAsync(grade.GradeId, size.SizeId, weight, price);

        if (failure is not null) { Say(failure); return; }

        // Clear the parcel figures on success. They used to stay put, so entering several parcels
        // in a row meant typing over the previous numbers — and a mistimed keystroke appended
        // instead of replacing, which is how 500 ct became 500,500.
        IntakeWeight.Text = "";
        IntakePrice.Text = "";
        IntakeWeight.Focus();
        CountOp(OpKpiIntake, ref _opIntakes);
        RefreshLedgerIfShowing(grade, size);
        Say($"Intake recorded · {weight:N4} ct", ok: true);
    }

    /// <summary>
    /// Asks about figures that are storable but improbable. It invents no limit — the workbook's
    /// largest parcel is 232.86 ct at 63,000/ct, so these thresholds sit far outside normal
    /// trading without forbidding anything.
    /// </summary>
    private bool ConfirmLarge(decimal weight, decimal price)
    {
        var odd = new List<string>();
        if (Bounds.NeedsConfirming(weight, Bounds.LargeWeightCt)) odd.Add($"{weight:N4} carats");
        if (Bounds.NeedsConfirming(price, Bounds.LargePricePerCt)) odd.Add($"{price:N2} per carat");
        if (odd.Count == 0) return true;

        // Owned by this window: an unowned MessageBox is a separate top-level window that can end up
        // BEHIND the app, leaving a screen that looks frozen because the click went to a dialog
        // nobody can see.
        return MessageBox.Show(this,
            $"That is {string.Join(" at ", odd)}.\n\nIs that right?",
            "Unusually large figure", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        var (fromGrade, fromSize) = Pick(ConvFromGrade, ConvFromSize);
        var (toGrade, toSize) = Pick(ConvToGrade, ConvToSize);
        if (fromGrade is null || fromSize is null || toGrade is null || toSize is null)
        {
            Field(fromSize is null ? ConvFromSize : fromGrade is null ? ConvFromGrade
                  : toSize is null ? ConvToSize : ConvToGrade, "Pick a size and grade on both sides");
            return;
        }

        // A conversion moves carats from one bucket to another. Both sides the same is not a
        // conversion — it books a movement out and a movement in for the same bucket, leaving the
        // balance where it started and two entries in the ledger explaining nothing.
        if (fromGrade.GradeId == toGrade.GradeId && fromSize.SizeId == toSize.SizeId)
        { Say("From and To are the same bucket — a conversion has to move carats somewhere else"); return; }

        if (!decimal.TryParse(ConvWeight.Text, out decimal weight) || weight <= 0)
        { Field(ConvWeight, "Weight must be positive"); return; }
        if (!TypedPrice(ConvPrice, out decimal? price))
        { Field(ConvPrice, "Price/ct must be a number, or left blank"); return; }

        if (Bounds.TooLarge(weight, WeightField) is { } tooHeavy) { Say(tooHeavy); ConvWeight.Focus(); return; }
        if (price is { } p && Bounds.TooLarge(p, "Price per carat") is { } tooDear) { Say(tooDear); ConvPrice.Focus(); return; }
        if (!ConfirmLarge(weight, price ?? 0)) return;

        // Busy disables the button for the round trip. Without it a second click posted a second
        // conversion, and convert_stock sends a fresh client_ref each call so nothing downstream
        // could tell the two apart.
        WriteResult result;
        using (Busy((Button)sender, "Converting…"))
            result = await Repo.ConvertAsync(fromGrade.GradeId, fromSize.SizeId,
                                             toGrade.GradeId, toSize.SizeId, weight, price,
                                             remark: ConvRemark.Text.Trim());

        if (!result.Ok) { Say(result.Failure!); return; }

        ConvWeight.Text = "";
        ConvPrice.Text = "";
        ConvRemark.Text = "";
        CountOp(OpKpiConvert, ref _opConversions);
        RefreshLedgerIfShowing(fromGrade, fromSize);
        RefreshLedgerIfShowing(toGrade, toSize);
        Announce($"Converted {weight:N4} ct · total carats unchanged", result.Warning);
    }

    /// <summary>
    /// Confirms a stock write, or reports the warning the database sent back with it. A warning
    /// means the bucket has gone below zero under the WARN policy — the write happened, and saying
    /// so quietly in green would be worse than not saying it at all.
    /// </summary>
    private void Announce(string done, string? warning) =>
        Say(warning is null ? done : $"{done} — {warning}", ok: warning is null);

    private async void Reject_Click(object sender, RoutedEventArgs e)
    {
        // The row the user is still typing holds its weight in the cell editor, not on the object.
        // Without this the count below reads 0 and the "N were NOT saved" warning never appears —
        // which is the one thing this screen must not do.
        DispositionGrid.CommitEdit(DataGridEditingUnit.Row, true);

        var (grade, size) = Pick(RejGrade, RejSize);
        if (grade is null || size is null) { Field(RejGrade, PickGradeSize); return; }
        if (!decimal.TryParse(RejWeight.Text, out decimal weight) || weight <= 0)
        { Field(RejWeight, "Weight must be positive"); return; }
        if (!TypedPrice(RejPrice, out decimal? price))
        { Field(RejPrice, "Price/ct must be a number, or left blank"); return; }

        if (Bounds.TooLarge(weight, WeightField) is { } tooHeavy) { Say(tooHeavy); RejWeight.Focus(); return; }
        if (price is { } rp && Bounds.TooLarge(rp, "Price per carat") is { } tooDear) { Say(tooDear); RejPrice.Focus(); return; }
        if (!ConfirmLarge(weight, price ?? 0)) return;

        // Dispositions travel with the rejection now, into rejection_disposition (0018), in the
        // same transaction as the movement they describe. They used to be counted and discarded.
        var gradeByCode = Catalogue.Grades
            .GroupBy(g => g.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().GradeId, StringComparer.OrdinalIgnoreCase);

        List<(decimal WeightCt, long? ToGradeId, string? Note)> typed = _dispositions
            .Where(d => d.WeightCt > 0)
            .Select(d => (
                d.WeightCt,
                ToGradeId: d.ToGradeCode is { } code && gradeByCode.TryGetValue(code, out long id)
                           ? id : (long?)null,
                Note: (string?)(string.IsNullOrWhiteSpace(d.Note) ? d.Outcome : $"{d.Outcome} · {d.Note}")))
            .ToList();

        // A disposition must not claim more than was rejected. The grid accepts any weight, and
        // over-allocating one rejection across several destinations is the one error here that
        // produces a plausible-looking row nobody would question later.
        decimal allocated = typed.Sum(d => d.WeightCt);
        if (allocated > weight)
        {
            Say($"The dispositions come to {allocated:N4} ct but only {weight:N4} ct was rejected");
            return;
        }

        WriteResult result;
        using (Busy((Button)sender, "Recording…"))
            result = await Repo.RejectionAsync(grade.GradeId, size.SizeId, weight, price, typed);

        if (!result.Ok) { Say(result.Failure!); return; }

        int kept = typed.Count;
        _dispositions.Clear();
        EnsureTrailingDisposition();
        RejWeight.Text = "";
        RejPrice.Text = "";
        CountOp(OpKpiReject, ref _opRejections);
        RefreshLedgerIfShowing(grade, size);

        string note = string.Join(" — ", new[]
        {
            kept == 0 ? null : $"{kept} disposition(s) saved",
            result.Warning
        }.Where(s => s is not null));

        Say(note.Length == 0
            ? $"Rejection recorded · {weight:N4} ct"
            : $"Rejection recorded · {weight:N4} ct — {note}",
            ok: result.Warning is null);
    }

    private async void Adjust_Click(object sender, RoutedEventArgs e)
    {
        var (grade, size) = Pick(AdjGrade, AdjSize);
        if (grade is null || size is null) { Field(AdjGrade, PickGradeSize); return; }
        if (!decimal.TryParse(AdjWeight.Text, out decimal weight) || weight == 0)
        { Field(AdjWeight, "Adjust by a non-zero weight"); return; }
        if (AdjustmentRateError(weight, AdjRate.Text) is { } noRate) { Field(AdjRate, noRate); return; }
        if (string.IsNullOrWhiteSpace(AdjReason.Text))
        { Field(AdjReason, "An adjustment needs a reason"); return; }

        // Signed on purpose (docs/12 §7) — TooLarge tests the magnitude, so a big correction
        // downwards is checked the same as a big one upwards.
        if (Bounds.TooLarge(weight, WeightField) is { } tooHeavy) { Say(tooHeavy); AdjWeight.Focus(); return; }
        decimal? rate = weight > 0m ? decimal.Parse(AdjRate.Text) : null;
        if (rate is { } r && Bounds.TooLarge(r, "Rate") is { } tooDear) { Say(tooDear); AdjRate.Focus(); return; }
        if (!ConfirmLarge(weight, 0)) return;

        WriteResult result;
        using (Busy((Button)sender, "Adjusting…"))
            result = await Repo.AdjustAsync(grade.GradeId, size.SizeId, weight, AdjReason.Text.Trim(),
                                            pricePerCt: rate);

        if (!result.Ok) { Say(result.Failure!); return; }

        AdjWeight.Text = "";
        AdjRate.Text = "";
        AdjReason.Text = "";
        CountOp(OpKpiAdjust, ref _opAdjustments);
        RefreshLedgerIfShowing(grade, size);
        Announce("Adjustment recorded — it stays visible in the ledger forever", result.Warning);
    }

    /// <summary>
    /// Why an adjustment cannot go ahead for want of a rate, or null. Adding carats needs what they
    /// are worth: with no rate they counted as free stones and dragged the bucket's average cost
    /// down (Priya's four "Repair Loss" rows, 12 Oct). Taking carats out needs none.
    /// </summary>
    public static string? AdjustmentRateError(decimal weight, string? rateText) =>
        weight > 0m && !(decimal.TryParse(rateText, out decimal rate) && rate > 0m)
            ? $"Enter the rate those {weight:N4} ct are worth. Adding carats with no rate would drag "
              + "this bucket's average cost towards zero."
            : null;

    // ── Master data ─────────────────────────────────────────────────────────

    private async Task LoadMasterAsync()
    {
        // Held whole so search and the status filter work on the full catalogue rather than on
        // whatever the grid happens to be showing.
        _grades = await Read(Repo.GradesAsync) ?? [];
        ApplyGradeFilter();

        SizeGrid.ItemsSource = await Read(Repo.SizesAsync);
        // Every buyer and broker, not just the active ones. This is the page that deactivates
        // them, and reading the filtered list meant a row switched off here disappeared from here
        // -- unviewable and unrestorable, by the only screen that could have restored it. The
        // status badge on each row already says which is which.
        var buyers = await Read(() => Repo.BuyersAsync(activeOnly: false)) ?? [];
        var brokers = await Read(() => Repo.BrokersAsync(activeOnly: false)) ?? [];
        BuyerGrid.ItemsSource = buyers;
        BrokerGrid.ItemsSource = brokers;
        BuyerCount.Text = buyers.Count.ToString();
        BrokerCount.Text = brokers.Count.ToString();

        // The header chip counts what the page is actually managing, the same way every other
        // page's does — not a stale "Not loaded yet" once the load has finished.
        MasterChip.Text = $"{_grades.Count:N0} grade{(_grades.Count == 1 ? "" : "s")} · "
                        + $"{buyers.Count:N0} buyer{(buyers.Count == 1 ? "" : "s")} · "
                        + $"{brokers.Count:N0} broker{(brokers.Count == 1 ? "" : "s")}";

        if (Db.IsManagerOrOwner) await LoadPricesAsync();
    }

    private List<Grade> _grades = [];
    private void GradeFilter_Changed(object sender, TextChangedEventArgs e)
    {
        // The clear button only earns its space once there is something to clear.
        if (GradeSearchClear is not null)
            GradeSearchClear.Visibility = string.IsNullOrEmpty(GradeSearch.Text)
                ? Visibility.Collapsed : Visibility.Visible;
        ApplyGradeFilter();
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
    /// Ctrl+F, Esc and Ctrl+N, active only while Master Data is the visible tab. Sales entry
    /// already owns Ctrl+N for a new invoice, so this must never reach it.
    /// </summary>
    private void MasterData_Keys(object sender, KeyEventArgs e)
    {
        if (MasterSplit is null || !MasterSplit.IsVisible) return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

        if (ctrl && e.Key == Key.F)
        {
            GradeSearch.Focus();
            GradeSearch.SelectAll();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.N)
        {
            // Whichever party list is showing is the one you meant to add to.
            bool brokers = PartyTabs?.SelectedIndex == 1;
            if (brokers) AddBroker_Click(this, new RoutedEventArgs());
            else AddBuyer_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && GradeSearch.Text.Length > 0)
        {
            // Only when there is a search to clear; otherwise Escape belongs to whatever else
            // is listening, including a dialog's own cancel.
            GradeSearch.Clear();
            e.Handled = true;
        }
    }

    /// <summary>
    /// Below this width the two cards cannot both hold their content, and the alternative is a
    /// horizontal scrollbar across the whole page. The sidebar drops underneath instead.
    /// </summary>
    /// <summary>
    /// Caps the Grades table at a WHOLE number of rows, so its bottom edge never lands mid-row.
    ///
    /// Every other grid in the app renders plain text, and a last row clipped by the viewport
    /// reads as exactly what it is -- there is more below. The alias column is the one editable
    /// cell in the app, and EditableCell draws it as a real input box (32 high inside a 4px
    /// margin). Cut that in half and it does not read as a row continuing past the edge; it reads
    /// as a broken field, which is how it was reported.
    ///
    /// Measured off the grid's OWN properties rather than the numbers in AppDataGrid, so restyling
    /// a row taller cannot leave this arithmetic quietly wrong.
    ///
    /// The cost is up to one row's worth of space above the hint text. That is the honest trade:
    /// a table that stops where a row stops, rather than one that appears to contain half a box.
    /// </summary>
    /// <summary>
    /// The AREA changed. Snaps from here as well as from the grid, because a MaxHeight the grid is
    /// already sitting at means growing the card raises no SizeChanged on the grid at all -- it stays
    /// capped at the old height with a band of empty card beneath it.
    /// </summary>
    private void GradeArea_SizeChanged(object sender, SizeChangedEventArgs e) =>
        SnapGradeRows(e.NewSize.Height);

    /// <summary>
    /// Trims the grades grid to a WHOLE number of rows.
    ///
    /// The card gives the grid whatever it has left over, and that is not a multiple of the 42px
    /// row -- 166px, say, which is three rows and forty pixels. WPF fills the forty with the next
    /// row and cuts it where the viewport ends. On most grids that reads as "there is more below",
    /// which is true and fine. Not on this one: every cell in ALIASES is a bordered box, so the cut
    /// row reads as an input field whose bottom border is missing.
    ///
    /// MaxHeight, not Height, so a short catalogue still shrinks the grid to fit its own rows
    /// rather than leaving a band of empty grid under them.
    ///
    /// Nothing about the grid's contents or behaviour changes: the rows that no longer start are
    /// the rows that were never readable, and the scrollbar reaches them exactly as before.
    /// </summary>
    private void GradeGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        SnapGradeRows(e.NewSize.Height);

    /// <summary>
    /// Trims the grades grid to a WHOLE number of rows, given the height available to it.
    ///
    /// ONE IMPLEMENTATION, TWO CALLERS, and it used to be two implementations. The other one
    /// computed its chrome from GradeGrid.ColumnHeaderHeight -- which is NaN unless somebody sets
    /// it, and nobody does. NaN spread through the arithmetic and came out as MaxHeight = NaN,
    /// which means NO LIMIT: the snapping was not merely wrong, it was off. Whichever of the two
    /// handlers ran last decided the outcome, so the last row was cut or not depending on the order
    /// of a layout pass. That is the missing bottom border under ALIASES.
    ///
    /// The header is MEASURED rather than assumed here, for the same reason: it is styled, and a
    /// guess that drifts from the style trims a row too many or too few.
    /// </summary>
    private void SnapGradeRows(double available)
    {
        if (GradeGrid is null) return;

        // THE ROWS ARE NO LONGER ALL THE SAME HEIGHT, and that is what this had to learn.
        //
        // It used to divide the room by a single row height, which was exactly right while the grid
        // pinned every row at 42. ALIASES and GRADE NAME now WRAP, so a grade with a long alias list
        // is two or three lines tall and its neighbour is one: dividing by any single number would
        // cut through the middle of a tall row, which is the very thing this method exists to stop.
        //
        // So the heights are ADDED UP instead, in order, and the last row that fits whole is where
        // the grid ends. Same answer as before on a table of even rows -- n x 42 either way -- and
        // the right answer on a table of uneven ones.
        var header = VisualTree.FindChild<System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter>(GradeGrid);
        double head = header?.ActualHeight ?? 0;
        if (head <= 0) return;                          // not laid out yet; this runs again when it is

        double room = available - head;
        if (room <= 0) return;

        // AN UNREALISED ROW IS ASSUMED TO BE A PLAIN ONE, and that is not a detail -- without it
        // this method eats itself. A DataGrid only realises the rows its current height has room
        // for, so stopping at the first missing container caps the grid at what is already on
        // screen, which stops the next row realising, which keeps the cap. Measured: the grid
        // pinned itself to ONE row and stayed there however tall the window was.
        //
        // Estimating the unseen ones at the floor height breaks the loop: the grid grows, they
        // realise, and the next layout pass replaces the estimate with what they really measure.
        double floorHeight = GradeGrid.MinRowHeight > 0 ? GradeGrid.MinRowHeight : 42;

        double whole = 0;
        double last = floorHeight;
        for (int i = 0; i < GradeGrid.Items.Count; i++)
        {
            double h = GradeGrid.ItemContainerGenerator.ContainerFromIndex(i) is DataGridRow r
                       && r.ActualHeight > 0
                     ? r.ActualHeight
                     : last;
            last = h;
            if (whole + h > room) break;                // this one would be cut; stop before it
            whole += h;
        }

        // Nothing measurable yet, or not even one row fits. Either way there is nothing to snap to,
        // and writing a height now would freeze the grid at a guess.
        if (whole <= 0) return;

        double want = whole + head;

        // Only when it actually moves. Writing MaxHeight raises SizeChanged again, and a value that
        // is already set would go round for as long as the layout pass allowed.
        if (Math.Abs(GradeGrid.MaxHeight - want) > 0.5) GradeGrid.MaxHeight = want;
    }

    private void MasterSplit_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (SidebarCard is null) return;

        bool narrow = e.NewSize.Width < 980;

        // Fully qualified: this window has a DataGrid field literally named Grid, which shadows
        // the type and makes the attached-property calls fail to resolve.
        System.Windows.Controls.Grid.SetColumn(SidebarCard, narrow ? 0 : 2);
        System.Windows.Controls.Grid.SetRow(SidebarCard, narrow ? 2 : 0);
        System.Windows.Controls.Grid.SetColumnSpan(SidebarCard, narrow ? 3 : 1);
        System.Windows.Controls.Grid.SetColumnSpan(GradesCard, narrow ? 3 : 1);

        GapCol.Width = new GridLength(narrow ? 0 : 18);
        SideCol.Width = narrow ? new GridLength(0) : new GridLength(32, GridUnitType.Star);
        StackGap.Height = new GridLength(narrow ? 18 : 0);
        StackRow.Height = new GridLength(narrow ? 320 : 0);
        SidebarCard.Height = narrow ? 320 : double.NaN;
    }

    private void ClearGradeSearch_Click(object sender, RoutedEventArgs e)
    {
        GradeSearch.Clear();
        GradeSearch.Focus();          // carry on typing rather than hunting for the box again
    }

    private void GradeStatus_Changed(object sender, SelectionChangedEventArgs e) => ApplyGradeFilter();

    /// <summary>
    /// Client-side search and status filter over the loaded catalogue. Purely a view concern —
    /// no query changes, and the grid still binds the same Grade objects, so alias editing and its
    /// save path are untouched.
    /// </summary>
    private void ApplyGradeFilter()
    {
        if (GradeGrid is null) return;                 // fires while the tab is still being parsed

        string term = GradeSearch?.Text.Trim() ?? "";
        int status = GradeStatusFilter?.SelectedIndex ?? 0;

        var shown = _grades.Where(g =>
            (status == 0 || (status == 1) == g.Active) &&
            (term.Length == 0
             || g.Code.Contains(term, StringComparison.OrdinalIgnoreCase)
             || (g.DisplayName ?? "").Contains(term, StringComparison.OrdinalIgnoreCase)
             // The mark too, now that it is what every other screen shows. Searching Master data
             // for the name you just read off a picker has to find the row.
             || g.ShortName.Contains(term, StringComparison.OrdinalIgnoreCase)
             || (g.Aliases ?? "").Contains(term, StringComparison.OrdinalIgnoreCase))).ToList();

        if (GradeCount is not null)
            GradeCount.Text = shown.Count == _grades.Count
                ? $"{_grades.Count}"
                : $"{shown.Count} of {_grades.Count}";

        // The grid scrolls; 23 grades never needed paging, and a pager over a scrollable list is
        // two ways to move through the same data.
        GradeGrid.ItemsSource = shown;
    }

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

    private async void AddBuyer_Click(object sender, RoutedEventArgs e)
    {
        var existing = (BuyerGrid.ItemsSource as IEnumerable<Buyer>)?.Select(b => b.Name).ToList() ?? [];

        var values = AppFormDialog.Show(this, "Add buyer", "Add a buyer",
            "Terms default the due date on every invoice raised for this buyer.",
            [new FormFieldSpec("Buyer name"), new FormFieldSpec("Terms (days)", "0", Numeric: true, MaxLength: 4)],
            v => ValidateBuyer(v[0], v[1], existing, out _),
            "Add buyer");
        if (values is null) return;                       // cancelled

        ValidateBuyer(values[0], values[1], existing, out int terms);
        string? failure = await Repo.AddBuyerAsync(values[0], terms);

        Say(failure ?? $"Buyer “{values[0]}” added", ok: failure is null);
        if (failure is null) { await LoadMasterAsync(); await LoadPartiesAsync(); }
    }

    private async void AddBroker_Click(object sender, RoutedEventArgs e)
    {
        var existing = (BrokerGrid.ItemsSource as IEnumerable<Broker>)?.Select(b => b.Name).ToList() ?? [];

        var values = AppFormDialog.Show(this, "Add broker", "Add a broker",
            "The default commission is applied to new invoices; it stays editable per invoice.",
            [new FormFieldSpec("Broker name"), new FormFieldSpec("Default %", "1", Numeric: true, MaxLength: 6)],
            v => ValidateBroker(v[0], v[1], existing, out _),
            "Add broker");
        if (values is null) return;

        ValidateBroker(values[0], values[1], existing, out decimal pct);
        string? failure = await Repo.AddBrokerAsync(values[0], pct);

        Say(failure ?? $"Broker “{values[0]}” added", ok: failure is null);
        if (failure is null) { await LoadMasterAsync(); await LoadPartiesAsync(); }
    }

    /// <summary>
    /// Rename a buyer, change its default terms, or deactivate it.
    ///
    /// Add was the only operation this page had, so a typo in a name was permanent from inside the
    /// app and a buyer who stopped trading stayed in every picker for ever. The same dialog and the
    /// same ValidateBuyer rules as Add — the name is still checked for duplicates, and the buyer's
    /// own current name is excluded from that check so saving it unchanged is not a collision.
    ///
    /// The row is edited, never replaced: buyer_id is what every invoice ever raised points at.
    /// </summary>
    private async void EditBuyer_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Buyer buyer) return;

        var others = (BuyerGrid.ItemsSource as IEnumerable<Buyer>)?
            .Where(b => b.BuyerId != buyer.BuyerId).Select(b => b.Name).ToList() ?? [];

        var values = AppFormDialog.Show(this, "Edit buyer", $"Edit {buyer.Name}",
            "Renaming does not touch the invoices already raised for this buyer — they follow the "
            + "record, not the name. Active decides whether it appears in the Sales entry picker.",
            [new FormFieldSpec("Buyer name", buyer.Name),
             new FormFieldSpec("Terms (days)", buyer.DefaultTermsDays.ToString(), Numeric: true, MaxLength: 4),
             new FormFieldSpec("Active (yes/no)", buyer.Active ? "yes" : "no", MaxLength: 3)],
            v => ValidateBuyer(v[0], v[1], others, out _) ?? YesNo(v[2], out _),
            "Save buyer");
        if (values is null) return;

        ValidateBuyer(values[0], values[1], others, out int terms);
        YesNo(values[2], out bool active);

        string? failure = await Repo.UpdateBuyerAsync(buyer.BuyerId, values[0], terms, active);
        Say(failure ?? $"Buyer “{values[0]}” saved", ok: failure is null);
        if (failure is null) { await LoadMasterAsync(); await LoadPartiesAsync(); }
    }

    private async void EditBroker_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Broker broker) return;

        var others = (BrokerGrid.ItemsSource as IEnumerable<Broker>)?
            .Where(b => b.BrokerId != broker.BrokerId).Select(b => b.Name).ToList() ?? [];

        var values = AppFormDialog.Show(this, "Edit broker", $"Edit {broker.Name}",
            "The commission here is only the default for new invoices; it stays editable per "
            + "invoice and changes nothing already posted.",
            [new FormFieldSpec("Broker name", broker.Name),
             new FormFieldSpec("Default %", broker.DefaultBrokerPct.ToString("0.##"), Numeric: true, MaxLength: 6),
             new FormFieldSpec("Active (yes/no)", broker.Active ? "yes" : "no", MaxLength: 3)],
            v => ValidateBroker(v[0], v[1], others, out _) ?? YesNo(v[2], out _),
            "Save broker");
        if (values is null) return;

        ValidateBroker(values[0], values[1], others, out decimal pct);
        YesNo(values[2], out bool active);

        string? failure = await Repo.UpdateBrokerAsync(broker.BrokerId, values[0], pct, active);
        Say(failure ?? $"Broker “{values[0]}” saved", ok: failure is null);
        if (failure is null) { await LoadMasterAsync(); await LoadPartiesAsync(); }
    }

    /// A yes/no field. Typed rather than a checkbox because AppFormDialog takes text fields only,
    /// and adding a control type for one flag is more surface than the flag is worth.
    private static string? YesNo(string text, out bool value)
    {
        string t = text.Trim().ToLowerInvariant();
        value = t is "yes" or "y" or "true" or "1";
        return t is "yes" or "y" or "true" or "1" or "no" or "n" or "false" or "0"
            ? null
            : "Active must be yes or no.";
    }

    /// <summary>
    /// Saves an edited alias list. Aliases are the only editable cell on the grid — they decide
    /// whether a workbook spelling resolves on import, and there was previously nowhere in the app
    /// to see them, let alone correct one.
    /// </summary>
    /// <summary>
    /// Saves an alias list when the field is left.
    ///
    /// It used to be CellEditEnding, because ALIASES was a text column you double-clicked to open.
    /// It is now a live TextBox in the cell, exactly as Remark is on Sales entry, so the moment to
    /// save is the moment focus leaves it. EVERY RULE BELOW IS THE ONE THAT WAS THERE: the
    /// semicolons are tidied, an unchanged value writes nothing, clearing the last alias asks
    /// first, and a refusal puts the grid back to what the database holds.
    ///
    /// The binding is OneWay, so grade.Aliases still says what was SAVED while box.Text says what
    /// was typed. That gap is what makes the comparison and the confirm possible at all.
    /// </summary>
    private async void GradeAliasBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (box.DataContext is not Grade grade) return;

        string typed = box.Text.Trim();
        string tidy = string.Join(';', typed.Split(';', StringSplitOptions.RemoveEmptyEntries
                                                        | StringSplitOptions.TrimEntries));

        // NEVER ASSIGN box.Text, and this is the whole of the wandering-alias bug.
        //
        // The Text here is a ONE-WAY binding to grade.Aliases. Writing the property directly does
        // not write "through" a one-way binding the way a two-way one would -- it REPLACES it with
        // a local value, and the binding is gone for the life of that control. A DataGrid recycles
        // its row containers, so the next grade scrolled into that row got a box that no longer
        // asked the model anything and still showed the previous grade's aliases. That is why the
        // value "sometimes appeared and sometimes did not": it depended entirely on which row the
        // recycled container had last been used for.
        //
        // The binding is refreshed from the model instead, which shows the tidied text without
        // taking the binding away. Doing it now covers the no-change path below as well, so typing
        // only whitespace puts the stored value back on screen rather than leaving the whitespace.
        void ShowStored() =>
            System.Windows.Data.BindingOperations.GetBindingExpression(box, TextBox.TextProperty)?.UpdateTarget();

        if (string.Equals(tidy, grade.Aliases?.Trim() ?? "", StringComparison.Ordinal))
        { ShowStored(); return; }

        // NO DIALOG EITHER WAY, on request (Sept 2026). This field is now the same kind of field
        // Remark is on Sales entry -- a box in a cell that saves what is in it when you leave it --
        // and Remark asks nothing and announces nothing. Two boxes that look identical and behave
        // differently is worse than either behaviour on its own.
        //
        // WHAT THIS GIVES UP, said plainly rather than discovered later. Clearing the last alias
        // used to ask first, because those spellings are what let a workbook import resolve a
        // grade: without them the next import skips the rows that use them. That confirmation is
        // gone, so an alias list emptied by accident is now emptied silently. What remains is the
        // audit trail, which records the old and new value of every alias edit, so it can be read
        // back and retyped.
        //
        // The status bar still says what happened. That is not a popup -- it is the same one-line
        // report every other quiet action on this screen makes.
        string? failure = await Repo.SetGradeAliasesAsync(grade.GradeId, tidy);
        if (failure is not null)
        {
            Say(failure);
            await LoadMasterAsync();          // put the grid back to what the database holds
            return;
        }
        grade.Aliases = tidy;
        ShowStored();                 // the tidied value, through the binding, not over it

        // popup: false, or Say raises the "Done" box for a confirmation. The bar alone is right for
        // a field that saves itself as you leave it.
        Say(tidy.Length == 0
                ? $"Aliases cleared for {grade.Code}"
                : $"Aliases for {grade.Code} saved",
            ok: true, popup: false);
    }

    // ── MDM-003 · price list ────────────────────────────────────────────────

    private void PriceGrade_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PriceSizePicker is null) return;
        FillSizes(PriceGradePicker, PriceSizePicker);
    }

    private async Task LoadPricesAsync()
    {
        var prices = await Read(Repo.PricesAsync);
        if (prices is null) return;

        // The same four fields the Stock grid exposes, under the same names, so this grid can use
        // the shared GradeCellText and SizeCellText element styles rather than a fifth spelling of
        // the same two columns.
        //
        // SIZE WAS WRONG HERE. It projected s.Code, the stored value, so the price editor was the
        // one screen in the app that called a fifth of a carat "0.2" -- while the sieve picker
        // directly above it, the stock table, the sale grid and the printed sheet all said "1/5".
        // ShortName is what everything else prints; the stored code moves to the tooltip.
        var grades = Catalogue.Grades.ToDictionary(g => g.GradeId, g => g);
        var sizes = Catalogue.AllSizes.ToDictionary(s => s.SizeId, s => s);

        PriceGrid.ItemsSource = prices.Select(p => new
        {
            GradeShort = grades.TryGetValue(p.GradeId, out var g) ? g.ShortName : "?",
            GradeName = grades.TryGetValue(p.GradeId, out var gn) ? gn.DisplayName : null,
            SizeShort = sizes.TryGetValue(p.SizeId, out var z) ? z.ShortName : "?",
            SizeCode = sizes.TryGetValue(p.SizeId, out var zc) ? zc.Code : null,
            p.Context, p.PricePerCt, p.EffectiveFrom,
        }).ToList();
    }

    private async void AddPrice_Click(object sender, RoutedEventArgs e)
    {
        var (grade, size) = Pick(PriceGradePicker, PriceSizePicker);
        if (grade is null || size is null) { Field(PriceGradePicker, PickGradeSize); return; }
        if (!decimal.TryParse(PriceValue.Text, out decimal price) || price < 0)
        { Field(PriceValue, "Enter a price"); return; }

        string context = (PriceContext.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "SALE";

        // Repo closes the previous open price and opens a new one — prices are never edited in place,
        // so a valuation as of any past date still finds the price that applied then.
        string? failure = await Repo.SetPriceAsync(grade.GradeId, size.SizeId, context, price);

        Say(failure ?? $"{grade.ShortName} {size.Code} {context} = {price:N2} from today", ok: failure is null);
        if (failure is null) await LoadPricesAsync();
    }

    // ── PHASE 4 · owner dashboard ───────────────────────────────────────────

    /// The filter bar as a date window. Postgres does the KPI arithmetic; the window is all it needs.
    private (DateOnly From, DateOnly To) Period()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        return (RangePicker.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
        {
            "TODAY" => (today, today),
            "WEEK" => (today.AddDays(-(int)DateTime.Today.DayOfWeek), today),
            "MONTH" => (new DateOnly(today.Year, today.Month, 1), today),
            "QUARTER" => (new DateOnly(today.Year, (today.Month - 1) / 3 * 3 + 1, 1), today),
            "FY" => (new DateOnly(today.Month >= 4 ? today.Year : today.Year - 1, 4, 1), today),  // India: FY starts 1 April
            CustomRange => (Day(FromDate.SelectedDate) ?? today.AddMonths(-1), Day(ToDate.SelectedDate) ?? today),
            _ => (new DateOnly(2000, 1, 1), today),           // All time
        };

        static DateOnly? Day(DateTime? d) => d is null ? null : DateOnly.FromDateTime(d.Value);
    }

    /// The invoices the filter bar selects. Every breakdown groups over this list — client-side
    /// grouping of server-computed amounts, which is what the golden rule allows.
    /// <summary>
    /// What the data actually covers, captured from the unfiltered read that already happens here.
    /// An empty screen can then say WHY it is empty instead of only that it is. No extra query.
    /// </summary>
    private DateOnly? _dataFrom, _dataTo;
    private int _postedTotal;

    /// <summary>
    /// What each invoice contributes once the grade filter is applied — its own totals when no
    /// grade is chosen, and only that grade's lines when one is. Empty means "no grade filter".
    ///
    /// Every figure on this page reads through <see cref="Sale"/> rather than off VInvoice, so the
    /// tiles, the trend, the breakdowns and the table cannot disagree about what a filtered sale
    /// is worth.
    /// </summary>
    private Dictionary<long, (decimal Amount, decimal Carats, decimal Broker)> _gradeShare = [];

    /// One invoice's contribution under the current filters.
    /// <summary>
    /// Every Dashboard figure opens the invoices behind it.
    ///
    /// ONE HANDLER, EIGHT TILES, each naming its figure in Tag. Eight near-identical handlers is
    /// how the wording drifts apart -- four of these are the same list read four ways, and they
    /// should say so in the same voice.
    ///
    /// THE SAME INVOICES THE CHARTS USE. _drill is what the range, buyer, grade and search boxes
    /// have narrowed to, and Sale() applies the grade share, so a figure opened with a grade filter
    /// set shows that grade's part of each invoice and not the whole document. Anything else would
    /// answer a different question from the one the number asked.
    ///
    /// TWO OF THEM ARE NOT INVOICES AT ALL. Inventory value is stock, and Margin is a ratio whose
    /// interesting part is which invoices could not be costed -- so those two say what they are made
    /// of rather than pretending to a list they do not have.
    /// </summary>
    private void DashFigure_Click(object sender, MouseButtonEventArgs e)
    {
        string figure = (sender as FrameworkElement)?.Tag as string ?? "";
        var rows = _drill;
        string scope = $"{rows.Count:N0} invoice(s) in this view";

        static string Line(VInvoice i, string money, string extra) =>
            $"{money} · {i.InvoiceNo} · {i.BuyerName} · {i.InvoiceDate:dd MMM yyyy}{extra}";

        switch (figure)
        {
            case "sales":
            {
                var byValue = rows.OrderByDescending(i => Sale(i).Amount).ToList();
                AppDialog.Info(this, "Total sales",
                    $"{Money.Short(byValue.Sum(i => Sale(i).Amount))} across {byValue.Count:N0} invoice(s)",
                    scope,
                    [("Carats sold", $"{byValue.Sum(i => Sale(i).Carats):N4} ct"),
                     ("Largest", byValue.Count == 0 ? "—" : byValue[0].InvoiceNo ?? "")],
                    byValue.Count == 0 ? null : "Every invoice in this view, largest first",
                    byValue.Count == 0 ? null : byValue.Select(i =>
                        Line(i, Money.Short(Sale(i).Amount), $" · {Sale(i).Carats:N4} ct")),
                    "Amount is what was invoiced, before anything received. With a grade filter set "
                    + "this is that grade's share of each invoice.");
                return;
            }

            case "carats":
            {
                var byCt = rows.OrderByDescending(i => Sale(i).Carats).ToList();
                AppDialog.Info(this, "Carats sold",
                    $"{byCt.Sum(i => Sale(i).Carats):N4} ct across {byCt.Count:N0} invoice(s)",
                    scope,
                    [("Invoiced", Money.Short(byCt.Sum(i => Sale(i).Amount)))],
                    byCt.Count == 0 ? null : "Every invoice in this view, heaviest first",
                    byCt.Count == 0 ? null : byCt.Select(i =>
                        Line(i, $"{Sale(i).Carats:N4} ct", $" · {Money.Short(Sale(i).Amount)}")),
                    "Carats sold counts the SELECTION on each line. Rejected carats are not sold and "
                    + "are reported separately on the Stock page.");
                return;
            }

            case "rate":
            {
                decimal amount = rows.Sum(i => Sale(i).Amount);
                decimal carats = rows.Sum(i => Sale(i).Carats);
                AppDialog.Info(this, "Blended rate",
                    carats == 0 ? "No carats sold, so there is no rate"
                                : $"{Money.Short(amount / carats)} per ct",
                    scope,
                    [("Invoiced", Money.Short(amount)), ("Carats sold", $"{carats:N4} ct"),
                     ("Rate", carats == 0 ? "—" : $"{Money.Short(amount / carats)} per ct")],
                    rows.Count == 0 ? null : "The invoices it is blended from, dearest per carat first",
                    rows.Count == 0 ? null : rows
                        .Where(i => Sale(i).Carats > 0)
                        .OrderByDescending(i => Sale(i).Amount / Sale(i).Carats)
                        .Select(i => Line(i, $"{Money.Short(Sale(i).Amount / Sale(i).Carats)} per ct",
                                          $" · {Sale(i).Carats:N4} ct")),
                    "A blended rate is the whole amount divided by the whole weight, not the average "
                    + "of the line rates: a heavy line pulls it further than a light one.");
                return;
            }

            case "broker":
            {
                var brokered = rows.Where(i => Sale(i).Broker != 0)
                                   .OrderByDescending(i => Sale(i).Broker).ToList();
                AppDialog.Info(this, "Broker cost",
                    $"{Money.Short(brokered.Sum(i => Sale(i).Broker))} payable to brokers",
                    scope,
                    [("Invoices with a broker", $"{brokered.Count:N0} of {rows.Count:N0}")],
                    brokered.Count == 0 ? null : "Which invoices carry it",
                    brokered.Count == 0 ? null : brokered.Select(i =>
                        Line(i, Money.Short(Sale(i).Broker),
                             $" · {i.BrokerName ?? "broker"} at {i.BrokerPct:N2}%")),
                    "Brokerage is a percentage of the line amount, set per invoice and editable on "
                    + "each one.");
                return;
            }

            case "outstanding":
            {
                var owed = rows.Where(i => i.Outstanding > 0)
                               .OrderByDescending(i => i.Outstanding).ToList();
                AppDialog.Info(this, "Outstanding",
                    $"{Money.Short(owed.Sum(i => i.Outstanding))} receivable",
                    scope,
                    [("Invoices owing", $"{owed.Count:N0} of {rows.Count:N0}"),
                     ("Overdue", $"{owed.Count(i => i.IsOverdue):N0}")],
                    owed.Count == 0 ? null : "Who owes it, most first",
                    owed.Count == 0 ? null : owed.Select(i =>
                        Line(i, Money.Short(i.Outstanding),
                             $" · due {i.DueDate:dd MMM yyyy}{(i.IsOverdue ? " · OVERDUE" : "")}")),
                    "Outstanding is the invoice total less everything received against it. "
                    + "Receivables shows the same money aged into bands.");
                return;
            }

            case "confirmed":
            {
                AppDialog.Info(this, "Confirmed sales",
                    $"{rows.Count:N0} invoice(s) in this view",
                    scope,
                    [("Invoiced", Money.Short(rows.Sum(i => Sale(i).Amount))),
                     ("Carats", $"{rows.Sum(i => Sale(i).Carats):N4} ct"),
                     ("Still owing", Money.Short(rows.Sum(i => i.Outstanding)))],
                    rows.Count == 0 ? null : "Every one of them, newest first",
                    rows.Count == 0 ? null : rows
                        .OrderByDescending(i => i.InvoiceDate)
                        .Select(i => Line(i, Money.Short(Sale(i).Amount), $" · {i.Status}")),
                    "A confirmed sale is a POSTED invoice. Drafts are not counted and have moved no "
                    + "stock.");
                return;
            }

            case "margin":
            {
                var costed = rows.Where(i => i.CostTotal is not null).ToList();
                var uncosted = rows.Where(i => i.CostTotal is null).ToList();
                AppDialog.Info(this, "Margin",
                    $"{Money.Short(rows.Sum(i => i.Margin ?? 0))} on {costed.Count:N0} of {rows.Count:N0} invoice(s)",
                    scope,
                    [("Costed", $"{costed.Count:N0}"), ("Not costable", $"{uncosted.Count:N0}")],
                    uncosted.Count == 0 ? null : "The invoices with no cost behind them",
                    uncosted.Count == 0 ? null : uncosted.Select(i =>
                        Line(i, Money.Short(Sale(i).Amount), " · no cost recorded")),
                    "Margin needs an average cost for every bucket a line sold from. An imported "
                    + "invoice carries none — its carats were already out of the opening balance — "
                    + "so it is left out of the figure rather than counted at zero cost.");
                return;
            }

            case "inventory":
            {
                AppDialog.Info(this, "Inventory value",
                    "This figure is stock, not sales",
                    "Every bucket, whatever the Dashboard filters say",
                    [("Where it is listed", "Stock page")],
                    listTitle: null, bullets: null,
                    note: "Inventory value is the whole position at average cost and does not move "
                        + "with the date range beside it. Open Stock, where the same figure lists "
                        + "the buckets it is made of, dearest first.");
                return;
            }
        }
    }

    /// <summary>
    /// A figure that SETS THE FILTER, rather than opening a list of its own.
    ///
    /// The first version of this opened a dialog listing the invoices behind each band. It was
    /// redundant and the client said so: the AGE box beside the tiles already narrows the table to
    /// exactly those rows. Two surfaces answering one question is how the scopes drift apart --
    /// that dialog managed it within a day, titling itself "1 to 30 days" over a sub-head reading
    /// "Every age", because the title described the band and the sub-head described the page.
    ///
    /// So the tile now does what the desk would have done by hand: it sets the filter. The rows
    /// appear in the real grid, sortable and exportable like every other row on the page, and
    /// there is one scope on screen instead of two. The figure stays traceable, which was the
    /// whole point; it just stops being its own little report.
    ///
    /// The same reasoning holds on Audit and Users below. Where a page has NO filter behind a
    /// figure -- Stock's rejected carats, the Dashboard's eight -- a dialog is the only way in and
    /// stays.
    /// </summary>
    private void RecBand_Click(object sender, MouseButtonEventArgs e)
    {
        string band = (sender as FrameworkElement)?.Tag as string ?? "";

        if (band == "buyer")
        {
            // The detail card's total is the selected buyer's whole position, so the filter that
            // says the same thing is theirs, across every age.
            if (ReceivablesGrid.SelectedItem is not VReceivablesAgeing row) return;
            Choose(ReceivablesBucket, "All ages");
            Choose(ReceivablesBuyer, row.BuyerName);
        }
        else Choose(ReceivablesBucket, band);

        ApplyReceivablesFilter();
        ReceivablesGrid.Focus();
    }

    /// <summary>
    /// Selects an item on a filter list, quietly doing nothing if this run has no such value.
    ///
    /// The age and buyer lists are rebuilt from whatever came back, so a band with no invoices in
    /// it is not on the list at all -- and its tile still exists, reading zero. Clicking that
    /// should leave the page as it was, not throw.
    /// </summary>
    private static void Choose(System.Windows.Controls.ComboBox list, string value)
    {
        if (list.Items.Contains(value)) list.SelectedItem = value;
    }

    /// <summary>The audit counts: the same rows the ACTION box beside them selects.</summary>
    private void AuditCount_Click(object sender, MouseButtonEventArgs e)
    {
        string action = (sender as FrameworkElement)?.Tag as string ?? "";

        var item = AuditAction.Items.OfType<System.Windows.Controls.ComboBoxItem>()
            .FirstOrDefault(i => (i.Tag?.ToString() ?? "") == action);
        if (item is null) return;

        AuditAction.SelectedItem = item;
        ApplyAuditFilter();
        AuditGrid.Focus();
    }

    /// <summary>The user counts, likewise through the ROLE and STATUS boxes.</summary>
    private void UserCount_Click(object sender, MouseButtonEventArgs e)
    {
        string which = (sender as FrameworkElement)?.Tag as string ?? "";

        // Status first, since three of the four tiles say nothing about it and should not leave a
        // stale one applied.
        var status = UserStatus.Items.OfType<System.Windows.Controls.ComboBoxItem>()
            .FirstOrDefault(i => (i.Tag?.ToString() ?? "") == (which == "active" ? "ACTIVE" : ""));
        if (status is not null) UserStatus.SelectedItem = status;

        // "owner" as the book spells it: role has no CHECK constraint, so "Owner" and "owner" both
        // occur and an exact compare would find neither reliably.
        Choose(UserRole, which == "owner"
            ? UserRole.Items.OfType<string>().FirstOrDefault(
                  r => string.Equals(r.Trim(), "owner", StringComparison.OrdinalIgnoreCase)) ?? ""
            : "All roles");

        ApplyUserFilter();
        UserGrid.Focus();
    }

    private (decimal Amount, decimal Carats, decimal Broker) Sale(VInvoice i)
    {
        if (_gradeShare.Count == 0) return (i.AmountTotal, i.CaratsSold, i.BrokerPayable);
        return _gradeShare.TryGetValue(i.InvoiceId, out var share) ? share : (0m, 0m, 0m);
    }

    /// <summary>
    /// Every invoice, cached. The date, buyer and search filters are all applied in memory below,
    /// so this list does not depend on them — yet it was re-fetched on every filter change, paging
    /// 1,443 invoices over two round trips and raising the full-page veil each time. Cleared by
    /// Refresh and by re-entering the tab, which are the moments an invoice could have been posted
    /// or cancelled.
    /// </summary>
    private List<VInvoice>? _dashInvoices;

    private async Task<List<VInvoice>> FilteredInvoicesAsync()
    {
        var (from, to) = Period();
        var all = _dashInvoices ??= await Read(Repo.InvoicesAsync) ?? [];

        var posted = all.Where(i => i.Status == InvoiceStatus.POSTED).ToList();
        _postedTotal = posted.Count;
        _dataFrom = posted.Count == 0 ? null : posted.Min(i => i.InvoiceDate);
        _dataTo = posted.Count == 0 ? null : posted.Max(i => i.InvoiceDate);

        var rows = all.Where(i => i.Status == InvoiceStatus.POSTED
                               && i.InvoiceDate >= from && i.InvoiceDate <= to);
        // { BuyerId: > 0 }, not just "is Buyer": the list now carries an All-buyers row at the top and
        // its id is 0. Matching that as a real buyer would filter to invoices belonging to buyer
        // zero, of which there are none, and the dashboard would read empty.
        if (FilterBuyer.SelectedItem is Buyer { BuyerId: > 0 } buyer)
            rows = rows.Where(i => i.BuyerId == buyer.BuyerId);
        var list = rows.ToList();

        // Grade lives on the line, not the invoice, so a grade filter needs the lines. Read only
        // when a grade is actually chosen — this is the one query on the page that is not needed
        // for the default view.
        _gradeShare = [];
        if (FilterGrade.SelectedItem is Grade grade)
        {
            // Quiet: this one genuinely depends on the range, so it cannot be cached — but it runs
            // in response to a filter, and a filter must not blank the page it is narrowing.
            var lines = await Read(() => Repo.SalesLinesAsync(from, to), veil: false) ?? [];
            _gradeShare = lines
                .Where(l => l.GradeCode == grade.Code)
                .GroupBy(l => l.InvoiceId)
                .ToDictionary(g => g.Key, g => (
                    Amount: g.Sum(l => l.Amount),
                    Carats: g.Sum(l => l.SelectionCt),
                    // Broker is a percentage of the pre-broker amount on the line, the same way
                    // v_invoice derives the invoice's own payable.
                    Broker: g.Sum(l => l.AmountPreBroker * l.BrokerPct / 100m)));

            // An invoice with no line of this grade contributes nothing, so it leaves the page
            // rather than sitting in the table at zero.
            list = list.Where(i => _gradeShare.ContainsKey(i.InvoiceId)).ToList();
        }

        return list;
    }

    /// Set while a handler is changing the other control, so the two do not answer each other.
    private bool _syncingRange;

    private void Range_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FromDate is null || _syncingRange) return;    // fires once during XAML load

        // A named range computes its own dates, so leaving the last custom pair sitting in the
        // boxes would show two dates that no longer describe what is on screen.
        if ((RangePicker.SelectedItem as ComboBoxItem)?.Tag?.ToString() != CustomRange)
        {
            _syncingRange = true;
            FromDate.SelectedDate = ToDate.SelectedDate = null;
            FromDate.BlackoutDates.Clear(); ToDate.BlackoutDates.Clear();
            _syncingRange = false;

            // A named range is complete the moment it is picked, so it applies itself. Choosing
            // "Custom…" is not: it applies once a date arrives, from CustomDate_Changed.
            AutoApply();
        }
    }

    /// <summary>
    /// Re-runs the dashboard for whatever the filter row now says. Every control that changes the
    /// scope calls this, so the figures can never sit there describing a filter the user has
    /// already moved on from — the state that made the range read "Custom…" while the trend below
    /// still showed the previous period.
    ///
    /// Guarded because the loads overlap: each one is several round trips, and a second started
    /// mid-flight would race the first to write the same tiles. A change arriving during a load
    /// is remembered and run once the load finishes, so the last thing picked always wins.
    /// </summary>
    private bool _dashLoading, _dashPending;

    /// <summary>
    /// Fire-and-forget from three places, and a Task rather than async void so a failure inside
    /// the load surfaces through Report rather than reaching the dispatcher unhandled.
    /// </summary>
    private void AutoApply() => _ = AutoApplyAsync();

    private async Task AutoApplyAsync()
    {
        if (RangePicker is null || _syncingRange) return;      // still loading the XAML

        if (_dashLoading) { _dashPending = true; return; }

        _dashLoading = true;
        try
        {
            // Awaits the load itself rather than yielding past an async void call. The first
            // version yielded and hoped the continuation came back on the UI thread — true under
            // WPF, which installs a SynchronizationContext, but not true anywhere without one, and
            // the continuation then touched controls from a thread-pool thread.
            do
            {
                _dashPending = false;
                await LoadDashboardAsync();
            }
            while (_dashPending);
        }
        catch (Exception ex)
        {
            // async void used to let this reach the dispatcher and close the app. The dashboard is
            // a read: a failed one belongs in the status bar, with the page as it was.
            Say(ex.Message);
        }
        finally
        {
            _dashLoading = false;
        }
    }

    /// The buyer and grade pickers scope the same page. Without these they only took effect when
    /// Apply was pressed, which is what kept the button necessary.
    private void DashFilter_Changed(object sender, SelectionChangedEventArgs e) => AutoApply();

    /// <summary>
    /// The date boxes used to be disabled unless the range was already "Custom…", which reads as
    /// two broken fields — there is nothing on them to say the drop-down is the way in. Picking a
    /// date now selects Custom itself. Period() is unchanged: it still reads these two boxes only
    /// when the range says CUSTOM.
    /// </summary>
    private void CustomDate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RangePicker is null || _syncingRange) return;

        // WHICH box was touched decides which one moves if the range inverts. The one the user
        // just set is the one they meant.
        SyncDateBounds(sender as DatePicker);

        if (FromDate.SelectedDate is null && ToDate.SelectedDate is null) return;

        if ((RangePicker.SelectedItem as ComboBoxItem)?.Tag?.ToString() != CustomRange)
        {
            _syncingRange = true;
            RangePicker.SelectedItem = RangePicker.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(i => i.Tag?.ToString() == CustomRange);
            _syncingRange = false;
        }

        // Applied on any date at all. SyncDateBounds has already straightened the range if this
        // pick inverted it, so what reaches here always exists — a "From" on its own reads as
        // open-ended, which is how Period() already treats it.
        AutoApply();
    }

    /// <summary>
    /// Keeps the two calendars describing a range that can exist. A "To" earlier than "From"
    /// matches nothing at all, and an empty dashboard reads as missing data rather than as an
    /// impossible filter.
    ///
    /// STRAIGHTENED, NOT FORBIDDEN. This used to black the offending days out, and the trap that
    /// set was worse than the problem: with From and To both on 19 Aug, every day after the 19th
    /// was dead in the From calendar and every day before it was dead in the To calendar. Moving
    /// the range forward to include today was only possible by touching To first, and nothing on
    /// screen said so — two thirds of the month simply refused to be clicked.
    ///
    /// So every day is offered, and a pick that would invert the range drags the other end along
    /// instead. Whichever box the user just set is the one that stands: setting From past To
    /// pushes To out, setting To before From pulls From back. The range is always valid and the
    /// calendar never argues.
    ///
    /// Also opens the second calendar near the first: left to itself it opens on today, which is
    /// how the two ended up months apart.
    /// </summary>
    /// <param name="changed">
    /// The box the user just set, so the other one is the one that gives way. Null on the calls
    /// that are not a user's pick -- a preset range, or the first load -- and then "To" moves, as
    /// it did before.
    /// </param>
    private void SyncDateBounds(DatePicker? changed = null)
    {
        if (FromDate is null || ToDate is null) return;

        // Every day stays pickable. Anything left over from an older build goes with it.
        FromDate.BlackoutDates.Clear();
        ToDate.BlackoutDates.Clear();

        if (FromDate.SelectedDate is { } from && ToDate.SelectedDate is { } to && to < from)
        {
            _syncingRange = true;

            if (ReferenceEquals(changed, ToDate))
            {
                FromDate.SelectedDate = to;
                Say("\"From\" was after \"To\" — the start date has been moved to match the end");
            }
            else
            {
                ToDate.SelectedDate = from;
                Say("\"To\" was before \"From\" — the end date has been moved to match the start");
            }

            _syncingRange = false;
        }

        // The second calendar opens beside the first rather than on today.
        if (FromDate.SelectedDate is { } start && ToDate.SelectedDate is null)
            ToDate.DisplayDate = start;
    }

    /// <summary>
    /// A wheel over an inner list should keep scrolling the page once that list has nowhere left
    /// to go. WPF stops at the innermost scroller instead of bubbling, so hovering the bar list or
    /// the invoice table left the page apparently stuck.
    /// </summary>
    private void InnerWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || DashScroll is null) return;

        var inner = sender as ScrollViewer ?? Descendant<ScrollViewer>((DependencyObject)sender);
        if (inner is not null)
        {
            bool canGoUp = e.Delta > 0 && inner.VerticalOffset > 0.5;
            bool canGoDown = e.Delta < 0 && inner.VerticalOffset < inner.ScrollableHeight - 0.5;
            if (canGoUp || canGoDown) return;             // the inner list still has room
        }

        e.Handled = true;
        DashScroll.ScrollToVerticalOffset(DashScroll.VerticalOffset - e.Delta);
    }

    private static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) return hit;
            if (Descendant<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    private void ClearDrillSearch_Click(object sender, RoutedEventArgs e)
    {
        DrillSearch.Clear();
        DrillSearch.Focus();
    }

    private List<VInvoice> _drill = [];

    /// <summary>
    /// Plots invoice totals over time from the rows already fetched for the drill-down. No query
    /// and no server-side aggregation: the same invoices that fill the table below are grouped
    /// here, so the two can never disagree.
    ///
    /// Points are computed against the canvas's real size rather than in a fixed 100x40 space that
    /// a Viewbox then stretches. A Viewbox scales the stroke with the geometry, and the two axes
    /// here scale by very different factors — roughly 11x across against 2.6x down — so a 2px line
    /// came out as a wedge that changed thickness with its own slope. Measuring is safe because
    /// the canvas raises SizeChanged, which redraws.
    /// </summary>
    private void DrawTrend(List<VInvoice> invoices)
    {
        _trend = invoices;
        RenderTrend();
    }

    /// The invoices behind the trend, kept so a resize can redraw without refetching.
    private List<VInvoice> _trend = [];

    private void TrendCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderTrend();

    /// Where each point landed, so the cursor can be matched to one without re-deriving the maths.
    private readonly List<(double X, double Y, string When, decimal Value, decimal Share)> _trendPoints = [];
    private double _plotTop, _plotBottom;

    /// <summary>
    /// Picks the point nearest the cursor horizontally and shows its figures. Nearest-by-x rather
    /// than hit-testing a marker: a 9px target is a game of skill, and every x inside the plot has
    /// exactly one bucket it belongs to.
    /// </summary>
    private void TrendCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_trendPoints.Count == 0 || TrendTip is null) { HideTrendTip(); return; }

        var at = e.GetPosition(TrendCanvas);
        int nearest = 0;
        for (int i = 1; i < _trendPoints.Count; i++)
            if (Math.Abs(_trendPoints[i].X - at.X) < Math.Abs(_trendPoints[nearest].X - at.X))
                nearest = i;

        var p = _trendPoints[nearest];

        TrendHighlight.Visibility = Visibility.Visible;
        Canvas.SetLeft(TrendHighlight, p.X - 6.5);
        Canvas.SetTop(TrendHighlight, p.Y - 6.5);

        TrendRule.Visibility = Visibility.Visible;
        TrendRule.X1 = TrendRule.X2 = p.X;
        TrendRule.Y1 = _plotTop;
        TrendRule.Y2 = _plotBottom;

        TipWhen.Text = p.When;
        TipValue.Text = Money.Short(p.Value);
        TipShare.Text = $"{p.Share:N1}% of the period";

        // Measured before placing, so the card is clamped by its real width rather than a guess,
        // and flips to the left of the point when it would otherwise leave the plot.
        TrendTip.Visibility = Visibility.Visible;
        TrendTip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tw = TrendTip.DesiredSize.Width, th = TrendTip.DesiredSize.Height;

        double left = p.X + 14;
        if (left + tw > TrendCanvas.ActualWidth) left = p.X - 14 - tw;
        Canvas.SetLeft(TrendTip, Math.Max(0, left));
        Canvas.SetTop(TrendTip, Math.Clamp(p.Y - th - 12, 0, Math.Max(0, TrendCanvas.ActualHeight - th)));
    }

    private void TrendCanvas_MouseLeave(object sender, MouseEventArgs e) => HideTrendTip();

    private void HideTrendTip()
    {
        if (TrendTip is not null) TrendTip.Visibility = Visibility.Collapsed;
        if (TrendHighlight is not null) TrendHighlight.Visibility = Visibility.Collapsed;
        if (TrendRule is not null) TrendRule.Visibility = Visibility.Collapsed;
    }

    private void RenderTrend()
    {
        if (TrendPath is null || TrendCanvas is null) return;

        double w = TrendCanvas.ActualWidth, h = TrendCanvas.ActualHeight;
        if (w <= 1 || h <= 1) return;          // not laid out yet; SizeChanged will call back

        TrendPath.Points.Clear();
        TrendFill.Points.Clear();

        // Wipe what the last render drew BEFORE deciding whether this one can draw anything. This
        // used to happen further down, past the two early returns — so narrowing the range to a
        // single invoice printed "a trend needs at least two points" over the previous chart's
        // dots and axis, still sitting on the canvas. The message and the picture then said
        // different things, and the picture was two filters out of date.
        //
        // Named children are XAML's (the polylines, guide line, highlight, tip card); only what
        // this method added is anonymous.
        for (int i = TrendCanvas.Children.Count - 1; i >= 0; i--)
            if (TrendCanvas.Children[i] is FrameworkElement drawn && drawn.Name.Length == 0)
                TrendCanvas.Children.RemoveAt(i);

        // Sale(i), not AmountTotal: with a grade filter set, an invoice's contribution is that
        // grade's lines only, and the trend has to plot the same money the tiles add up.
        var dated = _trend.Where(i => Sale(i).Amount > 0).ToList();
        if (dated.Count < 2)
        {
            // One point is not a trend, and an empty chart with a stray dot reads as broken. Say
            // which of the two it is: "no invoices" in front of a single invoice sends people
            // looking for missing data that is not missing.
            //
            // And say what to do about it. The zero-invoice branch has always named the range and
            // pointed at All time; this one just stated the rule and stopped, so a default range of
            // "This month" on a book whose sales ended last month read as a broken chart rather
            // than as a range that needs widening.
            TrendEmpty.Text = dated.Count == 1
                ? "Only one invoice in this selection — a trend needs at least two points." + WidenHint()
                : EmptyReason();
            TrendEmpty.Visibility = Visibility.Visible;
            TrendCaption.Text = "";
            TrendPeak.Text = "";
            _trendPoints.Clear();
            HideTrendTip();
            return;
        }
        TrendEmpty.Visibility = Visibility.Collapsed;

        // Day buckets over a short range, months over a long one — 700 daily points across the
        // canvas is a solid block, not a line.
        var span = dated.Max(i => i.InvoiceDate).DayNumber - dated.Min(i => i.InvoiceDate).DayNumber;
        bool byMonth = span > 92;

        var buckets = dated
            .GroupBy(i => byMonth
                ? new DateOnly(i.InvoiceDate.Year, i.InvoiceDate.Month, 1)
                : i.InvoiceDate)
            .Select(g => (Key: g.Key, Total: g.Sum(x => Sale(x).Amount)))
            .OrderBy(p => p.Key)
            .ToList();

        decimal peak = buckets.Max(p => p.Total);
        decimal total = buckets.Sum(p => p.Total);
        if (peak <= 0) { TrendEmpty.Visibility = Visibility.Visible; return; }

        // Room at the left for the value labels and at the foot for the dates, so the line is
        // never drawn under its own axis.
        const double padTop = 10, padBottom = 20, padLeft = 62, padRight = 8;
        double plot = h - padTop - padBottom;
        double plotWidth = Math.Max(1, w - padLeft - padRight);

        double X(int i) => padLeft + (buckets.Count == 1 ? plotWidth / 2 : i * plotWidth / (buckets.Count - 1));
        double Y(decimal v) => padTop + plot - (double)(v / peak) * plot;

        DrawTrendAxis(peak, padLeft, w - padRight, Y);
        DrawTrendLine(buckets, X, Y, padTop + plot);
        DrawTrendMarkers(buckets, byMonth, total, X, Y);

        _plotTop = padTop;
        _plotBottom = padTop + plot;

        DrawTrendDateLabels(buckets, byMonth, X, padLeft, w - padRight, padTop + plot);
        ShowTrendSummary(buckets, byMonth, peak);
    }

    /// Four steps of the real peak, not a rounded invention — each a gridline and its value label.
    private void DrawTrendAxis(decimal peak, double left, double right, Func<decimal, double> Y)
    {
        var scale = AxisScale(peak);

        for (int step = 0; step <= 4; step++)
        {
            decimal value = peak * step / 4;
            double y = Y(value);

            TrendCanvas.Children.Add(Line(left, y, right, y,
                (Brush)FindResource("BorderBrush"), step == 0 ? 1 : 0.6));

            var label = new TextBlock
            {
                Text = scale(value),
                FontSize = 10,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                Width = left - 8,
                TextAlignment = TextAlignment.Right,
            };
            Canvas.SetLeft(label, 0);
            Canvas.SetTop(label, y - 7);
            TrendCanvas.Children.Add(label);
        }
    }

    /// The line, plus the two extra points that close the fill down onto the baseline.
    private void DrawTrendLine(List<(DateOnly Key, decimal Total)> buckets,
                               Func<int, double> X, Func<decimal, double> Y, double baseline)
    {
        for (int i = 0; i < buckets.Count; i++)
        {
            var p = new Point(X(i), Y(buckets[i].Total));
            TrendPath.Points.Add(p);
            TrendFill.Points.Add(p);
        }
        TrendFill.Points.Add(new Point(X(buckets.Count - 1), baseline));
        TrendFill.Points.Add(new Point(X(0), baseline));
    }

    /// A marker per point, each carrying its own figures. Real numbers for that point only — the
    /// bucket, its total, and its share of the period. Nothing here restates the axis.
    private void DrawTrendMarkers(List<(DateOnly Key, decimal Total)> buckets, bool byMonth,
                                  decimal total, Func<int, double> X, Func<decimal, double> Y)
    {
        string pointUnit = byMonth ? "MMM yyyy" : DayMonthYear;
        _trendPoints.Clear();

        for (int i = 0; i < buckets.Count; i++)
        {
            decimal share = total == 0 ? 0 : buckets[i].Total / total * 100;
            double x = X(i), y = Y(buckets[i].Total);

            var dot = new Ellipse
            {
                Width = 9, Height = 9,
                Fill = (Brush)FindResource("SurfaceBrush"),
                Stroke = (Brush)FindResource("AccentBrush"),
                StrokeThickness = 2,
                ToolTip = $"{buckets[i].Key.ToString(pointUnit)}\n{Money.Short(buckets[i].Total)}\n"
                          + $"{share:N1}% of the period",
            };
            Canvas.SetLeft(dot, x - 4.5);
            Canvas.SetTop(dot, y - 4.5);
            TrendCanvas.Children.Add(dot);

            _trendPoints.Add((x, y, buckets[i].Key.ToString(pointUnit), buckets[i].Total, share));
        }
    }

    /// First, middle and last. More than three collide below about 700px.
    private void DrawTrendDateLabels(List<(DateOnly Key, decimal Total)> buckets, bool byMonth,
                                     Func<int, double> X, double left, double right, double baseline)
    {
        int[] at = buckets.Count <= 2
            ? [0, buckets.Count - 1]
            : [0, buckets.Count / 2, buckets.Count - 1];

        foreach (int i in at)
        {
            var label = new TextBlock
            {
                Text = buckets[i].Key.ToString(byMonth ? "MMM yy" : "dd MMM"),
                FontSize = 10,
                Foreground = (Brush)FindResource("TextMutedBrush"),
            };
            label.Measure(new Size(200, 20));
            Canvas.SetLeft(label, Math.Clamp(X(i) - label.DesiredSize.Width / 2,
                                             left, right - label.DesiredSize.Width));
            Canvas.SetTop(label, baseline + 4);
            TrendCanvas.Children.Add(label);
        }
    }

    /// The caption, the peak, and the hover summary — the highest and lowest buckets by name and
    /// amount, plus the total the line adds up to.
    private void ShowTrendSummary(List<(DateOnly Key, decimal Total)> buckets, bool byMonth, decimal peak)
    {
        TrendCaption.Text = $"{Plural(buckets.Count, byMonth ? "month" : "day")} · "
                            + $"{buckets[0].Key:dd MMM yyyy} to {buckets[^1].Key:dd MMM yyyy}";
        TrendPeak.Text = $"peak {Money.Short(peak)}";

        var high = buckets.MaxBy(b => b.Total);
        var low = buckets.MinBy(b => b.Total);
        string unit = byMonth ? "MMM yyyy" : DayMonthYear;
        TrendCanvas.ToolTip =
            $"{Plural(buckets.Count, byMonth ? "month" : "day")} plotted\n"
            + $"Highest · {high.Key.ToString(unit)} · {Money.Short(high.Total)}\n"
            + $"Lowest · {low.Key.ToString(unit)} · {Money.Short(low.Total)}\n"
            + $"Total · {Money.Short(buckets.Sum(b => b.Total))}";
    }

    /// <summary>
    /// Why the current filters produced nothing. "Nothing in this period" is true but useless: it
    /// does not say whether the range is before the data, after it, or narrowed away by a buyer.
    /// Every branch below is a fact about rows already in memory.
    /// </summary>
    /// <summary>
    /// <summary>
    /// Stops a DatePicker leaving its own text highlighted blue after the calendar sets a date.
    ///
    /// WPF re-focuses the DatePickerTextBox when the calendar closes and selects all of it, so the
    /// box you just filled reads as "wrong" or as text about to be overtyped — on the one value
    /// that is definitely correct.
    ///
    /// Registered once, for every DatePicker in the window: the dashboard's From and To, the entry
    /// screen's invoice date, the stock import's as-at. Handling it per-control fixed one picker
    /// and left the rest, and the next date field added would have arrived broken.
    ///
    /// ApplicationIdle, not Loaded or Background: picking a date raises SelectedDateChanged, and
    /// only THEN does the calendar close and re-focus the text box, which is what selects the text.
    /// Anything sooner is overwritten a moment later by the very selection it is trying to clear —
    /// which is exactly why clearing it at Loaded priority appeared to do nothing at all.
    /// </summary>
    /// <summary>
    /// Drops the blue highlight a DatePicker leaves over its own text after the calendar closes.
    ///
    /// Wired per picker in XAML, not once at the window: DatePicker.SelectedDateChangedEvent is
    /// registered RoutingStrategy.Direct, so it never reaches an ancestor handler. That is exactly
    /// why the entry screen's date behaved and the dashboard's From and To did not — one had the
    /// handler on the control, the others were relying on bubbling that does not happen.
    ///
    /// Queued at Input priority because DatePickerTextBox selects all of its text in OnGotFocus,
    /// and closing the calendar hands focus back to it — so the selection lands after this event
    /// returns, and anything cleared synchronously is simply overwritten.
    /// </summary>
    private void DatePicker_CalendarClosed(object sender, RoutedEventArgs e) =>
        Deselect((DatePicker)sender);

    private static void Deselect(DatePicker picker) =>
        picker.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (picker.Template?.FindName("PART_TextBox", picker) is TextBox box)
            {
                box.SelectionLength = 0;
                box.CaretIndex = box.Text.Length;
            }
        });

    /// " Sales run from … to … — try All time, or widen the range.", or "" when the range already
    /// covers everything and widening would change nothing.
    ///
    /// Uses the same _dataFrom/_dataTo the zero-invoice message does, so both branches point at the
    /// same dates rather than one of them guessing.
    /// </summary>
    private string WidenHint()
    {
        if (_dataFrom is not { } first || _dataTo is not { } last) return "";

        var (from, to) = Period();
        return from <= first && to >= last
            ? ""      // already showing everything: there is nothing wider to suggest
            : $" Sales run from {first:dd MMM yyyy} to {last:dd MMM yyyy} — "
              + "try All time, or widen the range.";
    }

    private string EmptyReason()
    {
        var (from, to) = Period();
        string span = $"{from:dd MMM yyyy} to {to:dd MMM yyyy}";

        if (_postedTotal == 0)
            return "No posted invoices exist yet.";

        // Invoices in range, all of them worth nothing. The chart plots money and had nothing to
        // plot, so it said "No sales" directly above a drill-down table listing them — two panels
        // on one screen contradicting each other over a parcel that was rejected in full. Both are
        // right; only the wording was wrong.
        int worthless = _trend.Count(i => Sale(i).Amount == 0);
        if (worthless > 0 && worthless == _trend.Count)
            return $"No sales worth anything in {span}. "
                   + $"{Plural(worthless, "invoice")} posted in this period, every one of them 0.00 "
                   + "— fully rejected parcels. They are listed below.";

        if (_dataTo is { } last && from > last)
            return $"No sales in {span}. The most recent sale was {last:dd MMM yyyy} — "
                   + "try All time, or move the range back.";

        if (_dataFrom is { } first && to < first)
            return $"No sales in {span}. Sales start on {first:dd MMM yyyy}.";

        if (FilterBuyer.SelectedItem is Buyer { BuyerId: > 0 } buyer)
            return $"No sales for {buyer.Name} in {span}.";

        return $"No sales in {span}.";
    }

    /// <summary>
    /// What is wrong with the filter bar, if anything, said before a load runs rather than after it
    /// returns nothing. Only impossible states are refused — an empty result is a legitimate answer.
    /// </summary>
    private string? FilterProblem()
    {
        bool custom = (RangePicker.SelectedItem as ComboBoxItem)?.Tag?.ToString() == CustomRange;
        if (!custom) return null;

        if (FromDate.SelectedDate is null && ToDate.SelectedDate is null)
            return "Custom range: pick a From and a To date, or choose a named range.";

        if (FromDate.SelectedDate is { } f && ToDate.SelectedDate is { } t && t < f)
            return "Custom range: \"To\" is before \"From\".";

        return null;
    }

    /// Range and buyer applied; search still to come. Held so a keystroke costs no round trip.
    private List<VInvoice> _ranged = [];

    private static Line Line(double x1, double y1, double x2, double y2, Brush brush, double thickness) =>
        new()
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke = brush, StrokeThickness = thickness,
            SnapsToDevicePixels = true,
        };

    /// <summary>
    /// One unit for the WHOLE axis, taken from its top tick.
    ///
    /// The unit used to be chosen per label, which is right for a figure standing on its own and
    /// wrong for a column of them: a peak of 12,470,000 printed "1.25 Cr" while the tick below it
    /// printed "93.56 L", so a reader had to convert between two counting systems to see that one
    /// was three quarters of the other. Five ticks, three units, on a chart whose whole job is to
    /// let the eye compare them.
    ///
    /// K/M/B rather than crore/lakh, because that is what every other figure in this app already
    /// uses -- the peak caption above this very chart, its own hover, and the invoice table beside
    /// it all read "12.47 M". An axis is the wrong place to introduce a second vocabulary.
    /// </summary>
    private static Func<decimal, string> AxisScale(decimal peak)
    {
        (decimal unit, string suffix) = peak switch
        {
            >= 1_000_000_000m => (1_000_000_000m, " B"),
            >= 1_000_000m => (1_000_000m, " M"),
            >= 1_000m => (1_000m, " K"),
            _ => (1m, ""),
        };

        return v => v == 0m ? "0"
                            : (v / unit).ToString("0.##", CultureInfo.InvariantCulture) + suffix;
    }

    private void DrillSearch_Changed(object sender, TextChangedEventArgs e) => _ = ApplyDashboardSearchAsync();

    /// <summary>
    /// Applies the search and re-scopes everything derived from it — the four Sales tiles, the
    /// trend, the breakdown and the table. One filtered set feeds all four, so they cannot
    /// disagree about which invoices they are describing.
    ///
    /// The tiles are summed here rather than read from dashboard_summary. That is not a new rule:
    /// the RPC and this sum were verified equal across four ranges on count, amount, carats and
    /// blended rate, and the breakdowns have always grouped these same server-computed values.
    /// What it buys is a buyer filter that reaches the tiles instead of stopping at the charts.
    /// </summary>
    private async Task ApplyDashboardSearchAsync()
    {
        if (DrillGrid is null) return;

        string term = DrillSearch?.Text.Trim() ?? "";
        var shown = term.Length == 0
            ? _ranged
            : _ranged.Where(i =>
                (i.InvoiceNo ?? "").Contains(term, StringComparison.OrdinalIgnoreCase)
                || (i.BuyerName ?? "").Contains(term, StringComparison.OrdinalIgnoreCase)
                || InvoiceStateConverter.State(i).Contains(term, StringComparison.OrdinalIgnoreCase)
                || i.Status.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();

        _drill = shown;

        // The X was in the markup from the start and never appeared: every other search toggles it
        // here, and this one was missed. Collapsed while the box is empty, so it does not sit there
        // offering to clear nothing.
        if (DrillSearchClear is not null)
            DrillSearchClear.Visibility = string.IsNullOrEmpty(DrillSearch?.Text)
                ? Visibility.Collapsed : Visibility.Visible;

        decimal amount = shown.Sum(i => Sale(i).Amount);
        decimal carats = shown.Sum(i => Sale(i).Carats);

        KpiSales.Text = Money.Short(amount);
        KpiCarats.Text = carats.ToString("N2");
        KpiRate.Text = Money.Short(carats == 0 ? 0 : amount / carats);
        KpiBroker.Text = Money.Short(shown.Sum(i => Sale(i).Broker));
        KpiCount.Text = shown.Count.ToString();

        // Wrapped so the AMOUNT column can show what each invoice contributes under the current
        // filters — the same figure the tile above sums — rather than the invoice's own total.
        DrillGrid.ItemsSource = shown
            .Select(i => new DrillRow { Invoice = i, ScopedAmount = Sale(i).Amount })
            .ToList();
        if (DrillCount is not null)
            DrillCount.Text = $"{shown.Count:N0} invoice{(shown.Count == 1 ? "" : "s")}";

        DrawTrend(shown);

        // Grade now reaches sales too, by way of the lines. The note explains what the sales
        // figures mean while it is set: one grade's share of the invoices it appears on, not the
        // whole of those invoices.
        SalesScopeNote.Visibility = FilterGrade.SelectedItem is Grade
            ? Visibility.Visible : Visibility.Collapsed;

        await LoadBreakdownAsync();
    }

    /// <summary>
    /// Client-side filter over the drill-down list. Presentation only — the KPI figures above
    /// deliberately do not change, because they describe the filtered period, not this text box.
    /// </summary>

    /// <summary>Quick actions: select a tab that already exists. No new command.</summary>
    private void DashGo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string header }) return;

        foreach (var item in Tabs.Items.OfType<TabItem>())
        {
            if (item.Header as string == header) { item.IsSelected = true; return; }
        }
    }

    /// <summary>
    /// KPI tiles per row. Four across only while each still has room for a full figure; below that
    /// the tiles get wider, not narrower, because a clipped amount is worse than a taller card.
    /// </summary>
    private void KpiRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Primitives.UniformGrid row) return;

        row.Columns = e.NewSize.Width switch
        {
            < 620 => 1,
            < 940 => 2,
            // Rows of four keep four, exactly as before; only a row that actually holds a fifth
            // tile widens, so adding W7 to the sales row cannot reflow any other row.
            _ => row.Children.Count > 4 ? 5 : 4,
        };
    }

    /// <summary>
    /// Below this width the chart column and the drill-down cannot both hold their content, and a
    /// fixed two-column grid clips rather than reflows. The drill-down drops underneath instead.
    /// </summary>
    private void DashSplit_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DashDrillCard is null) return;

        bool narrow = e.NewSize.Width < 1080;

        System.Windows.Controls.Grid.SetColumn(DashDrillCard, narrow ? 0 : 2);
        System.Windows.Controls.Grid.SetRow(DashDrillCard, narrow ? 2 : 0);
        System.Windows.Controls.Grid.SetColumnSpan(DashDrillCard, narrow ? 3 : 1);
        System.Windows.Controls.Grid.SetColumnSpan(DashChartPanel, narrow ? 3 : 1);

        DashGapCol.Width = new GridLength(narrow ? 0 : 18);
        DashDrillCol.Width = narrow ? new GridLength(0) : new GridLength(470);
        DashStackGap.Height = new GridLength(narrow ? 12 : 0);
        DashStackRow.Height = new GridLength(narrow ? 300 : 0);
        DashDrillCard.Height = narrow ? 300 : double.NaN;

        // A fixed height, not a minimum: the section sits inside the page ScrollViewer and so is
        // measured against infinite height. Left unbounded the invoice table renders all its rows
        // and never shows a scrollbar of its own — it just makes the page longer.
        double wanted = narrow ? 772 : 460;
        if (Math.Abs(DashSplit.Height - wanted) > 0.5) DashSplit.Height = wanted;
    }

    private void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        // Back to how the page opens, not to All time. Clear used to jump to All time while the
        // page opens on This month, so pressing it changed the range to something the user had
        // never chosen — "clear" that widens the scope is not clearing, it is a different filter.
        RangePicker.SelectedIndex = DefaultRangeIndex;
        _syncingRange = true;
        FromDate.SelectedDate = ToDate.SelectedDate = null;
        FromDate.BlackoutDates.Clear(); ToDate.BlackoutDates.Clear();
        _syncingRange = false;
        FilterBuyer.SelectedItem = AllBuyersRow;   // the row that means "no buyer filter", not blank
        FilterGrade.SelectedItem = null;
        DrillSearch.Clear();
        LoadDashboard_Click(sender, e);
    }

    /// The click handler stays void for XAML; the work moves into an awaitable method so
    /// AutoApply can wait for a load to finish instead of firing the next one over it.
    ///
    /// Refresh and re-entering the tab drop the cached stock position: those are the moments an
    /// intake or a posted invoice could have moved it. A filter change is not.
    private async void LoadDashboard_Click(object sender, RoutedEventArgs e)
    {
        _dashStock = null;
        _dashInvoices = null;
        await LoadDashboardAsync();
    }

    private async Task LoadDashboardAsync()
    {
        // A message belongs to the load that raised it. "Nothing in this period" was surviving the
        // reload that filled the page, so it sat there in red under a screen full of data.
        Status.Text = "";

        if (FilterProblem() is { } problem) { Say(problem); return; }

        var (from, to) = Period();

        DashboardSummary summary;
        try { summary = await Repo.DashboardAsync(from, to); }
        catch (Exception ex) { Say(ex.Message); return; }

        KpiSales.Text = Money.Short(summary.SalesAmount);
        KpiCarats.Text = summary.CaratsSold.ToString("N2");
        KpiRate.Text = Money.Short(summary.BlendedRate);
        KpiOutstanding.Text = Money.Short(summary.OutstandingTotal);
        KpiInventory.Text = Money.Short(summary.StockValue);
        KpiInventoryCt.Text = $"{summary.StockCarats:N2} ct";
        KpiCount.Text = summary.InvoiceCount.ToString();

        // W7 · margin. Cost is stamped onto each line when the invoice is posted (0018), so only
        // invoices posted through this app carry one -- migrated MIG- rows write no stock movements
        // and never can. The caption names the coverage rather than letting a figure drawn from a
        // handful of invoices read as the whole book, and a margin of nothing stays a dash.
        try
        {
            var margin = await Repo.MarginAsync(from, to);
            if (margin.InvoicesCosted == 0)
            {
                KpiMargin.Text = "—";
                KpiMarginBasis.Text = (margin.InvoicesTotal, margin.InvoicesUncostable) switch
                {
                    (0, > 0) => $"Cost not available · {margin.InvoicesUncostable:N0} migrated invoice(s)",
                    (0, _) => "no posted invoices in this range",
                    _ => $"Cost not available · {margin.InvoicesTotal:N0} invoice(s) carry no purchase cost",
                };
            }
            else
            {
                KpiMargin.Text = Money.Short(margin.MarginTotal);
                // Counted against invoices that COULD be costed, not the whole book: migrated
                // invoices write no stock movements, so including them read "3 of 1,438" and made
                // a working figure look broken.
                KpiMarginBasis.Text =
                    $"{margin.MarginPct:0.0}% · cost on {margin.InvoicesCosted:N0} of {margin.InvoicesTotal:N0}"
                    + (margin.InvoicesUncostable > 0 ? $" · {margin.InvoicesUncostable:N0} migrated" : "");
            }
        }
        catch (Exception ex)
        {
            // A margin the app cannot stand behind is worse than none, so nothing is guessed here.
            KpiMargin.Text = "—";
            KpiMarginBasis.Text = "Cost not available";
            Say(ex.Message);
        }

        // W1's vs-prior: the same number of days, immediately before this window.
        //
        // Nothing sold in this period means there is no change to express as a percentage. It used
        // to read "-100.0% vs prior 7,52,00,479", which is arithmetically right and reads as a
        // collapse in trading — against a prior window the user never chose and cannot see. A range
        // that simply lands outside the data is the commonest way to reach it. Say what is true.
        int days = to.DayNumber - from.DayNumber + 1;
        if (summary.SalesAmount == 0)
        {
            KpiSalesDelta.Text = "No sales in the selected period";
        }
        else
        {
            try
            {
                var prior = await Repo.DashboardAsync(from.AddDays(-days), from.AddDays(-1));
                KpiSalesDelta.Text = prior.SalesAmount == 0
                    ? "no prior period"
                    : $"{(summary.SalesAmount - prior.SalesAmount) / prior.SalesAmount * 100m:+0.0;-0.0}% vs prior {prior.SalesAmount:N0}";
            }
            catch (Exception) { KpiSalesDelta.Text = "no prior period"; }
        }

        // Range and buyer applied. Search is applied after this, in ApplyDashboardSearchAsync, so
        // typing re-scopes the page without another read.
        _ranged = await FilteredInvoicesAsync();
        await ApplyDashboardSearchAsync();

        DashSyncChip.Text = $"Updated {DateTime.Now:HH:mm}";
        DashCatalogue.Text = $"{Catalogue.Grades.Count} grades · {_invoice.Buyers.Count} buyers";

        await LoadAlertsAsync(summary);
        await LoadBreakdownAsync();
    }

    /// W15 · the alerts strip. Hidden entirely when there is nothing wrong.
    /// <summary>
    /// The stock position behind the alert strip. Cached because it does NOT depend on the date
    /// range — the Inventory row says so itself: "Position as it stands now, not for the range
    /// above". Re-reading it on every filter change was a wasted round trip, and worse, it went
    /// through Read(), which raises the full-page busy veil: changing a buyer or nudging a date
    /// blanked the whole dashboard behind a spinner to fetch figures that could not have changed.
    ///
    /// Refresh clears it, so an intake or a posted invoice still shows up.
    /// </summary>
    private List<VStockPosition>? _dashStock;

    private async Task LoadAlertsAsync(DashboardSummary summary)
    {
        _dashStock ??= await Read(Repo.StockAsync) ?? [];
        var stock = _dashStock;
        int negative = stock.Count(s => s.BalanceCt < 0);

        if (summary.OverdueCount == 0 && negative == 0)
        {
            AlertStrip.Visibility = Visibility.Collapsed;
            return;
        }

        var parts = new List<string>();
        // Across every posted invoice, not the selected range — dashboard_summary returns the same
        // figure whatever p_from and p_to are. Sitting under a filter bar without saying so, it
        // reads as though the filters produced it.
        if (summary.OverdueCount > 0)
            parts.Add($"{summary.OverdueCount} overdue invoice(s) worth {summary.OverdueTotal:N2} "
                      + "across all posted invoices (not just this range)");
        if (negative > 0) parts.Add($"{negative} grade/size showing NEGATIVE stock");

        AlertText.Text = string.Join("   ·   ", parts);
        AlertStrip.Visibility = Visibility.Visible;
    }

    private void Breakdown_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (BarList is null) return;                       // fires during XAML load
        _ = LoadBreakdownAsync();
    }

    /// One list renders every breakdown. Each is a LINQ grouping over figures the database computed.
    private async Task LoadBreakdownAsync()
    {
        string which = (BreakdownPicker.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "period";
        string bucket = (PeriodBucket.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "day";
        // Collapsed, not Hidden. Hidden kept the control's 98px of layout, so every breakdown that
        // is not "by period" drew a gap in the header where a dropdown had been -- which reads as
        // something that failed to load rather than as something that does not apply. Day, week and
        // month describe a time axis; "Sales by buyer" has none, so the control goes away entirely
        // and takes its caption with it.
        PeriodBucketGroup.Visibility = which == "period" ? Visibility.Visible : Visibility.Collapsed;

        var (bars, money) = await BuildBarsAsync(which, bucket);

        // Bar widths are computed here, not bound through a converter — one less moving part.
        decimal max = bars.Count == 0 ? 0 : bars.Max(b => Math.Abs(b.Value));

        // The share each bar takes of its track, as star weights. Same proportion as before —
        // |value| / max — expressed so the layout scales it instead of a hardcoded 420px.
        BarList.ItemsSource = bars.Select(b =>
        {
            double share = max == 0 ? 0 : (double)(Math.Abs(b.Value) / max);
            return new
            {
                b.Label,
                b.Secondary,
                ValueText = money ? Money.Short(b.Value) : $"{b.Value:N2} ct",
                DeltaText = "",
                BarStar = new GridLength(share, GridUnitType.Star),
                RestStar = new GridLength(1 - share, GridUnitType.Star),
            };
        }).ToList();

        // Withdrawn as soon as it stops being true: switching breakdowns is the common way to go
        // from an empty one to a full one, and the advice must not linger past that.
        if (bars.Count == 0) Say(EmptyReason());
        else if (Status.Text.StartsWith("No sales", StringComparison.Ordinal)
                 || Status.Text.StartsWith("No posted", StringComparison.Ordinal)) Status.Text = "";
    }

    /// <summary>
    /// The bars for one breakdown, and whether their values are money or carats. Split out of
    /// LoadBreakdownAsync so that method is about rendering and this one about choosing the data.
    /// </summary>
    private async Task<(List<(string Label, decimal Value, string? Secondary)> Bars, bool Money)>
        BuildBarsAsync(string which, string bucket) => which switch
    {
        "salesperson" => (Group(_drill, i => i.Salesperson ?? "unattributed", i => Sale(i).Amount), true),
        "buyer" => (Group(_drill, i => i.BuyerName, i => Sale(i).Amount), true),
        "broker-cost" => (Group(_drill, i => i.BrokerName ?? "no broker", i => Sale(i).Broker), true),

        "period" => (Group(_drill, i => Bucket(i.InvoiceDate, bucket), i => Sale(i).Amount)
                         .OrderBy(b => b.Label).ToList(), true),

        "ageing" => (Group(await Read(Repo.ReceivablesAsync, veil: false) ?? [], r => r.AgeBucket, r => r.Outstanding), true),

        "inventory" => (InventoryByGrade(await FilteredStockAsync()), true),
        "inventory-aging" => (Group(await FilteredStockAsync(), s => AgeBand(s.AgeDays), s => s.BalanceCt), false),

        _ => (new List<(string Label, decimal Value, string? Secondary)>(), true),
    };

    /// <summary>
    /// W11's bars: inventory value per grade, with FL and NO II drawn as one "II" bar (Color is its own, 0063) whose
    /// second line names each member's own value. Display only -- the stock rows are untouched.
    /// </summary>
    public static List<(string Label, decimal Value, string? Secondary)> InventoryByGrade(IEnumerable<VStockPosition> stock)
    {
        static string Name(string code) => code switch { "NO II" => "II", "COL" => "Color", _ => code };
        var rows = stock.ToList();
        bool group = rows.Select(r => r.GradeCode).Distinct().Count(ReportRomanTwo.Contains) > 1;
        return rows.GroupBy(r => group && ReportRomanTwo.Contains(r.GradeCode) ? "II" : r.GradeCode)
                   .Select(g => (g.Key, g.Sum(r => r.StockValue),
                                 (string?)(g.Key == "II" && group
                                     ? string.Join(" · ", ReportRomanTwo.Where(m => g.Any(r => r.GradeCode == m))
                                           .Select(m => $"{Name(m)} {Money.Short(g.Where(r => r.GradeCode == m).Sum(r => r.StockValue))}"))
                                     : $"{g.Count()} row(s)")))
                   .OrderByDescending(b => Math.Abs(b.Item2))
                   .ToList();
    }

    /// Stock narrowed to the grade on the filter bar, if one is chosen.
    private async Task<List<VStockPosition>> FilteredStockAsync()
    {
        // The same cached position the alert strip uses, for the same reason: the breakdown's
        // grade filter is applied below, in memory.
        var stock = _dashStock ??= await Read(Repo.StockAsync, veil: false) ?? [];
        return FilterGrade.SelectedItem is Grade grade
            ? stock.Where(s => s.GradeCode == grade.Code).ToList()
            : stock;
    }

    private static List<(string Label, decimal Value, string? Secondary)> Group<T>(
        IEnumerable<T> rows, Func<T, string> label, Func<T, decimal> value)
        => rows.GroupBy(label)
               .Select(g => (g.Key, g.Sum(value), (string?)$"{g.Count()} row(s)"))
               .OrderByDescending(b => Math.Abs(b.Item2))
               .ToList();

    private static string Bucket(DateOnly date, string bucket) => bucket switch
    {
        "month" => date.ToString("yyyy-MM"),
        "week" => date.AddDays(-(int)date.DayOfWeek).ToString("yyyy-MM-dd"),
        _ => date.ToString("yyyy-MM-dd"),
    };

    private static string AgeBand(int? days) => days switch
    {
        null => "unknown",
        < 31 => "0-30 days",
        < 91 => "31-90 days",
        < 181 => "91-180 days",
        _ => "over 180 days",
    };

    // ── Audit, users, settings ──────────────────────────────────────────────

    /// Everything the audit screen shows comes from this one list. Repo.AuditAsync is unchanged.
    private List<AuditRow> _audit = [];

    private async void LoadAudit_Click(object sender, RoutedEventArgs e)
    {
        // Scoped in the database when an entity is chosen. Filtering the newest 500 in memory meant
        // one bulk import — a thousand receipt deletes — hid every other table completely.
        string? scope = FilterChoice(AuditEntity) is { Length: > 0 } picked ? picked : null;

        var rows = await Read(() => Repo.AuditAsync(scope));
        if (rows is null) return;

        // Names before rows, so WHO resolves on the first render rather than after a redraw.
        // The same Repo.UsersAsync the Users page reads — one source for who exists, so the two
        // screens cannot name the same person differently. Quiet: it is a lookup for a column,
        // not the load itself, and it must not fail the page if profiles is unreadable — the
        // trail still stands with UUIDs in it, which is better than no trail.
        if (await Read(Repo.UsersAsync, veil: false) is { } people)
            AuditRow.Names = people
                .GroupBy(p => p.Id)
                .ToDictionary(g => g.Key, g => g.First().FullName ?? "");

        // AuditRow.From keeps the same mapping the flattened columns used — AuditedTable, not
        // TableName, because TableName is BaseModel's own and reads "audit_log" on every row.
        _audit = rows.Select(AuditRow.From).ToList();

        AuditChip.Text = $"{_audit.Count:N0} entries";

        // Repo.AuditAsync takes the newest AuditLimit rows and stops. A full page looked exactly
        // like a complete history, so "it is not in the audit trail" was being read as "it never
        // happened" when the entry had simply scrolled off. Say when the window is full.
        bool capped = _audit.Count >= Repo.AuditLimit;
        string window = capped ? $" · newest {Repo.AuditLimit:N0} only, older entries not loaded" : "";
        AuditSpan.Text = _audit.Count == 0
            ? "Nothing recorded yet"
            : $"{_audit[^1].ChangedAt:dd MMM yyyy} to {_audit[0].ChangedAt:dd MMM yyyy} · "
              + $"{_audit.Select(a => a.Entity).Distinct().Count()} entities"
              + window;

        // Every audited table, not just the ones on this page. Offering only what came back made
        // the filter useless exactly when it was needed most: after a bulk operation the list read
        // "receipt" and nothing else, so there was no way to ask about stock or invoices. The union
        // keeps it self-healing if a table starts appearing that the constant does not know about.
        object? keep = AuditEntity.SelectedItem;
        AuditEntity.ItemsSource = new[] { "All entities" }
            .Concat(Repo.AuditedTables.Concat(_audit.Select(a => a.Entity))
                        .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
            .ToList();
        AuditEntity.SelectedItem = keep is string s && AuditEntity.Items.Contains(s) ? s : "All entities";

        ApplyAuditFilter();
    }

    private void AuditFilter_Changed(object sender, RoutedEventArgs e)
    {
        // Action and search narrow what is already here; entity has to go back to the database,
        // because the rows for that table may never have been in this page at all.
        if (ReferenceEquals(sender, AuditEntity)) LoadAudit_Click(sender, e);
        else ApplyAuditFilter();
    }

    private void ClearAuditSearch_Click(object sender, RoutedEventArgs e)
    {
        AuditSearch.Clear();
        AuditSearch.Focus();
    }

    private void ClearAuditFilters_Click(object sender, RoutedEventArgs e)
    {
        AuditAction.SelectedIndex = 0;
        if (AuditEntity.Items.Count > 0) AuditEntity.SelectedIndex = 0;
        AuditSearch.Clear();
        ApplyAuditFilter();
    }

    /// <summary>
    /// Narrows what is displayed. No query runs here — the same rows are already in memory, which
    /// is why the counts above the table describe exactly what is under it.
    /// </summary>
    private void ApplyAuditFilter()
    {
        if (AuditGrid is null) return;

        string action = (AuditAction.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        string entity = FilterChoice(AuditEntity);
        string term = AuditSearch?.Text.Trim().ToLowerInvariant() ?? "";

        var shown = _audit
            .Where(a => action.Length == 0 || a.Action == action)
            .Where(a => entity.Length == 0 || a.Entity == entity)
            .Where(a => term.Length == 0 || a.Search.Contains(term, StringComparison.Ordinal))
            .ToList();

        if (AuditSearchClear is not null)
            AuditSearchClear.Visibility = string.IsNullOrEmpty(AuditSearch?.Text)
                ? Visibility.Collapsed : Visibility.Visible;

        AuditGrid.ItemsSource = shown;
        AuditTimeline.ItemsSource = shown.Take(12).ToList();

        // The trail is loaded newest-first and stops at AuditLimit. When that window is full these
        // tiles are counting a page, not a history — and "Inserts 0" then reads as "nothing was
        // ever inserted" when in truth a thousand inserts sit just past the cut. The span line
        // above already says the window is full, but it is above the cards and skipped past. Same
        // failure as the import dialog's carats: a number that is true of one scope, read as the
        // answer for another. So every caption names its own scope.
        bool capped = _audit.Count >= Repo.AuditLimit;

        AuditKpiTotal.Text = shown.Count.ToString("N0");
        AuditKpiTotalNote.Text = (shown.Count == _audit.Count, capped) switch
        {
            (true, true) => $"Newest {Repo.AuditLimit:N0} · older not loaded",
            (true, false) => "All loaded entries",
            (false, true) => $"of {_audit.Count:N0} newest · older not loaded",
            (false, false) => $"of {_audit.Count:N0} loaded",
        };

        AuditKpiInsert.Text = shown.Count(a => a.Action == "INSERT").ToString("N0");
        AuditKpiUpdate.Text = shown.Count(a => a.Action == "UPDATE").ToString("N0");
        AuditKpiDelete.Text = shown.Count(a => a.Action == "DELETE").ToString("N0");

        string scopeNote = $" · in these {Repo.AuditLimit:N0} only";
        AuditKpiInsertNote.Text = "Rows created" + (capped ? scopeNote : "");
        AuditKpiUpdateNote.Text = "Rows amended" + (capped ? scopeNote : "");
        AuditKpiDeleteNote.Text = "Rows removed" + (capped ? scopeNote : "");

        AuditCount.Text = shown.Count == 0
            ? NoFilterMatch
            : $"{Plural(shown.Count, "entry", "entries")} · select a row to see the fields";
    }

    /// <summary>
    /// Opens the detail drawer on the selected entry. Nothing is fetched — the row already carries
    /// its fields — so this is only a question of what is on screen.
    /// </summary>
    private void AuditRow_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (AuditDetailCard is null) return;

        bool open = AuditGrid.SelectedItem is AuditRow;
        AuditDetailCard.DataContext = AuditGrid.SelectedItem;
        AuditDetailCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        AuditDetailCol.Width = new GridLength(open ? DrawerWidth : 0);
        AuditDetailGap.Width = new GridLength(open ? 16 : 0);

        // The table gives up the room, not the timeline, while there is space for both.
        AuditSplit_SizeChanged(AuditSplit, null!);
    }

    private const double DrawerWidth = 340;

    private void CloseAuditDetail_Click(object sender, RoutedEventArgs e) => AuditGrid.UnselectAll();

    /// <summary>
    /// Three panels want the width and only two can have it. The timeline goes first — it is the
    /// newest rows of the same list, so nothing is lost that the table is not already showing. The
    /// drawer stays, because it is the only place the selected entry's fields appear.
    /// </summary>
    private void AuditSplit_SizeChanged(object sender, SizeChangedEventArgs? e)
    {
        if (AuditTimelineCard is null) return;

        double width = e?.NewSize.Width ?? AuditSplit.ActualWidth;
        if (width <= 0) return;

        // Judged on what the table would be left with, not on the window size. The table is the
        // point of the screen; keeping the timeline while it drops to 600px only bought a second
        // copy of the newest rows at the cost of the columns being cut off.
        bool open = AuditDetailCard?.Visibility == Visibility.Visible;
        double forTable = width - (open ? DrawerWidth + 16 : 0) - (300 + 16);
        bool room = forTable >= 700;

        AuditTimelineCard.Visibility = room ? Visibility.Visible : Visibility.Collapsed;
        AuditTimelineCol.Width = new GridLength(room ? 300 : 0);
        AuditGapCol.Width = new GridLength(room ? 16 : 0);
    }

    /// Everything the Users screen shows comes from this one list. Repo.UsersAsync is unchanged.
    private List<Profile> _users = [];

    private async void LoadUsers_Click(object sender, RoutedEventArgs e)
    {
        var rows = await Read(Repo.UsersAsync);
        if (rows is null) return;

        _users = rows;
        UserChip.Text = $"{_users.Count:N0} account{(_users.Count == 1 ? "" : "s")}";
        UserSubtitle.Text = $"{_users.Count(u => u.Active):N0} active · "
                            + $"{_users.Select(u => u.Role).Distinct().Count()} role(s) · managed in Supabase";

        // The role list can only offer roles that actually came back.
        object? keep = UserRole.SelectedItem;
        UserRole.ItemsSource = new[] { "All roles" }
            .Concat(_users.Select(u => u.Role).Distinct().OrderBy(r => r, StringComparer.Ordinal))
            .ToList();
        UserRole.SelectedItem = keep is string s && UserRole.Items.Contains(s) ? s : "All roles";

        ApplyUserFilter();

        // Creating an account needs the service_role key, which must never ship in a desktop binary.
        Say("Read-only — accounts are created and deactivated in the Supabase dashboard",
            ok: true, popup: false);
    }

    private void UserFilter_Changed(object sender, RoutedEventArgs e) => ApplyUserFilter();

    private void ClearUserSearch_Click(object sender, RoutedEventArgs e)
    {
        UserSearch.Clear();
        UserSearch.Focus();
    }

    private void ClearUserFilters_Click(object sender, RoutedEventArgs e)
    {
        if (UserRole.Items.Count > 0) UserRole.SelectedIndex = 0;
        UserStatus.SelectedIndex = 0;
        UserSearch.Clear();
        ApplyUserFilter();
    }

    /// <summary>
    /// Narrows what is displayed. No query runs here — the same accounts are already in memory,
    /// which is why the counts above the list always describe the list under it.
    /// </summary>
    private void ApplyUserFilter()
    {
        if (UserGrid is null) return;

        string role = FilterChoice(UserRole);
        string status = (UserStatus.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        string term = UserSearch?.Text.Trim() ?? "";

        var shown = _users
            .Where(u => role.Length == 0 || u.Role == role)
            .Where(u => status.Length == 0 || (status == "ACTIVE" ? u.Active : !u.Active))
            .Where(u => term.Length == 0
                        || (u.FullName ?? "").Contains(term, StringComparison.OrdinalIgnoreCase)
                        || u.Role.Contains(term, StringComparison.OrdinalIgnoreCase)
                        || u.Id.ToString().Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (UserSearchClear is not null)
            UserSearchClear.Visibility = string.IsNullOrEmpty(UserSearch?.Text)
                ? Visibility.Collapsed : Visibility.Visible;

        UserGrid.ItemsSource = shown;

        UserKpiTotal.Text = shown.Count.ToString("N0");
        UserKpiTotalNote.Text = shown.Count == _users.Count
            ? "All loaded accounts"
            : $"of {_users.Count:N0} loaded";
        UserKpiActive.Text = shown.Count(u => u.Active).ToString("N0");
        // Case-insensitive, matching Db.IsOwner: profile.role has no CHECK constraint, so "Owner"
        // and "owner" both occur and an exact compare counted a real owner as staff.
        UserKpiOwners.Text = shown.Count(IsOwnerRole).ToString("N0");

        // Staff is every account that is not an owner, whatever it is called. Counting only a role
        // literally named "staff" would silently omit managers and salespeople.
        UserKpiStaff.Text = shown.Count(u => !IsOwnerRole(u)).ToString("N0");

        static bool IsOwnerRole(Profile u) =>
            string.Equals(u.Role?.Trim(), "owner", StringComparison.OrdinalIgnoreCase);

        UserCount.Text = shown.Count == 0
            ? "No accounts match these filters"
            : Plural(shown.Count, "account");
    }

    /// The id is what gets pasted into Supabase when creating the matching profile row.
    // ── User administration ────────────────────────────────────────────────
    //
    // Every one of these needs the service_role key, which is deliberately not in this app. They
    // call the admin-users Edge Function with the signed-in user's own token; the function decides
    // whether that user may do it. Disabling the buttons for non-owners (ApplyRolePermissions)
    // stops an honest mistake — it is not the boundary, because anyone can POST to that URL.

    private static readonly string[] UserRoles = ["sales", "manager", "owner"];

    /// Shared by both dialogs: the rules the Edge Function will apply anyway, applied here first so
    /// a typo is answered instantly rather than after a round trip.
    private static string? CheckRole(string role) =>
        UserRoles.Contains(role.Trim().ToLowerInvariant())
            ? null : $"Role must be one of {string.Join(", ", UserRoles)}.";

    // Spaces at either end do not count -- ten spaces is not a password. The server applies the same rule.
    private static string? CheckPassword(string password) =>
        password.Trim().Length >= 10 ? null : "Password must be at least 10 characters, not counting spaces at either end.";

    private async void NewUser_Click(object sender, RoutedEventArgs e)
    {
        var values = AppFormDialog.Show(this, "New user", "Create an account",
            "The password is temporary — give it to the person and have them change it.",
            [
                new FormFieldSpec("Email", MaxLength: 120),
                new FormFieldSpec("Full name", MaxLength: 120),
                new FormFieldSpec("Role", "sales", MaxLength: 12),
                new FormFieldSpec("Temporary password", MaxLength: 72),
            ],
            v =>
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(v[0], @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
                    return "That is not a valid email address.";
                if (v[1].Length < 2) return "Enter the person's full name.";
                return CheckRole(v[2]) ?? CheckPassword(v[3]);
            },
            "Create");

        if (values is null) return;

        using (Busy(NewUserButton, "Creating…"))
        {
            var result = await AdminUsers.CreateAsync(values[0], values[1],
                                                      values[2].Trim().ToLowerInvariant(), values[3]);
            if (!result.Ok) { Say(result.Message ?? "Could not create the account."); return; }
            Say($"{values[1]} can now sign in as {values[2].ToLowerInvariant()}", ok: true);
        }
        LoadUsers_Click(sender, e);
    }

    /// <summary>
    /// One dialog for role, status and password rather than three buttons per row: the row already
    /// carries two, and an owner changing someone's role usually knows the rest of what they want
    /// to change at the same time. Only what actually differs is sent.
    /// </summary>
    private async void ManageUser_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Profile user) return;

        var values = AppFormDialog.Show(this, "Manage user", user.FullName ?? "Account",
            "Leave the password blank to keep the current one.",
            [
                new FormFieldSpec("Role", user.Role, MaxLength: 12),
                new FormFieldSpec("Active (yes/no)", user.Active ? "yes" : "no", MaxLength: 3),
                new FormFieldSpec("New password", MaxLength: 72),
            ],
            v =>
            {
                string? problem = CheckRole(v[0]);
                if (problem is not null) return problem;
                if (v[1].ToLowerInvariant() is not ("yes" or "no")) return "Active must be yes or no.";
                return v[2].Length == 0 ? null : CheckPassword(v[2]);
            },
            "Apply");

        if (values is null) return;

        string role = values[0].Trim().ToLowerInvariant();
        bool active = values[1].Trim().ToLowerInvariant() == "yes";
        string password = values[2];

        var done = new List<string>();
        using (Busy(NewUserButton, "Applying…"))
        {
            // Role before status: deactivating first would be a wasted call if the role change is
            // then refused, and the refusals worth hitting (last owner, self) come from the role.
            if (role != user.Role)
            {
                var r = await AdminUsers.ChangeRoleAsync(user.Id, role);
                if (!r.Ok) { Say(r.Message ?? "Could not change the role."); return; }
                done.Add($"role {user.Role} → {role}");
            }
            if (active != user.Active)
            {
                var r = await AdminUsers.SetActiveAsync(user.Id, active);
                if (!r.Ok) { Say(r.Message ?? "Could not change the status."); return; }
                done.Add(active ? "reactivated" : "deactivated");
            }
            if (password.Length > 0)
            {
                var r = await AdminUsers.ResetPasswordAsync(user.Id, password);
                if (!r.Ok) { Say(r.Message ?? "Could not set the password."); return; }
                done.Add("password reset");
            }
        }

        // Supabase ends EVERY session of an account whose password changes, the one in this window
        // included -- so resetting your own says so, rather than signing you out later unexplained.
        bool ownPassword = password.Length > 0 && user.Id.ToString() == Db.Client.Auth.CurrentUser?.Id;
        Say(done.Count == 0
            ? "Nothing changed."
            : $"{user.FullName}: {string.Join(", ", done)}"
              + (ownPassword ? ". This was your own password: sign in again with it on every device, this one included." : ""),
            ok: done.Count > 0);

        if (done.Count > 0) LoadUsers_Click(sender, e);
    }

    /// <summary>
    /// Keeps exactly one empty row at the foot of the dispositions grid, so there is always
    /// somewhere to type. The handler already ignores rows with no weight, so a spare row costs
    /// nothing and never reaches the database.
    /// </summary>
    private void EnsureTrailingDisposition()
    {
        if (_dispositions.Count == 0 || _dispositions[^1].WeightCt > 0)
            _dispositions.Add(new DispositionRow());
    }

    // ── Stock report · the client's own sheet, on screen ────────────────────
    //
    // Reads v_stock_position through Repo.StockAsync(), the same call the Stock page makes.
    // Weight is balance_ct and Rate is avg_cost, both straight from the view. The only
    // arithmetic here is adding up figures Postgres already produced -- a column total and a
    // weight-weighted rate -- which is what the KPI tiles do as well. Nothing is recalculated.

    /// <summary>
    /// The sizes the printed sheet carries, and the notation it prints them in.
    ///
    /// The client writes fractions of a carat as "1/5" and "1/4"; the Size Master stores them as
    /// "0.2" and "0.25". Mapped here rather than in the database because it is a presentation
    /// choice belonging to one report -- adding them as size aliases would change what every
    /// other screen and both importers accept.
    /// </summary>
    /// Moved to <see cref="SizeNames"/>, which the pickers and the models can reach too. It was
    /// this report's private vocabulary, and that is exactly why the rest of the app said "0.2".
    private static Dictionary<string, string> ReportSizeLabels => SizeNames.Marks;

    /// <summary>
    /// The grade labels the printed sheet uses. Same reasoning as the sizes: the sheet writes
    /// "No. II Spotted" as "#", which is a mark on one report and not a grade code anyone can type
    /// into the app.
    /// </summary>
    /// Moved to <see cref="GradeNames"/>, which is where the pickers and the model can both reach
    /// it. Kept as a name here because the PDF label map and this report both read it.
    private static Dictionary<string, string> ReportGradeLabels => GradeNames.Marks;


    // The report's row order USED TO BE A LIST HERE, eighteen codes hardcoded in the order the
    // client's paper prints them, because the catalogue's sort_order was not that order -- it opened
    // NO 1, NO 1 BB, NO 2, NO 2 BB, NO II, and somebody reading the screen against the paper could
    // not find the same grade on the same line.
    //
    // set_grade_order.sql made sort_order the office's own order, on both databases, so the
    // catalogue IS the paper now and a second copy of it here could only drift from it -- as it
    // had: the list never learned PREMIUM, 1 MB, FL or MIX, so those four sat at the bottom of the
    // report while the Stock page had them at the top.
    //
    // Ordered by the catalogue instead. See DrawStockReport.

    /// Rejection movements, read once per Stock load and filtered on screen with the same
    /// predicate as the position rows, so the card and the list always describe the same set.
    private List<VStockMovement> _rejections = [];

    /// What the last stock import placed -- the workbook's own figure, so the screen can show it
    /// beside the current position instead of leaving the office to wonder why they differ.
    private List<VStockMovement> _importedStock = [];

    /// Every SALE movement. Summed on the Stock report to say what has been sold out of the
    /// buckets on screen; the ledger and v_reconciliation read the same rows.
    private List<VStockMovement> _sales = [];
    private List<VSalesLine>? _saleLines;

    /// Memo Stock per (grade, size), from the memos' own holds; null when it could not be read.
    private Dictionary<(long Grade, long Size), decimal>? _memoHeld;
    /// INTAKE and ADJUST movements for On paper stock; null when they could not be read.
    private List<VStockMovement>? _addedStock;

    /// <summary>
    /// The sieve columns the last imported stock sheet CARRIED, which is not the same thing as
    /// the sieves holding stock.
    ///
    /// The client's sheet prints a 1/4 column at 0.00 the whole way down. It is a column: the
    /// office counts it, the paper shows it, and a report that drops it does not match the paper.
    /// But no zero cell becomes a movement, so after an import there is nothing in the database
    /// to say the column was ever there -- which is why "tick what holds stock" hid it.
    ///
    /// So the importer records the columns it read, in app_config. No schema change, one key, and
    /// every desk opens the report on the same sheet the office is holding.
    ///
    /// Null until read. Empty means no sheet has been imported since this was added, and the
    /// report falls back to what holds stock.
    /// </summary>
    private List<string>? _reportSheetSizes;

    public const string StockSheetSizesKey = "stock_sheet_sizes";
    public const string StockSheetRatesKey = "stock_sheet_rates";

    /// <summary>
    /// The rates the last imported sheet printed, by grade and size.
    ///
    /// The report shows a bucket's AVERAGE COST, which is what the ledger can derive: value over
    /// weight. A bucket holding nothing has neither, so a column the client is out of came to the
    /// screen blank while the paper beside it printed 68,000 in every cell of that column.
    ///
    /// This is the paper's answer, kept for the one screen whose job is to reproduce the paper.
    /// It is never mistaken for cost: it is only consulted where there is no stock to have a cost.
    /// </summary>
    private Dictionary<(string Grade, string Size), decimal>? _reportSheetRates;

    /// <summary>
    /// What II held at the 0057 merge, split back into FL, NO II and COL -- written once by
    /// supabase/STORE_II_MERGE_BREAKDOWN.sql. A snapshot by necessity: since the merge every sale
    /// lands on II and nothing records which of the three it came from.
    /// </summary>
    public sealed record MergeBreakdown(DateOnly? At, Dictionary<(string Grade, string Size), decimal> Cells);
    public const string IiMergeBreakdownKey = "ii_merge_breakdown";
    private MergeBreakdown? _iiMergeBreakdown;

    /// <summary>"2026-10-13;FL,-6.5,17.27;NO II,-6.5,127.71;..." to its cells. Null when absent or empty.</summary>
    public static MergeBreakdown? ParseMergeBreakdown(string? saved)
    {
        var parts = (saved ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return null;
        DateOnly? at = DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", out var d) ? d : null;
        var cells = new Dictionary<(string, string), decimal>();
        foreach (var p in parts.Skip(at is null ? 0 : 1))
        {
            var f = p.Split(',');
            if (f.Length == 3 && decimal.TryParse(f[2], System.Globalization.NumberStyles.Number,
                                                  System.Globalization.CultureInfo.InvariantCulture, out var ct))
                cells[(f[0], f[1])] = ct;
        }
        return cells.Count == 0 ? null : new MergeBreakdown(at, cells);
    }

    /// <summary>
    /// The hover for II, worded exactly as the grouped row's was before 0057 (ReportGroupTip):
    /// "II combines FL, II, Color", each one's carats on its own line, and the total -- from the
    /// carats each held at the merge, which is the only split that still exists.
    /// </summary>
    private static string MergeBreakdownTip(MergeBreakdown merged, IReadOnlyCollection<string> sizes,
                                            string heading, string? note = null) =>
        ReportGroupTip(heading, ["FL", "NO II", "COL"],
                       g => merged.Cells.Where(c => c.Key.Grade == g && sizes.Contains(c.Key.Size)).Sum(c => c.Value))
        + (note is { Length: > 0 } ? Environment.NewLine + Environment.NewLine + note : "");
    private readonly List<CheckBox> _reportSizeBoxes = [];
    private List<VStockPosition> _reportRows = [];

    private static string SizeLabel(string code) => SizeNames.Short(code);

    /// <summary>
    /// The printed sheet read backwards: what is on the page, answering with the catalogue code.
    ///
    /// These are the inverse of the two maps above, and deliberately built from them rather than
    /// written out again. The Stock report tab and the PDF importer are looking at the same piece
    /// of paper — one drawing it, one reading it — so a label that changes in one place must change
    /// in the other, and two lists cannot be relied on to stay in step.
    ///
    /// A grade the sheet prints as its own code (OW, GH, LC 1) needs no entry in ReportGradeLabels
    /// and is picked up from the catalogue here.
    /// </summary>
    /// <summary>
    /// Takes the grades themselves rather than their codes, so the ALIASES count.
    ///
    /// Aliases are how the catalogue already absorbs the spellings a client's paperwork uses — the
    /// workbook importer has resolved through them since day one. Reading a PDF against codes alone
    /// meant a sheet printing "1 BB" or ",-2 MB" could only be accepted by renaming the grade, when
    /// the catalogue has a field for exactly this.
    /// </summary>
    public static Dictionary<string, string> PdfGradeLabelMap(IEnumerable<Grade> grades)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string code in grades.Select(g => g.Code))
        {
            map[PdfStockFile.Normalise(code)] = code;
            // The spaceless form too, so a sheet setting "NO 1 BB" as "1BB" and one setting it as
            // "1 BB" both land on the same grade. TryAdd, not assignment: if two catalogue entries
            // ever collapse to the same letters the first keeps the key rather than the last
            // silently winning.
            map.TryAdd(PdfStockFile.Normalise(code).Replace(" ", ""), code);
        }

        // After the codes, so a code is never displaced by another grade's alias.
        foreach (var g in grades)
            foreach (string alias in (g.Aliases ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                map.TryAdd(PdfStockFile.Normalise(alias), g.Code);
                map.TryAdd(PdfStockFile.Normalise(alias).Replace(" ", ""), g.Code);
            }

        // Last, so a printed label always wins: these are the marks this particular sheet uses.
        foreach (var (code, label) in ReportGradeLabels)
        {
            map[PdfStockFile.Normalise(label)] = code;
            map[PdfStockFile.Normalise(label).Replace(" ", "")] = code;
        }
        return map;
    }

    public static Dictionary<string, string> PdfSizeLabelMap(IEnumerable<string> codes)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string code in codes)
        {
            map[PdfStockFile.Normalise(code)] = code;
            // Keyed by sieve notation as well, which is how one sheet writes "6.5-" and "11+" for
            // the buckets another writes "-6.5" and "+11". Same rule the workbook importer uses.
            if (StockFileImport.SizeKey(code) is { } key) map.TryAdd(key, code);
        }
        foreach (var (code, label) in ReportSizeLabels) map[PdfStockFile.Normalise(label)] = code;
        return map;
    }

    // ── Stock report · read only and edit mode ──────────────────────────────
    //
    // Editing a cell does NOT write to the cell. v_stock_position.balance_ct is derived from the
    // movement ledger and there is nothing there to overwrite -- which is the point: the ledger is
    // append-only (BR-INV-1) and two desks can post at once without one clobbering the other.
    //
    // So a "manual change" is the difference between what the report shows and what the user says
    // it should be, recorded as one ADJUST movement through the same adjust_stock RPC the Intake
    // page uses. The balance then moves because the ledger moved, every other screen agrees
    // immediately, and who/when/why is captured by the audit trigger that already watches
    // stock_movement -- no second source of truth and nothing new to store.

    /// Manual ADJUST rows, so a corrected bucket can be marked and explained on hover.
    private List<StockMovement> _reportAdjustments = [];
    private Dictionary<Guid, string> _reportUserNames = new();

    /// Whether the report prints 0.00 in a bucket holding nothing. Off unless asked for.
    private bool ReportShowingZeros => ReportShowZeros?.IsChecked == true;

    /// <summary>
    /// One figure as the report prints it: blank for an untraded bucket, or 0.00 when the reader
    /// has asked to see zeros.
    ///
    /// Separated out so both states can be asserted without drawing a report.
    /// </summary>
    /// <param name="format">
    /// "N2" for carats, "N0" for a rate. The rate cells used to blank a zero unconditionally, so a
    /// bucket printing 0.00 ct sat beside an empty rate and the pair contradicted each other.
    /// </param>
    public static string ReportFigure(decimal value, bool showZeros, string format = "N2") =>
        value == 0m && !showZeros ? "" : value.ToString(format);

    private bool ReportEditing => ReportEditMode?.IsChecked == true;

    private void ReportEditMode_Click(object sender, RoutedEventArgs e)
    {
        // Belt and braces. The checkbox is hidden for anyone who may not adjust, but a hidden
        // control is still reachable by automation, and the RPC would refuse anyway.
        if (ReportEditing && !Db.IsManagerOrOwner)
        {
            ReportEditMode.IsChecked = false;
            Say("Only a manager or owner may adjust stock.");
            ApplyReportMode();
            return;
        }
        // The chip lives in ApplyReportMode. Redrawing alone made the cells editable while the
        // badge still read "Read only" -- the one thing a mode switch must never get wrong.
        ApplyReportMode();
        DrawStockReport();
    }

    /// <summary>
    /// Shows which mode the page is in, and hides the switch from anyone who cannot use it.
    /// </summary>
    private void ApplyReportMode()
    {
        if (ReportEditMode is null) return;

        ReportEditMode.Visibility = Db.IsManagerOrOwner ? Visibility.Visible : Visibility.Collapsed;
        if (!Db.IsManagerOrOwner) ReportEditMode.IsChecked = false;

        ReportModeText.Text = ReportEditing ? "Edit mode · click a weight to correct it" : "Read only";
        ReportModeChip.SetResourceReference(Border.BackgroundProperty,
            ReportEditing ? "WarningSoftBrush" : "Surface2Brush");
    }

    /// <summary>
    /// A cell the user clicked in edit mode. Asks what the weight should be and why, works out the
    /// difference, and records it. Nothing is written if the figure is unchanged.
    /// </summary>
    private async Task AdjustFromReportAsync(string gradeCode, string sizeCode, decimal current,
                                             decimal currentRate)
    {
        var grade = Catalogue.Grades.FirstOrDefault(g => g.Code == gradeCode);
        var size = Catalogue.AllSizes.FirstOrDefault(z => z.Code == sizeCode);
        if (grade is null || size is null) { Say("That grade or size is no longer in the catalogue."); return; }

        // The stock report still SHOWS retired sieves, because the stock under them is real and
        // hiding it would be preserving figures nobody can see. Editing one is a different act:
        // an adjustment is a new movement, and a retired size takes no new movements. Said in its
        // own words rather than "no longer in the catalogue" — the row is right there on screen,
        // and a message denying it exists reads as a bug.
        if (!size.Active)
        {
            Say($"{SizeLabel(sizeCode)} has been retired — its stock can be read but not adjusted.");
            return;
        }

        var values = AppFormDialog.Show(this, "Correct the stock",
            $"{grade.ShortName} × {SizeLabel(sizeCode)}",
            $"Currently {current:N4} ct at {(currentRate == 0m ? "no recorded rate" : currentRate.ToString("N0") + " a carat")}. "
            + "The difference is recorded as an adjustment on the ledger — the calculated balance "
            + "is never overwritten.",
            [
                new FormFieldSpec("Corrected weight ct", current.ToString("N4"), Numeric: true, MaxLength: 16),
                new FormFieldSpec("Rate per ct", currentRate == 0m ? "" : currentRate.ToString("0.##"),
                                  Numeric: true, MaxLength: 16),
                new FormFieldSpec("Reason", MaxLength: 120),
            ],
            v =>
            {
                if (!decimal.TryParse(v[0], out decimal target))
                    return "Enter the weight this bucket should hold.";
                if (Bounds.TooLarge(Math.Abs(target - current), WeightField) is { } tooHeavy)
                    return tooHeavy;

                decimal change = target - current;
                if (change == 0m)
                    // The rate is an average over the ledger's inward movements, not a figure
                    // stored anywhere, so there is no cell to type a new one into. Re-importing
                    // the sheet rewrites those movements, which is the honest way to restate it.
                    return "That is the weight already shown. A rate on its own cannot be corrected "
                         + "here — it is averaged from the ledger. Re-import the sheet to restate it.";

                // Only asked for when carats are being ADDED: a removal contributes nothing to the
                // average, so a rate on one would be recorded and never read.
                if (change > 0m)
                {
                    if (!decimal.TryParse(v[1], out decimal rate) || rate <= 0m)
                        return $"Enter the rate those {change:N4} ct are worth. Adding carats with no "
                             + "rate would drag this bucket's average cost towards zero.";
                    if (Bounds.TooLarge(rate, "Rate") is { } tooDear)
                        return tooDear;
                }

                // adjust_stock enforces this too; saying it here saves a round trip to be told.
                return string.IsNullOrWhiteSpace(v[2]) ? "A reason is required for every adjustment." : null;
            },
            "Record adjustment");

        if (values is null) return;

        decimal corrected = decimal.Parse(values[0]);
        decimal delta = corrected - current;
        decimal? price = delta > 0m && decimal.TryParse(values[1], out decimal p) ? p : null;

        // The reason carries both figures, so the ledger reads as a correction rather than a bare
        // number: the audit row keeps who and when, and this keeps what it was and what it became.
        string reason = $"Stock report correction: {current:N4} -> {corrected:N4} ct "
                      + $"({(delta < 0 ? "-" : "+")}{Math.Abs(delta):N4})"
                      + (price is { } r ? $" at {r:N0}/ct" : "") + $". {values[2].Trim()}";

        var result = await Read(() => Repo.AdjustAsync(grade.GradeId, size.SizeId, delta, reason,
                                                       pricePerCt: price));
        if (result is null) return;
        if (!result.Ok) { Say(result.Failure!); return; }

        Announce($"Adjusted {gradeCode} × {SizeLabel(sizeCode)} by {(delta < 0 ? "-" : "+")}{Math.Abs(delta):N4} ct",
                 result.Warning);

        // Reload from the database rather than patching the cell: the balance is derived, and the
        // only figure worth showing is the one the view now returns.
        await LoadStockReportAsync();
    }

    /// The most recent manual adjustment on a bucket, for the marker's tooltip.
    private string? ReportAdjustmentNote(long gradeId, long sizeId)
    {
        var last = _reportAdjustments
            .Where(m => m.GradeId == gradeId && m.SizeId == sizeId)
            .OrderByDescending(m => m.MovementId).FirstOrDefault();
        if (last is null) return null;

        string who = last.CreatedBy is { } id && _reportUserNames.TryGetValue(id, out string? name)
            ? name : "someone";
        int total = _reportAdjustments.Count(m => m.GradeId == gradeId && m.SizeId == sizeId);

        return $"Manually adjusted {(last.WeightCt < 0 ? "-" : "+")}{Math.Abs(last.WeightCt):N4} ct"
             + $"\n{who} · {last.MovementDate:dd MMM yyyy}"
             + $"\n{last.Reason}"
             + (total > 1 ? $"\n\n{total} manual adjustments on this bucket in total." : "");
    }

    private async void LoadStockReport_Click(object sender, RoutedEventArgs e) => await LoadStockReportAsync();

    private void ResetStockReport_Click(object sender, RoutedEventArgs e)
    {
        foreach (var box in _reportSizeBoxes)
            box.IsChecked = ReportSizeOnByDefault((string)box.Tag);
        ReportHideEmpty.IsChecked = false;
        // Back to the shipped default, which is ON -- the sheet this screen mirrors prints 0.00.
        ReportShowZeros.IsChecked = true;
        SyncReportAllSizes();
        _ = LoadStockReportAsync();
    }

    /// <summary>
    /// One read, then the whole sheet is drawn from it. Called on tab entry and on Refresh.
    /// </summary>
    private async Task LoadStockReportAsync()
    {
        var rows = await Read(Repo.StockAsync);
        if (rows is null) return;
        _reportRows = rows;

        // The SALE movements this sheet's own SALES figure is summed from.
        //
        // They used to be fetched only by LoadStock_Click, on the STOCK page, and _sales starts
        // empty -- so the report's SALES read "0.00 ct - Nothing sold from these buckets" until
        // somebody happened to open a different screen first, and TOTAL STOCK (on-hand plus sales)
        // silently came out short by the same amount. A figure this page prints is a figure this
        // page has to read.
        //
        // Not fatal if it fails: the sheet itself is drawn from `rows`, so the table and ON HAND
        // still stand. Only the two derived figures would be understated, and Read has already put
        // the failure in the status bar.
        if (await Read(Repo.SalesAsync) is { } sold) _sales = sold;
        // The Sales report's own rows (every posted sales line), so SALES reads as it does (Dec 2026).
        if (await Read(Repo.PostedSalesLinesAsync) is { } saleLines) _saleLines = saleLines;
        // The carats out on memo: they are out of On hand, and still part of Total stock.
        _memoHeld = await Read(async () =>
            MemoStore.HeldByMemos(await Repo.ReservationsAsync(), await MemoStore.LoadAsync()));
        _addedStock = await Read(Repo.AddedStockAsync);

        // The size tick-boxes are built once, from the catalogue, so a size added to the Size
        // Master appears here without this report knowing about it in advance.
        //
        // The columns the last imported sheet carried. Read once; an import sets them directly, so
        // the answer never depends on a config write having been permitted.
        if (_reportSheetSizes is null)
        {
            var config = await Read(Repo.ConfigAsync) ?? [];

            _reportSheetSizes = config.TryGetValue(StockSheetSizesKey, out string? saved)
                                && saved.Length > 0
                ? [.. saved.Split(',', StringSplitOptions.RemoveEmptyEntries)]
                : [];

            _reportSheetRates = ParseSheetRates(config.GetValueOrDefault(StockSheetRatesKey, ""));
            _iiMergeBreakdown = ParseMergeBreakdown(config.GetValueOrDefault(IiMergeBreakdownKey, ""));
        }

        // Built AFTER the read, not before, so a sieve that HOLDS STOCK is ticked whether or not
        // it is one of the two defaults. It used to open showing 1/5 and 1/4 and nothing else, so
        // a sheet importing 21.35 ct under -6.5 landed in a report that did not draw that column
        // -- carats on the screen's own figures, invisible, with a tick-box the reader had to
        // know to look for. A report that hides imported stock by default is not a report.
        // And again whenever the catalogue's sieves no longer match the boxes: built once, they kept
        // offering 14+, +18 and +23 after those sizes were deleted and Refresh had reloaded the rest.
        bool stale = !_reportSizeBoxes.Select(b => (string)b.Tag).ToHashSet()
                                      .SetEquals(Catalogue.AllSizes.Select(z => z.Code));
        if (_reportSizeBoxes.Count == 0 || stale)
        {
            _reportSizeBoxes.Clear();
            BuildReportSizeBoxes();
        }

        // Which buckets carry a manual correction, and who made it. Failing to read these must not
        // stop the report drawing -- the figures are the point, the markers are the annotation.
        _reportAdjustments = await Read(Repo.ManualAdjustmentsAsync) ?? [];
        if (_reportAdjustments.Count > 0 && _reportUserNames.Count == 0)
            _reportUserNames = (await Read(Repo.UsersAsync) ?? [])
                .ToDictionary(u => u.Id, u => u.FullName ?? "someone");

        ApplyReportMode();
        DrawStockReport();
    }

    /// The master tick above the sieve list. Two-state on purpose: a partial selection shows it
    /// clear, so the first click always means "give me the whole sheet" and the second "none of it".
    private CheckBox? _reportAllSizes;

    /// <summary>
    /// Whether a sieve opens ticked: the columns the last imported sheet CARRIED, plus anything
    /// holding stock.
    ///
    /// Both halves earn their place, and each was tried alone first.
    ///
    /// A hardcoded pair (0.2 and 0.25) was ticked whether or not the sheet had them, and a sieve
    /// the sheet DID carry stayed off unless it happened to be one of the two.
    ///
    /// "What holds stock" then hid 1/4 -- a column the sheet prints at 0.00 down its whole length,
    /// which is a real column and a real answer. Absence of stock is not absence of a column.
    ///
    /// The second half stays as the floor under both: whatever else is or is not ticked, a sieve
    /// holding carats always has somewhere to be shown. A stock report may not hide stock.
    ///
    /// With no sheet recorded and no stock anywhere, everything is ticked -- a report opening on
    /// no columns at all reads as broken rather than as "there is nothing here".
    /// </summary>
    /// <summary>
    /// A sieve's column position: ONE fixed order, smallest stones first, the same on every
    /// database -- -2, -6.5, +6.5, +11, 14+, +18, +23, then the carat fractions 1/6, 1/5, 1/4, 1/3.
    ///
    /// It used to follow whichever sheet was imported last, then catalogue order, so the columns
    /// moved between Priya and Demo (and with each import): 1/5 sat where 1/6 should, -2 drifted to
    /// the middle. A size this cannot read falls back to catalogue order, after the rest.
    /// </summary>
    private decimal ReportSizeRank(string code) =>
        SieveRank(code) ?? 10_000m + (Catalogue.AllSizes.FirstOrDefault(z => z.Code == code)?.SizeId ?? 100_000);

    /// <summary>
    /// Where a sieve code sits by stone size, or null when it is not one this recognises.
    /// "-N" is below sieve N (N - 0.5), "+N" / "N+" is sieve N, and a carat size -- "1/6", "0.2" --
    /// comes after every sieve, by its carats.
    /// </summary>
    public static decimal? SieveRank(string? code)
    {
        string c = (code ?? "").Trim().TrimStart('\'', ',').Replace(" ", "");
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (c.Contains('/'))
        {
            var p = c.Split('/');
            return p.Length == 2 && decimal.TryParse(p[0], System.Globalization.NumberStyles.Number, inv, out var a)
                   && decimal.TryParse(p[1], System.Globalization.NumberStyles.Number, inv, out var b) && b != 0
                ? 1000m + a / b : null;
        }
        if (c.StartsWith('-') && decimal.TryParse(c[1..], System.Globalization.NumberStyles.Number, inv, out var below))
            return below - 0.5m;
        string sieve = c.Trim('+');
        if ((c.StartsWith('+') || c.EndsWith('+')) && decimal.TryParse(sieve, System.Globalization.NumberStyles.Number, inv, out var n))
            return n;
        // A bare decimal under 1 is a carat size written as a decimal ("0.2" = 1/5).
        return decimal.TryParse(c, System.Globalization.NumberStyles.Number, inv, out var ct) && ct is > 0m and < 1m
            ? 1000m + ct : null;
    }

    private bool ReportSizeOnByDefault(string code) =>
        ReportSizeTicked(code, _reportSheetSizes ?? [],
                         [.. _reportRows.Where(r => r.LedgerCt != 0).Select(r => r.SizeCode)]);

    /// <summary>
    /// The printed rates as one config value: "grade,size,rate;grade,size,rate". Codes carry no
    /// comma or semicolon, so nothing needs escaping and the value stays readable in the table.
    /// </summary>
    public static string FormatSheetRates(
        IEnumerable<KeyValuePair<(string GradeCode, string SizeCode), decimal>> rates) =>
        string.Join(";", rates.Select(r => $"{r.Key.GradeCode},{r.Key.SizeCode},{r.Value}"));

    /// <summary>
    /// The inverse. A malformed entry is dropped rather than throwing: this decorates a report,
    /// and a config value somebody has edited by hand must not be able to stop it drawing.
    /// </summary>
    public static Dictionary<(string Grade, string Size), decimal> ParseSheetRates(string? saved)
    {
        var rates = new Dictionary<(string, string), decimal>();
        foreach (string entry in (saved ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split(',');
            if (parts.Length == 3
                && decimal.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    out decimal rate))
                rates[(parts[0], parts[1])] = rate;
        }
        return rates;
    }

    /// <param name="sheetSizes">The columns the last imported sheet carried. May be empty.</param>
    /// <param name="withStock">The sieves currently holding carats.</param>
    public static bool ReportSizeTicked(string code, IReadOnlyCollection<string> sheetSizes,
                                        IReadOnlyCollection<string> withStock) =>
        sheetSizes.Count > 0
            ? sheetSizes.Contains(code) || withStock.Contains(code)
            : withStock.Count == 0 || withStock.Contains(code);

    /// <summary>
    /// The app's own checkbox, in the app's own ink.
    ///
    /// Without this a code-made CheckBox gets WPF's stock template, which pins its foreground to
    /// the SYSTEM control text colour -- a colour that knows nothing about which theme is loaded.
    /// The size row came out in a grey that matched neither the light nor the dark palette, and
    /// looked right only on "All sizes" because that one is SemiBold and read as deliberate.
    ///
    /// FieldCheckBox's own default foreground is TextMutedBrush, which measures 2.98:1 on the dark
    /// surface -- under the floor for a label somebody has to click. So the ink is set over it, the
    /// same way Hide empty buckets on the Stock tab already does (see MainWindow.xaml).
    /// </summary>
    private static CheckBox ReportBox(CheckBox box)
    {
        box.SetResourceReference(FrameworkElement.StyleProperty, "FieldCheckBox");
        box.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        return box;
    }

    private void BuildReportSizeBoxes()
    {
        var panel = new List<UIElement>();

        // Eleven sieves, and the office asking for the whole sheet had eleven clicks and eleven
        // redraws to get there.
        _reportAllSizes = ReportBox(new CheckBox
        {
            Content = "All sizes",
            Margin = new Thickness(0, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold,
        });
        _reportAllSizes.Click += ReportAllSizes_Click;
        panel.Add(_reportAllSizes);

        foreach (string code in Catalogue.AllSizes.OrderBy(size => ReportSizeRank(size.Code)).Select(size => size.Code))
        {
            var box = ReportBox(new CheckBox
            {
                Content = SizeLabel(code),
                Tag = code,
                IsChecked = ReportSizeOnByDefault(code),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            box.Click += LoadStockReport_Click;
            _reportSizeBoxes.Add(box);
            panel.Add(box);
        }
        ReportSizes.ItemsSource = panel;
    }

    private void ReportAllSizes_Click(object sender, RoutedEventArgs e)
    {
        foreach (var box in _reportSizeBoxes) box.IsChecked = _reportAllSizes!.IsChecked == true;
        _ = LoadStockReportAsync();
    }

    /// Keeps the master tick honest after any other route changes the selection — an individual
    /// box, Reset, or the defaults on first load.
    private void SyncReportAllSizes()
    {
        if (_reportAllSizes is null || _reportSizeBoxes.Count == 0) return;
        _reportAllSizes.IsChecked = _reportSizeBoxes.All(b => b.IsChecked == true);
    }

    // The sheet's rules: heavy on the outside and between size groups, hairline between a
    // size's own Weight and Rate. Matching the printed page is the whole point of this screen.
    private static readonly Thickness CellRule = new(0.6);
    private static readonly Thickness GroupRule = new(1.6, 0.6, 0.6, 0.6);

    /// <param name="figure">
    /// True for a cell holding a NUMBER, which is what decides the tabular font.
    ///
    /// It used to be decided by alignment -- right-aligned meant mono -- and the grade name is
    /// printed at BOTH edges of the sheet, right-aligned on the left edge and left-aligned on the
    /// right. So the same grade came out in two different typefaces on the two ends of its own
    /// row, and the two columns of names did not line up with each other.
    /// </param>
    /// <param name="secondary">
    /// True for the rate half of each pair. Every figure on this sheet was drawn at one strength,
    /// so a screen of 300 cells offered the eye no way in: the carats a person came to read and the
    /// rate beside them competed exactly. The rate is reference, not the holding -- it steps back a
    /// tier rather than shrinking, because the sizes on this screen are the printed sheet's and are
    /// not ours to change.
    /// </param>
    private Border ReportCell(string text, bool bold, TextAlignment align, Thickness rule,
                              bool header = false, bool figure = false, bool secondary = false)
    {
        var block = new TextBlock
        {
            Text = text,
            TextAlignment = align,
            FontSize = header ? 14 : 13,
            Margin = new Thickness(8, 4, 8, 4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        // The figures use the app's tabular font so columns of numbers line up, exactly as they
        // do everywhere else money and carats are shown.
        if (figure || header)
            block.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");

        // Weight from the theme, not from a constant. Cascadia at 13px is legible on white at
        // Normal and thin on #0E1116, so the dark dictionary asks for Medium -- and it is a
        // resource reference rather than a check of ThemeManager.Current so that toggling the
        // theme re-weights a report already on screen. The cells are built once, at load.
        if (bold) block.FontWeight = FontWeights.Bold;
        else block.SetResourceReference(TextBlock.FontWeightProperty, "ReportFigureWeight");

        block.SetResourceReference(TextBlock.ForegroundProperty,
                                   secondary ? "TextMutedBrush" : "TextBrush");

        var cell = new Border { BorderThickness = rule, Child = block, MinWidth = 74 };

        // NOT TextBrush. Ruling the grid in the text colour is right on white -- the sheet is meant
        // to read as the printed one it replaces -- and wrong on black, where it puts #E6EBF2 lines
        // around #E6EBF2 figures and the grid competes with the numbers it is there to separate.
        cell.SetResourceReference(Border.BorderBrushProperty, "ReportRuleBrush");
        return cell;
    }

    /// <summary>
    /// Gives the mouse wheel back to the page, and gives Shift+wheel to the sheet.
    ///
    /// The sheet has its own ScrollViewer so its horizontal bar sits under the last row rather
    /// than at the foot of the window. That scroller has vertical scrolling DISABLED -- the page
    /// outside it does the up and down -- but a ScrollViewer marks every wheel event handled
    /// whether or not it can act on one. So the wheel died the moment the pointer was over the
    /// table, which is most of the screen, and the report could only be scrolled by dragging the
    /// bar. Nothing was broken about the bar; the wheel simply never reached it.
    ///
    /// Preview, because the swallowing happens in the ScrollViewer's own bubbling handler and the
    /// only way in front of it is the tunnelling pass.
    /// </summary>
    private void ReportSheet_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // The history pop-up is a logical child of this sheet, so its wheel routes through here.
        // Leave it alone, so the pop-up's own list scrolls.
        if (HistoryPopup.IsOpen && HistoryPopup.Child.IsMouseOver) return;

        // Shift is the usual convention for sideways, and sideways is the one thing this pane
        // actually does. Twenty-four columns is a long way to drag a scrollbar.
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            ReportSheetScroll.ScrollToHorizontalOffset(
                ReportSheetScroll.HorizontalOffset - e.Delta);
            e.Handled = true;
            return;
        }

        // Re-raised on the page rather than scrolled by hand, so the wheel keeps the speed the
        // system is set to instead of a number picked here.
        e.Handled = true;
        ReportScroll.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = MouseWheelEvent,
            Source = ReportScroll,
        });
    }

    private void DrawStockReport()
    {
        ReportTable.Children.Clear();
        ReportTable.ColumnDefinitions.Clear();
        ReportTable.RowDefinitions.Clear();
        _reportGradeRows.Clear();

        SyncReportAllSizes();

        var sizes = _reportSizeBoxes.Where(b => b.IsChecked == true)
            .Select(b => (string)b.Tag)
            .OrderBy(ReportSizeRank)
            .ToList();

        // The printed sheet's order first, then anything else the catalogue holds.
        //
        // Union with whatever HOLDS STOCK, because Repo.GradesAsync filters active = true and a
        // grade can be deactivated while its carats are still on the books. Catalogue.AllSizes has
        // kept retired SIEVES for exactly this reason since it was written; grades never got the
        // same treatment, so switching a grade off deleted it from this report and left its stock
        // counted in the total with no row to account for it. A picker may hide an inactive grade.
        // A stock report may not.
        var grades = Catalogue.Grades.Select(g => g.Code)
            .Concat(_reportRows.Where(r => r.LedgerCt != 0).Select(r => r.GradeCode))
            .Distinct(StringComparer.Ordinal)
            // THE CATALOGUE'S OWN ORDER, which since set_grade_order.sql is the order the office
            // reads its printed sheet in -- so this page and the Stock page and every picker put the
            // grades in the same sequence, from one column in one table.
            //
            // A grade the catalogue does not know follows at the end, alphabetically. That is not a
            // hypothetical: the Concat above deliberately keeps grades that hold stock but have been
            // deactivated, and an inactive grade is not in Catalogue.Grades. A picker may hide one.
            // A stock report may not -- carats do not stop existing because somebody switched a
            // grade off.
            .OrderBy(code => Catalogue.Grades.FirstOrDefault(g => g.Code == code)?.SortOrder
                             ?? int.MaxValue)
            .ThenBy(code => code, StringComparer.Ordinal)
            .ToList();

        // AVAILABLE stock (Dec 2026, on request): BalanceCt, the ledger less the carats held by
        // sales entries and memos, so every cell, subtotal, TOTAL and On hand / Total stock card
        // shows what can actually be sold. It used to print LedgerCt (0044).
        //
        // Edit mode still shows LedgerCt: a correction sets the ledger, and starting it from the
        // available figure would write the held carats in or out by mistake.
        decimal Weight(string grade, string size) =>
            _reportRows.FirstOrDefault(r => r.GradeCode == grade && r.SizeCode == size) is { } x
                ? (ReportEditing ? x.LedgerCt : x.BalanceCt) : 0m;
        // Cost where there is stock to have a cost; otherwise what the sheet printed.
        //
        // The two are different facts and the fallback only ever fires where the first cannot
        // exist -- a bucket at 0.00 has no value and no weight, so no average. Printing a blank
        // there was not neutral: the paper shows a rate in every cell of the 1/4 column, and a
        // screen that shows nothing where the paper shows a figure reads as an import that lost it.
        decimal Rate(string grade, string size) =>
            _reportRows.FirstOrDefault(r => r.GradeCode == grade && r.SizeCode == size)
                is { LedgerCt: not 0m, AvgCost: { } cost }
                    ? cost
                    : SheetRate(grade, size);

        decimal SheetRate(string grade, string size) =>
            _reportSheetRates?.GetValueOrDefault((grade, size)) ?? 0m;

        // ONLY THE GRADES ON THE CLIENT'S PAPER (Nov 2026, on request): the report ends at MIX.
        // set_grade_order.sql numbers the paper's grades 1..99 and puts every other grade at 100+
        // (NO 1, NO 2 BB, LC 3, EXTRA, -2 MB ...), so those rows go. Display only -- the grades
        // stay in the catalogue, the pickers, Stock and Sales. One exception, so carats can never
        // vanish from this report's totals: a grade off the paper that HOLDS stock still shows.
        grades = grades.Where(g => OnStockReport(
                                Catalogue.Grades.FirstOrDefault(x => x.Code == g)?.SortOrder,
                                _reportRows.Any(r => r.GradeCode == g && r.LedgerCt != 0)))
                       .ToList();

        var everyGrade = grades;      // before "hide empty": a combined row still names all its members
        if (ReportHideEmpty.IsChecked == true)
            grades = grades.Where(g => sizes.Any(s => Weight(g, s) != 0m)).ToList();

        bool anything = sizes.Count > 0 && grades.Count > 0;
        ReportEmpty.Visibility = anything ? Visibility.Collapsed : Visibility.Visible;
        if (!anything)
        {
            ReportChip.Text = "Nothing to show";
            // Zeroed, not left as they were. A band still reading 145 ct over an empty sheet is a
            // figure describing a set that is no longer on screen, which is worse than a dash.
            ReportSales.Text = ReportMemo.Text = ReportOnHand.Text = ReportOnPaper.Text = "0.00 ct";
            ReportSalesAvg.Text = ReportMemoAvg.Text = ReportOnHandAvg.Text = ReportOnPaperAvg.Text = "—";
            ReportSalesValue.Text = ReportMemoValue.Text = ReportOnHandValue.Text = ReportOnPaperValue.Text = "—";
            ReportSalesNote.Text = "Nothing sold from these buckets";
            ReportBandScope.Text = "";
            return;
        }

        // 1 label + 2 per size + 1 label, as the sheet prints it.
        int columns = 1 + sizes.Count * 2 + 1;
        for (int c = 0; c < columns; c++)
            ReportTable.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        int row = 0;
        void AddRow() { ReportTable.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); }

        // ── header: the size name centred over its Weight/Rate pair ──────────
        AddRow();
        ReportTable.Children.Add(Place(ReportCell("", false, TextAlignment.Center, CellRule), row, 0));
        for (int i = 0; i < sizes.Count; i++)
        {
            var head = ReportCell(SizeLabel(sizes[i]), true, TextAlignment.Center, GroupRule, header: true);
            System.Windows.Controls.Grid.SetColumnSpan(head, 2);
            ReportTable.Children.Add(Place(head, row, 1 + i * 2));
        }
        ReportTable.Children.Add(Place(ReportCell("", false, TextAlignment.Center, CellRule), row, columns - 1));

        // ── the blank band the sheet leaves under the header ─────────────────
        row++; AddRow();
        for (int c = 0; c < columns; c++)
        {
            var rule = c > 0 && c < columns - 1 && (c - 1) % 2 == 0 ? GroupRule : CellRule;
            ReportTable.Children.Add(Place(ReportCell("", false, TextAlignment.Center, rule), row, c));
        }

        // ── one row per grade, with FL, NO II and COL shown together as "II" ───
        //
        // DISPLAY ONLY, on request. The three stay three grades everywhere else -- their stock,
        // sales, ledger and every calculation -- and the totals below are still summed over the real
        // grades. In Edit mode they are drawn apart again, because a correction has to land on one
        // real grade. See ReportRows.
        foreach (var (label, members) in ReportRows(grades, ReportEditing, everyGrade))
        {
            string grade = members[0];
            bool combined = members.Count > 1;
            decimal MemberSum(string size) => members.Sum(m => Weight(m, size));

            row++; AddRow();
            _reportGradeRows.Add(row);
            var nameCell = ReportCell(combined ? label : GradeLabel(grade), false, TextAlignment.Right,
                                      CellRule, figure: false);
            if (combined) nameCell.ToolTip = ReportGroupTip(label, members, m => sizes.Sum(z => Weight(m, z)));
            // II since 0057: what it held at the merge, split back into FL / II / Color.
            else if (grade == "NO II" && _iiMergeBreakdown is { } merged)
                nameCell.ToolTip = MergeBreakdownTip(merged, sizes, "II");
            ReportTable.Children.Add(Place(nameCell, row, 0));

            for (int i = 0; i < sizes.Count; i++)
            {
                string sizeCode = sizes[i];
                decimal w = combined ? MemberSum(sizeCode) : Weight(grade, sizeCode);
                // A combined rate is weighted by carats, as the subtotal row's is; with no carats it
                // falls back to the members' printed rates, again as the subtotal does.
                decimal r = !combined ? Rate(grade, sizeCode)
                          : w != 0m ? Math.Round(members.Sum(m => Weight(m, sizeCode) * Rate(m, sizeCode)) / w, 0)
                          : decimal.TryParse(SubtotalRate(0m, 0m, members.Select(m => Rate(m, sizeCode)), false),
                                             System.Globalization.NumberStyles.Number,
                                             System.Globalization.CultureInfo.CurrentCulture, out decimal avg) ? avg : 0m;

                // Blank by default: a zero reads as "measured and found to be nothing" rather than
                // "nothing here", and 27 grades by 11 sizes is 297 cells to bury 67 real figures in.
                //
                // Some clients' sheets print 0.00 in every cell all the same, and checking the
                // screen against one of those is easier when the two agree -- hence the toggle.
                var weightCell = ReportCell(ReportFigure(w, ReportShowingZeros), false,
                                            TextAlignment.Right, GroupRule, figure: true);

                // A bucket someone has corrected by hand is marked and explained, so a reader can
                // tell a figure the ledger derived from one a person typed.
                // A combined cell names each grade's carats in it, and carries any member's note.
                string? note = string.Join(Environment.NewLine + Environment.NewLine, members
                    .Select(m => _reportRows.FirstOrDefault(x => x.GradeCode == m && x.SizeCode == sizeCode))
                    .Where(x => x is not null)
                    .Select(x => ReportAdjustmentNote(x!.GradeId, x.SizeId))
                    .Where(n => n is not null));
                if (combined)
                    weightCell.ToolTip = ReportGroupTip($"{label} × {SizeLabel(sizeCode)}", members, m => Weight(m, sizeCode))
                                         + (note is { Length: > 0 } ? Environment.NewLine + Environment.NewLine + note : "");
                bool splitAtMerge = !combined && grade == "NO II" && _iiMergeBreakdown is { } m0
                                    && m0.Cells.Keys.Any(k => k.Size == sizeCode);
                if (splitAtMerge)
                    weightCell.ToolTip = MergeBreakdownTip(_iiMergeBreakdown!, [sizeCode],
                                                           $"II × {SizeLabel(sizeCode)}", note);
                if (note is { Length: > 0 })
                {
                    if (!combined && !splitAtMerge) weightCell.ToolTip = note;
                    if (weightCell.Child is TextBlock marked)
                    {
                        marked.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
                        marked.FontStyle = FontStyles.Italic;
                    }
                }

                var rateCell = ReportCell(ReportFigure(r, ReportShowingZeros, "N0"), false,
                                          TextAlignment.Right, CellRule, figure: true, secondary: true);

                if (ReportEditing)
                {
                    // BOTH halves of the pair open the same correction. The two figures are one
                    // fact — carats and what they are worth — and clicking the rate to be told
                    // nothing happens is how the left cell came to look like the only one that
                    // works. The rate is not separately editable, because it is averaged from the
                    // ledger rather than stored; the dialog says so when only it is changed.
                    string capturedGrade = grade;
                    decimal capturedWeight = w;
                    decimal capturedRate = r;

                    foreach (var cell in new[] { weightCell, rateCell })
                    {
                        cell.Cursor = System.Windows.Input.Cursors.Hand;
                        cell.SetResourceReference(Border.BackgroundProperty, "Surface2Brush");
                        cell.ToolTip ??= "Click to correct this holding.";
                        cell.MouseLeftButtonUp += async (_, _) =>
                            await AdjustFromReportAsync(capturedGrade, sizeCode, capturedWeight,
                                                        capturedRate);
                    }
                }
                else
                {
                    // Read only: a click shows the bucket's ledger. A combined "II" cell shows its
                    // members' ledgers together, as Show movements does on the Stock page.
                    var capturedMembers = members;
                    foreach (var cell in new[] { weightCell, rateCell })
                    {
                        cell.Background = Brushes.Transparent;   // a blank cell must still take the click
                        cell.Cursor = System.Windows.Input.Cursors.Hand;
                        cell.MouseLeftButtonUp += async (s, _) =>
                            await ShowStockHistoryAsync((FrameworkElement)s, capturedMembers, sizeCode,
                                                        combined ? $"{label} × {SizeLabel(sizeCode)}"
                                                                 : GradeNames.Bucket(grade, sizeCode));
                    }
                }

                ReportTable.Children.Add(Place(weightCell, row, 1 + i * 2));
                ReportTable.Children.Add(Place(rateCell, row, 2 + i * 2));
            }

            var endCell = ReportCell(combined ? label : GradeLabel(grade), false, TextAlignment.Left, CellRule);
            if (combined) endCell.ToolTip = nameCell.ToolTip;
            ReportTable.Children.Add(Place(endCell, row, columns - 1));
        }

        // ── one soft colour per size, behind its Weight/Rate pair ───────────────
        //
        // Drawn UNDER the cells (inserted first), header to last grade row, so -2 and -6.5 read as
        // separate columns at a glance. Display only: no cell, figure or click changes, and the
        // totals outside the ruled box stay plain as the sheet prints them. Edit mode's own
        // highlight still covers the cells it marks.
        int boxRows = ReportTable.RowDefinitions.Count;
        for (int i = 0; i < sizes.Count; i++)
        {
            var band = new System.Windows.Shapes.Rectangle { IsHitTestVisible = false };
            band.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, ReportBandKey(i));
            System.Windows.Controls.Grid.SetRow(band, 0);
            System.Windows.Controls.Grid.SetRowSpan(band, boxRows);
            System.Windows.Controls.Grid.SetColumn(band, 1 + i * 2);
            System.Windows.Controls.Grid.SetColumnSpan(band, 2);
            ReportTable.Children.Insert(0, band);

            // The size's own colour once more over its header, so each size reads as one labelled
            // block: the header a step deeper than the figures under it, in the same hue.
            var head = new System.Windows.Shapes.Rectangle { IsHitTestVisible = false };
            head.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, ReportBandKey(i));
            System.Windows.Controls.Grid.SetRow(head, 0);
            System.Windows.Controls.Grid.SetColumn(head, 1 + i * 2);
            System.Windows.Controls.Grid.SetColumnSpan(head, 2);
            ReportTable.Children.Insert(0, head);
        }

        // ── banding: every other grade row, and every other column, a shade darker ──
        //
        // Laid over the size colours and still under the cells, so a row or a column can be
        // followed across the sheet. Rows start at the first grade (row 2, under the header and
        // the blank band); columns are each size's RATE column, from the blank band down, so the
        // size name in the header stays one clean span. Where the two cross it is darker again.
        void Stripe(int r, int rowSpan, int c, int columnSpan)
        {
            var shade = new System.Windows.Shapes.Rectangle { IsHitTestVisible = false };
            shade.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ReportStripeBrush");
            System.Windows.Controls.Grid.SetRow(shade, r);
            System.Windows.Controls.Grid.SetRowSpan(shade, rowSpan);
            System.Windows.Controls.Grid.SetColumn(shade, c);
            System.Windows.Controls.Grid.SetColumnSpan(shade, columnSpan);
            ReportTable.Children.Insert(2 * sizes.Count, shade);  // above the size colours, below every cell
        }
        for (int r = 2; r < boxRows; r++)
            if (ReportRowShaded(r - 2)) Stripe(r, 1, 0, columns);
        for (int i = 0; i < sizes.Count; i++)
            Stripe(1, boxRows - 1, 2 + i * 2, 1);

        // The left-hand Grade column, a step darker the full height of the box, so the grade
        // names stand out from the figures beside them.
        var labels = new System.Windows.Shapes.Rectangle { IsHitTestVisible = false };
        labels.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ReportLabelBrush");
        System.Windows.Controls.Grid.SetRow(labels, 0);
        System.Windows.Controls.Grid.SetRowSpan(labels, boxRows);
        System.Windows.Controls.Grid.SetColumn(labels, 0);
        ReportTable.Children.Insert(2 * sizes.Count, labels);

        // And the Size header row, the same step darker, over every size's own colour.
        var sizeRow = new System.Windows.Shapes.Rectangle { IsHitTestVisible = false };
        sizeRow.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ReportLabelBrush");
        System.Windows.Controls.Grid.SetRow(sizeRow, 0);
        System.Windows.Controls.Grid.SetColumn(sizeRow, 1);
        System.Windows.Controls.Grid.SetColumnSpan(sizeRow, sizes.Count * 2);
        ReportTable.Children.Insert(2 * sizes.Count, sizeRow);

        DrawStockReportTotals(sizes, grades, everyGrade, Weight, Rate);
        AddReportOverlays();
    }

    // ── Stock report: row hover and clicked cell (Dec 2026) ───────────────────
    // Two overlays on top of the sheet that never take the mouse, so every click still reaches
    // the cell under it: a light tint across the row under the pointer, and an accent border
    // round the cell last clicked.
    private readonly HashSet<int> _reportGradeRows = [];
    private Border? _reportHover, _reportPick;

    private void AddReportOverlays()
    {
        int span = Math.Max(1, ReportTable.ColumnDefinitions.Count);
        _reportHover = new Border { IsHitTestVisible = false, Visibility = Visibility.Collapsed, Opacity = 0.14 };
        _reportHover.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        System.Windows.Controls.Grid.SetColumnSpan(_reportHover, span);
        _reportPick = new Border { IsHitTestVisible = false, Visibility = Visibility.Collapsed, BorderThickness = new Thickness(2) };
        _reportPick.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        Panel.SetZIndex(_reportHover, 1000);
        Panel.SetZIndex(_reportPick, 1001);
        ReportTable.Children.Add(_reportHover);
        ReportTable.Children.Add(_reportPick);
    }

    /// The sheet's own cell (a direct child of ReportTable) under the mouse, if it is in a grade row.
    private UIElement? ReportCellAt(object source)
    {
        var d = source as DependencyObject;
        while (d is not null && !(d is UIElement u && VisualTreeHelper.GetParent(u) == ReportTable))
            d = VisualTreeHelper.GetParent(d);
        return d is UIElement cell && _reportGradeRows.Contains(System.Windows.Controls.Grid.GetRow(cell)) ? cell : null;
    }

    private void ReportTable_MouseMove(object sender, MouseEventArgs e)
    {
        if (_reportHover is null) return;
        if (ReportCellAt(e.OriginalSource) is { } cell)
        {
            System.Windows.Controls.Grid.SetRow(_reportHover, System.Windows.Controls.Grid.GetRow(cell));
            _reportHover.Visibility = Visibility.Visible;
        }
        else _reportHover.Visibility = Visibility.Collapsed;
    }

    private void ReportTable_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_reportHover is not null) _reportHover.Visibility = Visibility.Collapsed;
    }

    /// Preview, so the border moves before the cell's own click opens the history or a correction.
    private void ReportTable_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_reportPick is null || ReportCellAt(e.OriginalSource) is not { } cell) return;
        System.Windows.Controls.Grid.SetRow(_reportPick, System.Windows.Controls.Grid.GetRow(cell));
        System.Windows.Controls.Grid.SetColumn(_reportPick, System.Windows.Controls.Grid.GetColumn(cell));
        System.Windows.Controls.Grid.SetColumnSpan(_reportPick, System.Windows.Controls.Grid.GetColumnSpan(cell));
        _reportPick.Visibility = Visibility.Visible;
    }

    /// <summary>The theme brush that tints the i-th size shown on the Stock report; eight, cycled.</summary>
    public static string ReportBandKey(int sizeIndex) => $"ReportBand{sizeIndex % 8}";

    /// <summary>Whether the n-th grade row (0 = first) carries the darker band: every second one.</summary>
    public static bool ReportRowShaded(int gradeRow) => gradeRow % 2 == 1;

    private void CloseHistory_Click(object sender, RoutedEventArgs e) => HistoryPopup.IsOpen = false;

    /// <summary>
    /// One line of the Stock report's history pop-up. Tone picks its colour, one per transaction
    /// type: "intake" green, "sale" blue, "rejection" red (the whole row, light), "conversion"
    /// purple, "adjust" amber -- the amber the report already marks a hand-corrected figure with.
    /// </summary>
    /// From: where a conversion's carats came from (blank for other types). Price: the entry's price
    /// per carat as the ledger records it (sale price for sales, cost for intake and conversions).
    public sealed record StockHistoryRow(DateOnly Date, string Kind, string Qty, string Reason, string Tone = "",
                                         string From = "", string Price = "");

    /// <summary>
    /// The pop-up opened by clicking a Stock report figure: every ledger entry of the bucket, newest
    /// first. Read through Repo.MovementsAsync, the same read as Show movements; nothing is written.
    /// </summary>
    private bool _historyDividerHooked;
    private async Task ShowStockHistoryAsync(FrameworkElement cell, List<string> grades, string sizeCode,
                                             string title)
    {
        HistoryPopup.PlacementTarget = cell;
        HistoryTitle.Text = $"Stock history · {title}";
        HistoryHint.Text = "Loading…";
        HistoryGrid.ItemsSource = null;
        HistoryPopup.IsOpen = true;
        if (!_historyDividerHooked)
        {
            _historyDividerHooked = true;
            // Columns size to their cells, so the line follows Date + Type + Qty as they change.
            HistoryGrid.LayoutUpdated += (_, _) =>
            {
                double left = HistoryGrid.BorderThickness.Left + HistoryGrid.Columns.Take(3).Sum(c => c.ActualWidth);
                if (HistoryDivider.Margin.Left != left) HistoryDivider.Margin = new Thickness(left, 0, 0, 0);
            };
        }

        // No page veil: the pop-up is already open and says "Loading…" itself, and veiling the
        // whole report for one bucket's ledger made every click look like the page reloading.
        // Plus what the Reason column needs: the invoice and buyer behind each sale line, the other
        // half of each conversion (its size), and the memos that hold carats here.
        List<VSalesLine> saleLines = [];
        List<SalesInvoice> invoices = [];
        List<VStockMovement> conversions = [];
        List<MemoEntry> memos = [];
        var rows = await Read(async () =>
        {
            var all = new List<VStockMovement>();
            foreach (var g in grades) all.AddRange(await Repo.MovementsAsync(g, sizeCode));
            var lineIds = all.Where(m => m.RefType == "sales_line" && m.RefId is not null).Select(m => m.RefId!.Value).ToList();
            saleLines = await Repo.SaleLinesAsync(lineIds);
            // Cancel, rejection-hold and imported-invoice corrections point at the invoice itself.
            var invoiceIds = saleLines.Select(l => l.InvoiceId)
                .Concat(all.Where(m => m.RefType is "cancel" or "rejection_hold" or "import_edit" && m.RefId is not null).Select(m => m.RefId!.Value))
                .ToList();
            invoices = await Repo.InvoicesByIdAsync(invoiceIds);
            if (all.Any(m => m.RefType == "conversion")) conversions = await Repo.ConversionsAsync();
            memos = await MemoStore.LoadAsync();
            return all;
        }, veil: false);
        if (rows is null) { HistoryHint.Text = "Could not load the history."; return; }
        // A quicker click on another cell may have re-pointed the pop-up while this one loaded.
        if (!ReferenceEquals(HistoryPopup.PlacementTarget, cell)) return;

        var buyers = _invoice.Buyers.GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.First().Name);
        var look = new HistoryLookups(
            saleLines.GroupBy(l => l.LineId).ToDictionary(g => g.Key, g => g.First().InvoiceId),
            invoices.GroupBy(i => i.InvoiceId).ToDictionary(g => g.Key, g => (g.First().InvoiceNo ?? "",
                g.First().BuyerId is long b && buyers.TryGetValue(b, out var n) ? n : g.First().BuyerText ?? "")),
            conversions);
        var history = StockHistoryRows(rows, nameGrade: grades.Count > 1, look)
            .Concat(MemoHistoryRows(memos, grades, sizeCode, nameGrade: grades.Count > 1))
            .OrderByDescending(h => h.Date)      // stable: same-day ledger rows keep their order
            .ToList();
        HistoryGrid.ItemsSource = history;
        HistoryHint.Text = history.Count == 0
            ? "Nothing has been taken in, sold or adjusted here."
            : $"{history.Count} entr{(history.Count == 1 ? "y" : "ies")}. Rejections are a record, not a deduction.";
        // The report shows AVAILABLE stock, so say what is held here and left out of it.
        decimal held = _reportRows.Where(r => grades.Contains(r.GradeCode) && r.SizeCode == sizeCode).Sum(r => r.ReservedCt);
        if (held != 0m && !ReportEditing)
            HistoryHint.Text += $" {held:N4} ct is held by sales entries and memos and not counted in the report.";
    }

    /// <summary>
    /// Ledger rows as the pop-up reads them. The sign is the one v_stock_position applies: intake and
    /// conversion in add, sale and conversion out take away, an adjustment carries its own sign, and
    /// a rejection moves nothing (0055) so it is shown unsigned. PURE, so a probe can check it.
    /// </summary>
    public static List<StockHistoryRow> StockHistoryRows(IEnumerable<VStockMovement> moves,
                                                           bool nameGrade = false,
                                                           HistoryLookups? look = null) =>
        moves.OrderByDescending(m => m.MovementDate).ThenByDescending(m => m.MovementId)
             .Select(m =>
             {
                 string kind = m.MovementType switch
                 {
                     Movement.INTAKE      => "Purchase / intake",
                     Movement.SALE        => "Sale",
                     Movement.REJECTION   => "Rejection",
                     Movement.CONVERT_IN  => "Conversion in",
                     Movement.CONVERT_OUT => "Conversion out",
                     Movement.ADJUST      => m.RefType is "rejection_hold" or "rej_hold_mvmt" ? "Rejection hold" : m.RefType == "cancel" ? "Invoice cancelled" : "Adjustment",
                     _                    => m.MovementType,
                 };
                 decimal signed = m.MovementType switch
                 {
                     Movement.SALE or Movement.CONVERT_OUT => -m.WeightCt,
                     _                                     => m.WeightCt,
                 };
                 string qty = m.MovementType == Movement.REJECTION
                     ? m.WeightCt.ToString("N4")
                     : signed.ToString("+#,0.0000;-#,0.0000;0.0000");

                 var why = new List<string>();
                 // A combined "II" cell mixes grades, so each line names its own.
                 if (nameGrade) why.Add(GradeLabel(m.GradeCode));
                 why.Add(HistoryReason(m, look));
                 string tone = m.MovementType switch
                 {
                     Movement.INTAKE                             => "intake",
                     Movement.SALE                               => "sale",
                     Movement.REJECTION                          => "rejection",
                     Movement.CONVERT_IN or Movement.CONVERT_OUT => "conversion",
                     Movement.ADJUST                             => m.RefType is "rejection_hold" or "rej_hold_mvmt" ? "rejection" : "adjust",
                     _                                           => "",
                 };
                 return new StockHistoryRow(m.MovementDate, kind, qty, string.Join(" · ", why.Where(w => w.Length > 0)), tone,
                                           ConversionFrom(m, look), m.PricePerCt is decimal p ? p.ToString("N2") : "—");
             })
             .ToList();

    /// <summary>What the Stock history needs to word its reasons: each sale line's invoice, each
    /// invoice's number and buyer (cancelled ones included), and both halves of every conversion.</summary>
    public sealed record HistoryLookups(
        IReadOnlyDictionary<long, long> LineInvoice,
        IReadOnlyDictionary<long, (string No, string Buyer)> Invoices,
        IReadOnlyList<VStockMovement> Conversions);

    /// <summary>
    /// The plain-words reason for one ledger entry (Dec 2026), for every ref_type the database
    /// writes: sales_line, cancel, import_edit, rejection_hold, rej_hold_mvmt, rough_intake,
    /// stock_import, manual, conversion. Texts the database composes ("Edit of invoice …",
    /// "Reversal of invoice 18119: …", "0055: …") are reworded; what a person typed is kept.
    /// </summary>
    public static string HistoryReason(VStockMovement m, HistoryLookups? look = null)
    {
        string typed = string.IsNullOrWhiteSpace(m.Reason) ? "" : m.Reason!.Trim();
        static string Join(params string[] parts) => string.Join(" · ", parts.Where(p => p.Length > 0));
        // The person's own words inside a database-composed note: after "Edit of invoice X: " or
        // "Reversal of invoice N: ".
        string note = typed;
        if (typed.StartsWith("Edit of invoice") || typed.StartsWith("Reversal of invoice"))
            note = typed.IndexOf(": ", StringComparison.Ordinal) is int c and >= 0 ? typed[(c + 2)..].Trim() : "";
        string because = note.Length > 0 ? $"reason: {note}" : "";

        string Invoice(long? invoiceId)
        {
            if (invoiceId is long i && look?.Invoices.TryGetValue(i, out var v) == true)
                return $"invoice {(v.No.Length > 0 ? v.No : $"#{i}")}{(v.Buyer.Length > 0 ? $" ({v.Buyer})" : "")}";
            return invoiceId is long j ? $"invoice #{j}" : "an invoice";
        }

        switch (m.RefType)
        {
            case "sales_line":
            {
                long? inv = m.RefId is long line && look?.LineInvoice.TryGetValue(line, out var iv) == true ? iv : null;
                (string No, string Buyer) v = default;
                bool known = inv is long ii && look!.Invoices.TryGetValue(ii, out v);
                string buyer = known && v.Buyer.Length > 0 ? v.Buyer : "the buyer";
                string on = known && v.No.Length > 0 ? $" on invoice {v.No}" : " on a Sales entry";
                string what = m.MovementType == Movement.REJECTION
                    ? $"Rejected by {buyer}{on} (recorded only, stock not reduced)"
                    : $"Sold to {buyer}{on}";
                return Join(what, typed.StartsWith("Edit of invoice") ? $"invoice edited, {because}".TrimEnd(',', ' ') : typed);
            }
            case "cancel":
            {
                string inv = Invoice(m.RefId);
                inv = char.ToUpper(inv[0]) + inv[1..];
                return Join(typed.Contains("rejection hold") ? $"{inv} cancelled · its held rejection released"
                                                             : $"{inv} cancelled · carats back to stock", because);
            }
            case "import_edit":
                return Join($"Imported {Invoice(m.RefId)} corrected", because);
            case "rejection_hold":
                return $"Rejected carats kept out of stock for review · {Invoice(m.RefId)}";
            case "rej_hold_mvmt":
                return "Rejected carats kept out of stock for review (rejection recorded before Oct 2026)";
            case "rough_intake":
                return Join("Rough stock bought and taken in (Intake & movements)", typed);
            case "stock_import":
                return Join("Opening stock imported from the stock sheet", typed);
            case "manual":
                return typed.Length > 0 ? $"Manual correction: {typed}" : "Manual stock correction";
        }
        if (m.MovementType is Movement.CONVERT_IN or Movement.CONVERT_OUT)
        {
            string here = $"{GradeLabel(m.GradeCode)} ({m.SizeCode})";
            string otherGrade = m.CounterpartyGradeCode is { Length: > 0 } g ? GradeLabel(g) : "";
            var twin = ConversionTwin(m, look);
            string there = twin is not null ? $"{GradeLabel(twin.GradeCode)} ({twin.SizeCode})" : otherGrade;
            string conv = there.Length == 0 ? "Converted to another grade or size"
                : m.MovementType == Movement.CONVERT_OUT ? $"Converted from {here} to {there}"
                                                         : $"Converted from {there} to {here}";
            return Join(conv, typed);
        }
        string fallback = m.MovementType switch
        {
            Movement.INTAKE    => "Stock taken in",
            Movement.SALE      => "Sold",
            Movement.REJECTION => "Rejected (recorded only, stock not reduced)",
            Movement.ADJUST    => "Stock correction",
            _                  => "Stock movement",
        };
        return typed.Length > 0 ? typed : fallback;
    }

    /// The other half of a conversion: same moment and weight, opposite direction, grades swapped.
    private static VStockMovement? ConversionTwin(VStockMovement m, HistoryLookups? look) =>
        look?.Conversions.FirstOrDefault(c => c.MovementId != m.MovementId
            && c.CreatedAt == m.CreatedAt && c.WeightCt == m.WeightCt && c.MovementType != m.MovementType
            && c.GradeCode == m.CounterpartyGradeCode && c.CounterpartyGradeCode == m.GradeCode);

    /// The FROM column: a conversion's source grade and size; blank for every other type.
    public static string ConversionFrom(VStockMovement m, HistoryLookups? look = null) => m.MovementType switch
    {
        Movement.CONVERT_OUT => $"{GradeLabel(m.GradeCode)} ({m.SizeCode})",
        Movement.CONVERT_IN  => ConversionTwin(m, look) is { } t ? $"{GradeLabel(t.GradeCode)} ({t.SizeCode})"
                              : m.CounterpartyGradeCode is { Length: > 0 } g ? GradeLabel(g) : "",
        _                    => "",
    };

    /// <summary>
    /// Memo entry rows for the Stock history (Dec 2026). A memo is not a ledger entry: its carats
    /// are HELD out of Available while it is out, and given back when it is deleted. Shown so the
    /// pop-up explains the held carats; nothing here is read from or written to the ledger.
    /// </summary>
    public static List<StockHistoryRow> MemoHistoryRows(IEnumerable<MemoEntry> memos, IReadOnlyCollection<string> grades,
                                                        string sizeCode, bool nameGrade = false)
    {
        var rows = new List<StockHistoryRow>();
        foreach (var memo in memos)
            foreach (var l in memo.Lines.Where(l => grades.Contains(l.GradeCode) && l.SizeCode == sizeCode))
            {
                string g = nameGrade ? GradeLabel(l.GradeCode) + " · " : "";
                string to = $"{memo.MemoNo} to {memo.BuyerName}{(memo.BrokerName is { Length: > 0 } b ? $" (broker {b})" : "")}";
                rows.Add(new StockHistoryRow(DateOnly.FromDateTime(memo.Date), "Memo out",
                    (-l.WeightCt).ToString("+#,0.0000;-#,0.0000;0.0000"),
                    $"{g}Given out on memo {to}" + (memo.IsDeleted ? "" : " · held out of stock until the memo is deleted"), "adjust",
                    Price: l.PricePerCt.ToString("N2")));
                if (memo.DeletedAt is { } at)
                    rows.Add(new StockHistoryRow(DateOnly.FromDateTime(at), "Memo returned",
                        l.WeightCt.ToString("+#,0.0000;-#,0.0000;0.0000"),
                        $"{g}Memo {memo.MemoNo} deleted{(memo.DeletedBy is { Length: > 0 } by ? $" by {by}" : "")} · carats back to stock", "adjust",
                        Price: l.PricePerCt.ToString("N2")));
            }
        return rows;
    }

    /// <summary>
    /// The Stock report's rows: one per grade, except FL and NO II, which the office reads as
    /// one Roman "II" and which are drawn as one row at the place the first of them sorts. Only
    /// the members actually on the report are grouped, and a group of one is just that grade.
    /// In Edit mode nothing is grouped -- a correction belongs to a single real grade. TOP-COL is
    /// not a member and stays its own row.
    /// </summary>
    // COL is NOT a member since 0063: Color is its own grade and its own row, never added into II.
    public static readonly IReadOnlyList<string> ReportRomanTwo = ["FL", "NO II"];

    /// Sort orders from here up are grades that are not on the client's printed sheet (set_grade_order.sql).
    public const int OffSheetSortOrder = 100;

    /// Whether a grade gets a row on the Stock report: it is on the paper, or it holds stock.
    public static bool OnStockReport(int? sortOrder, bool holdsStock) =>
        (sortOrder ?? int.MaxValue) < OffSheetSortOrder || holdsStock;

    public static List<(string Label, List<string> Members)> ReportRows(IReadOnlyList<string> grades, bool editing,
                                                                         IReadOnlyList<string>? pool = null)
    {
        var rows = new List<(string, List<string>)>();
        // Members from the whole catalogue (pool), so "hide grades with no stock" cannot drop an
        // empty FL from II's breakdown; placement from the rows actually shown (grades).
        var group = editing ? [] : (pool ?? grades).Where(ReportRomanTwo.Contains)
                                                   .OrderBy(g => ReportRomanTwo.ToList().IndexOf(g)).ToList();
        bool placed = false;
        foreach (string g in grades)
        {
            if (group.Count > 1 && group.Contains(g))
            {
                if (!placed) { rows.Add(("II", group)); placed = true; }
                continue;
            }
            rows.Add((g, [g]));
        }
        return rows;
    }

    /// The hover text for a combined row or cell: each member's own carats, as the screen names
    /// the grade (FL, II, Color), and their sum.
    public static string ReportGroupTip(string heading, IReadOnlyList<string> members, Func<string, decimal> carats)
    {
        static string Name(string code) => code switch { "NO II" => "II", "COL" => "Color", _ => code };
        var lines = members.Select(m => $"{Name(m)}: {carats(m):N2} ct").ToList();
        return $"{heading} combines {string.Join(", ", members.Select(Name))}" + Environment.NewLine
             + string.Join(Environment.NewLine, lines) + Environment.NewLine
             + $"Total: {members.Sum(carats):N2} ct";
    }

    private static UIElement Place(UIElement element, int row, int column)
    {
        System.Windows.Controls.Grid.SetRow(element, row);
        System.Windows.Controls.Grid.SetColumn(element, column);
        return element;
    }

    /// <summary>
    /// One size column's subtotal rate, by the same two rules the printed sheet uses.
    ///
    /// WITH WEIGHT it is value over weight -- a weighted average, so 53.97 ct at 30,000 counts for
    /// more than 0.16 ct at 19,000. That half was always right.
    ///
    /// WITHOUT WEIGHT there is nothing to weight it BY, and the sheet falls back to the plain
    /// average of the rates printed down the column. This half was missing: the app divided by a
    /// zero weight, gave up, and printed 0 where the client's 1/4 column states 34,921 -- the mean
    /// of the nineteen rates above it, to the rupee.
    ///
    /// A bucket the sheet never priced is not part of the average. Counting it as a zero would
    /// drag the figure down by however many grades the office happens not to trade.
    /// </summary>
    public static string SubtotalRate(decimal weight, decimal value,
                                      IEnumerable<decimal> printedRates, bool showZeros)
    {
        if (weight != 0m) return (value / weight).ToString("N0");

        var priced = printedRates.Where(r => r > 0m).ToList();
        return priced.Count == 0
            ? ReportFigure(0m, showZeros, "N0")
            : Math.Round(priced.Average(), 0, MidpointRounding.AwayFromZero).ToString("N0");
    }

    /// <summary>
    /// The two totals lines, drawn outside the ruled box exactly as the sheet prints them: a
    /// per-size weight and rate, then one grand total.
    ///
    /// The rate is weighted by carats, not averaged: averaging the rates would give a bucket
    /// holding 0.16 ct the same say as one holding 53.97 ct.
    /// </summary>
    /// <param name="everyGrade">The sheet's grades before "Hide grades with no stock": one whose
    /// whole stock is out on memo is hidden by it, and its carats still belong in the tiles.</param>
    private void DrawStockReportTotals(List<string> sizes, List<string> grades, List<string> everyGrade,
                                       Func<string, string, decimal> weight,
                                       Func<string, string, decimal> rate)
    {
        // Drawn into ReportTable itself, not into a grid of its own.
        //
        // They used to be a second Grid with its own Auto columns, and Auto sizes a column to ITS
        // OWN content: the table's first column is as wide as "Unknown Grade", the totals grid's
        // was as wide as "TOTAL", and every column after that was offset by the difference. So the
        // sheet printed 6.75 under a column that was not -6.5, which is worse than printing
        // nothing -- a reader has no way to see that the figure is in the wrong place.
        //
        // One grid, one set of columns, and the two rows cannot drift apart again. The look is
        // unchanged: the sheet prints its totals outside the ruled box, and these cells still
        // carry no border.
        int firstRow = ReportTable.RowDefinitions.Count;
        ReportTable.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
        ReportTable.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ReportTable.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
        ReportTable.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        int subtotalRow = firstRow + 1;
        int totalRow = firstRow + 3;

        var none = new Thickness(0);
        decimal grandWeight = 0m, grandValue = 0m;

        for (int i = 0; i < sizes.Count; i++)
        {
            decimal w = grades.Sum(g => weight(g, sizes[i]));
            decimal v = grades.Sum(g => weight(g, sizes[i]) * rate(g, sizes[i]));
            grandWeight += w;
            grandValue += v;

            ReportTable.Children.Add(Place(
                ReportCell(ReportFigure(w, ReportShowingZeros), true, TextAlignment.Right, none,
                           figure: true), subtotalRow, 1 + i * 2));
            ReportTable.Children.Add(Place(
                ReportCell(SubtotalRate(w, v, grades.Select(g => rate(g, sizes[i])),
                                        ReportShowingZeros),
                           true, TextAlignment.Right, none, figure: true, secondary: true),
                subtotalRow, 2 + i * 2));
        }

        // The grand total sits under the first size's own pair, which is where the sheet prints it.
        ReportTable.Children.Add(Place(
            ReportCell("TOTAL", true, TextAlignment.Right, none), totalRow, 0));
        ReportTable.Children.Add(Place(
            ReportCell(grandWeight.ToString("N2"), true, TextAlignment.Right, none,
                       figure: true), totalRow, 1));
        ReportTable.Children.Add(Place(
            ReportCell(grandWeight == 0m ? ReportFigure(0m, ReportShowingZeros, "N0")
                                         : (grandValue / grandWeight).ToString("N0"),
                       true, TextAlignment.Right, none, figure: true, secondary: true), totalRow, 2));

        // TOTAL STOCK = SALES + MEMO STOCK + ON HAND (Dec 2026), for the grades and sieves shown.
        //
        // A memo's hold lowers On hand (v_stock_position takes it off balance_ct) and raises Memo
        // stock by the same carats, so Sales and Total do not move when a memo is made, edited or
        // deleted. Both are valued at the bucket's cost, so Total's value does not move either.
        //
        // On hand is what the table below adds up to -- except in Edit mode, where the table shows
        // the ledger: counted from that, carats on memo would be in On hand and in Memo stock both.
        //
        // Filtered on the SAME grade and sieve lists the sheet was drawn from, so narrowing the
        // sieves narrows all three figures together.
        var shownGrades = grades.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shownSizes = sizes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sold = _sales
            .Where(m => shownGrades.Contains(m.GradeCode) && shownSizes.Contains(m.SizeCode))
            .ToList();
        decimal soldCt = sold.Sum(m => m.WeightCt);
        decimal soldValue = sold.Where(m => m.PricePerCt is not null).Sum(m => m.WeightCt * m.PricePerCt!.Value);
        decimal pricedCt = sold.Where(m => m.PricePerCt is not null).Sum(m => m.WeightCt);

        // SALES = THE SALES REPORT (Dec 2026, on request): every posted sales line, whatever sizes
        // and grades the sheet shows -- carats are Selection ct, value is the final Amount (after
        // Less 1 / Less 2 and broker), and Avg rate is Amount / Selection, as the Sales report
        // works it out for "All time". The movements above are only the fallback if those lines
        // could not be read.
        if (_saleLines is { } lines)
        {
            soldCt = pricedCt = lines.Sum(l => l.SelectionCt);
            soldValue = lines.Sum(l => l.Amount);
        }
        static string Avg(decimal value, decimal ct) => ct == 0m ? "—" : $"{Money.Exact(Math.Round(value / ct, 2))} / ct";

        var onSheet = everyGrade.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (handCt, handValue, memoCt, memoValue) = OnHandAndMemo(
            _reportRows.Where(r => onSheet.Contains(r.GradeCode) && shownSizes.Contains(r.SizeCode)),
            _memoHeld ?? [], rate);

        ReportOnHandValue.Text = Money.Exact(Math.Round(handValue, 2));
        ReportSalesValue.Text = Money.Exact(Math.Round(soldValue, 2));
        ReportOnHand.Text = $"{handCt:N2} ct";
        ReportSales.Text = $"{soldCt:N2} ct";
        ReportOnHandAvg.Text = Avg(handValue, handCt);
        ReportSalesAvg.Text = Avg(soldValue, pricedCt);
        if (_memoHeld is null)
        {
            // Not read: a dash, not a figure that is short by whatever is out on memo.
            ReportMemo.Text = ReportMemoValue.Text = ReportMemoAvg.Text = "—";
        }
        else
        {
            ReportMemo.Text = $"{memoCt:N2} ct";
            ReportMemoValue.Text = Money.Exact(Math.Round(memoValue, 2));
            ReportMemoAvg.Text = Avg(memoValue, memoCt);
        }
        if (_addedStock is null)
            ReportOnPaper.Text = ReportOnPaperValue.Text = ReportOnPaperAvg.Text = "—";
        else
        {
            var (paperCt, paperValue) = OnPaper(_addedStock, onSheet, shownSizes, rate);
            ReportOnPaper.Text = $"{paperCt:N2} ct";
            ReportOnPaperValue.Text = Money.Exact(Math.Round(paperValue, 2));
            ReportOnPaperAvg.Text = Avg(paperValue, paperCt);
        }
        ReportSalesNote.Text = soldCt == 0m ? "Nothing sold from these buckets"
                                            : "Carats sold to date";
        ReportBandScope.Text = $"{grades.Count} grade(s) × {sizes.Count} sieve(s)";

        ReportChip.Text = $"{grandWeight:N2} ct";
        ReportSubtitle.Text = $"{grades.Count} grade(s) × {sizes.Count} size(s) · "
                            + $"{string.Join(", ", sizes.Select(SizeLabel))} · as at {DateTime.Now:dd MMM yyyy}";
    }

    /// On paper stock: every carat put in -- each INTAKE (stock imports and Rough intake) and each
    /// manual increase -- with nothing taken off. Sales, memos, rejections, decreases, conversions and
    /// a cancelled sale's stock coming back are not counted, so a conversion is never counted twice.
    /// Valued at the price each carat came in at (the import's sheet rate, the intake or adjustment
    /// rate), NOT the bucket's average cost today: conversions move that average, and On paper must
    /// not change when nothing has been added. The bucket cost is only a fallback for an unpriced row.
    /// PURE.
    public static (decimal Ct, decimal Value) OnPaper(IEnumerable<VStockMovement> movements,
        ISet<string> grades, ISet<string> sizes, Func<string, string, decimal> rate)
    {
        decimal ct = 0m, value = 0m;
        foreach (var m in movements)
        {
            bool added = m.MovementType == Movement.INTAKE
                         || (m.MovementType == Movement.ADJUST && m.RefType == "manual" && m.WeightCt > 0m);
            if (!added || !grades.Contains(m.GradeCode) || !sizes.Contains(m.SizeCode)) continue;
            ct += m.WeightCt; value += m.WeightCt * (m.PricePerCt ?? rate(m.GradeCode, m.SizeCode));
        }
        return (ct, value);
    }

    /// On hand (available) and Memo stock over these buckets, in carats and at cost. PURE.
    public static (decimal HandCt, decimal HandValue, decimal MemoCt, decimal MemoValue) OnHandAndMemo(
        IEnumerable<VStockPosition> buckets, IReadOnlyDictionary<(long Grade, long Size), decimal> memoHeld,
        Func<string, string, decimal> rate)
    {
        decimal handCt = 0m, handValue = 0m, memoCt = 0m, memoValue = 0m;
        foreach (var b in buckets)
        {
            decimal cost = rate(b.GradeCode, b.SizeCode), memo = memoHeld.GetValueOrDefault((b.GradeId, b.SizeId));
            handCt += b.BalanceCt; handValue += b.BalanceCt * cost;
            memoCt += memo; memoValue += memo * cost;
        }
        return (handCt, handValue, memoCt, memoValue);
    }

    private void CopyUserId_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Profile user) return;

        try
        {
            Clipboard.SetText(user.Id.ToString());
            Say($"Account id for {user.FullName} copied", ok: true);
        }
        catch (Exception ex)
        {
            // The clipboard can be held by another process; that is not this app being broken.
            Say(ex.Message);
        }
    }

    /// Every setting the screen shows. Repo.ConfigAsync is unchanged.
    private List<SettingItem> _settings = [];

    private async void LoadSettings_Click(object sender, RoutedEventArgs e)
    {
        var config = await Read(Repo.ConfigAsync);
        if (config is null) return;

        // The page is also the app's refresh point for these values: this runs after every save,
        // so a new money_precision or low-stock threshold applies without a restart.
        Policy.Apply(config);

        // NO "OTHER" CARD, on request. stock_sheet_rates and stock_sheet_sizes are the two that
        // land there: they are written by the stock importer and read by the Stock report, and
        // neither is a policy anybody sets by hand — a semicolon-separated rate table in a text box
        // is a way to break the report, not a setting.
        //
        // DROPPED HERE, not just hidden in the card list, so the count in the chip, the cards and
        // the dirty count all describe the same set. The rows themselves are untouched in
        // app_config: the importer goes on writing them and the report goes on reading them.
        //
        // Worth knowing: this is also where a MIS-KEYED setting used to surface. A key the app does
        // not document no longer appears anywhere on this page.
        _settings = config.OrderBy(c => c.Key)
                          .Select(c => SettingItem.From(c.Key, c.Value))
                          .Where(x => x.Category != SettingItem.Other)
                          .ToList();

        SettingChip.Text = $"{_settings.Count:N0} setting{(_settings.Count == 1 ? "" : "s")}";
        SettingSubtitle.Text = "Policies and thresholds · owner only";
        ShowSettingCards();
    }

    /// <summary>
    /// Groups the settings into their cards. No query runs — the rows are already in memory.
    /// </summary>
    private void ShowSettingCards()
    {
        if (SettingCards is null) return;

        // A card with nothing in it is dropped rather than left as an empty frame.
        SettingCards.ItemsSource = SettingItem.Categories
            .Select(c => new
            {
                Title = c,
                Items = _settings.Where(x => x.Category == c).ToList(),
            })
            .Where(g => g.Items.Count > 0)
            .Select(g => new
            {
                g.Title,
                Caption = $"{g.Items.Count} setting{(g.Items.Count == 1 ? "" : "s")}",
                g.Items,
            })
            .ToList();

        SettingEmpty.Visibility = _settings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        ShowDirtyCount();
    }

    private void ShowDirtyCount()
    {
        if (SettingDirty is null) return;

        int dirty = _settings.Count(x => x.IsDirty);
        SettingDirty.Text = dirty == 0 ? "" : Plural(dirty, "unsaved change");
    }

    private void DiscardSettings_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _settings) item.Value = item.OriginalValue;
        ShowSettingCards();
        Say("Changes discarded", ok: true);
    }

    /// <summary>
    /// Scrolls a rejected setting into view and puts the caret in its box. The search box used to
    /// do this by filtering the page down to the offending row — which worked, but only because a
    /// search box happened to be there. Naming the row directly is what was actually meant, and it
    /// leaves the rest of the page visible so the user can see what else is unsaved.
    /// </summary>
    private void ScrollToSetting(SettingItem target)
    {
        // The rows live inside a nested ItemsControl per card, so the container has to be found by
        // DataContext rather than by index.
        var box = Descendants<TextBox>(SettingCards)
            .FirstOrDefault(b => ReferenceEquals(b.DataContext, target));
        if (box is null) return;

        box.BringIntoView();
        box.Focus();
        box.SelectAll();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) yield break;

        // Templates are expanded lazily, so a card that has never been scrolled to has no visual
        // children yet. Without this the search finds nothing and the caret goes nowhere.
        if (root is FrameworkElement fe) fe.UpdateLayout();

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) yield return hit;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    /// <summary>
    /// Writes every changed setting. Still one <c>Repo.SetConfigAsync(key, value)</c> per key —
    /// the same call the old select-a-row-and-save button made — just applied to whatever the user
    /// edited rather than to the single selected row.
    /// </summary>
    private async void SaveSetting_Click(object sender, RoutedEventArgs e)
    {
        var dirty = _settings.Where(x => x.IsDirty).ToList();
        if (dirty.Count == 0) { Refuse("Nothing has changed — edit a figure first"); return; }

        // Checked before anything is written. The box is plain text and every value used to go
        // through as typed, so "abc" could land in carat_precision — a setting every screen reads
        // and none can parse. Named per key, because "invalid" over a page of settings is useless.
        if (dirty.FirstOrDefault(x => x.Problem is not null) is { } bad)
        {
            Say($"{bad.Label}: {bad.Problem}");
            ScrollToSetting(bad);                // bring the offending row into view
            return;
        }

        var failures = new List<string>();
        using (Busy(SaveSettings, "Saving…", SaveSettings))
        {
            foreach (var item in dirty)
            {
                // Each key is its own write, so a refusal on one does not silently roll back the
                // others — the database is the authority on who may change what.
                if (await Repo.SetConfigAsync(item.Key, item.Value) is { } failure)
                    failures.Add($"{item.Key}: {failure}");
            }
        }

        if (failures.Count > 0)
        {
            Say(failures[0]);
            LoadSettings_Click(sender, e);       // show what actually landed
            return;
        }

        Say($"Saved {dirty.Count} setting{(dirty.Count == 1 ? "" : "s")}", ok: true);
        LoadSettings_Click(sender, e);
    }

    // ── Excel import ────────────────────────────────────────────────────────

    /// <summary>
    /// Validate the whole file, warn before replacing anything, then import — in that order, and
    /// never overlapping. Nothing is written until the file has passed every check and the user has
    /// said yes to losing the previous import, so a bad workbook cannot leave the database
    /// half-way between two datasets.
    /// </summary>
    /// <summary>
    /// The catalogue an import may resolve against: retired sieves taken out.
    ///
    /// Applied to the READ rather than to the alias map, because the same list also builds the
    /// code-to-id dictionary the write uses. Filtering only the map would let a sheet be parsed
    /// against one catalogue and posted against another — the exact mismatch the "read against the
    /// catalogue as it stands right now" note further down exists to prevent.
    ///
    /// A sheet still printing a retired column is not silently dropped: the heading resolves to
    /// nothing, so the reader's own checksum fails and names it. That refusal is the point.
    /// </summary>
    private static List<SizeBucket> ImportableSizes(List<SizeBucket> sizes) =>
        [.. sizes.Where(s => s.Active)];

    /// Menu icon in the top bar (Dec 2026): hides or shows the left menu.
    // ── Stock report: full screen (Dec 2026) ──────────────────────────────
    // The sheet alone: the top bar, side menu and the page's header, filters and totals are hidden,
    // and the window fills the screen. Whatever was showing before comes back exactly as it was.
    private List<(UIElement El, Visibility Was)>? _reportFullHidden;
    private (WindowState State, WindowStyle Style) _reportFullWindow;

    private void ReportFullScreen_Click(object sender, RoutedEventArgs e) => SetReportFullScreen(_reportFullHidden is null);

    private void SetReportFullScreen(bool on)
    {
        if (on == _reportFullHidden is not null) return;
        if (on)
        {
            var hide = new List<UIElement> { TopBar, ReportHeaderCard, ReportToolbar, ReportKpis };
            if (Tabs.Template.FindName("NavRail", Tabs) is UIElement rail) hide.Add(rail);
            _reportFullHidden = hide.Select(el => (el, el.Visibility)).ToList();
            foreach (var el in hide) el.Visibility = Visibility.Collapsed;
            ReportExitFullScreen.Visibility = Visibility.Visible;
            if (ReportScroll.Content is FrameworkElement sheet) sheet.VerticalAlignment = VerticalAlignment.Center;

            _reportFullWindow = (WindowState, WindowStyle);
            WindowStyle = WindowStyle.None;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;   // re-maximise so it covers the taskbar
            WindowState = WindowState.Maximized;
        }
        else
        {
            foreach (var (el, was) in _reportFullHidden!) el.Visibility = was;
            _reportFullHidden = null;
            ReportExitFullScreen.Visibility = Visibility.Collapsed;
            if (ReportScroll.Content is FrameworkElement sheet) sheet.VerticalAlignment = VerticalAlignment.Top;
            WindowStyle = _reportFullWindow.Style;
            WindowState = _reportFullWindow.State;
        }
    }

    private void MenuToggle_Click(object sender, RoutedEventArgs e)
    {
        if (Tabs.Template.FindName("NavRail", Tabs) is FrameworkElement rail)
            rail.Visibility = rail.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void ImportExcel_Click(object sender, RoutedEventArgs e)
    {
        _importedSales = null;          // the Sales entry reads the imported sales again (Nov 2026)
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose the sale workbook to import",
            Filter = "Excel workbook (*.xlsx)|*.xlsx",
            CheckFileExists = true,
        };
        if (picker.ShowDialog(this) != true) return;

        // Said before the file is read, not after a read fails somewhere in the middle.
        //
        // A sale workbook names buyers and brokers; sales_line needs their ids. A name that has no
        // row yet has no id, and only the database can create one — the last import made 12 buyers
        // and 8 brokers this way. So unlike stock, this cannot be validated, queued and applied
        // later: the payload would be missing the very ids it is built around. Inventing them
        // client-side would collide between machines and lose a buyer on reconnect.
        //
        // Fixing this properly means replace_imported_sales resolving names itself — a migration.
        // Until then, saying so plainly beats a generic transport error and a page that does
        // nothing, which is what this looked like.
        if (!Db.IsOnline)
        {
            AppDialog.Info(this,
                title: "No connection",
                headline: "Sales import needs a connection",
                subhead: System.IO.Path.GetFileName(picker.FileName),
                facts: [],
                listTitle: "Why this one cannot wait offline",
                bullets:
                [
                    "The workbook names buyers and brokers. The database has to create any that are "
                    + "new and hand back their ids before the invoices can reference them.",
                    "Stock import has no such need — grades and sizes already exist, so it can be "
                    + "saved offline and applied later.",
                ],
                note: "Nothing has been read or changed. Try again once the connection is back.");
            return;
        }

        ImportPlan? plan;
        List<Grade>? grades = null;
        List<SizeBucket>? sizes = null;

        // Read as a local function so the workbook can be parsed again against a catalogue that has
        // just gained a size, exactly as the two stock importers do.
        async Task<ImportPlan?> ReadWorkbookAsync()
        {
            using (Busy(ImportExcel, "Checking…", ImportExcel))
            {
                grades = await Read(Repo.GradesAsync);
                sizes = await Read(Repo.SizesAsync);
                if (grades is null || sizes is null) return null;
                sizes = ImportableSizes(sizes);

                // Grades carry aliases for the spellings the legacy workbooks use ("II" → "NO II").
                // Sizes need no stored aliases: their variants are notation (MDM-004), so a rule covers
                // every catalogue code without anything to seed or maintain.
                var gradeMap = SaleFileImport.AliasMap(grades.Select(g => (g.Code, g.Aliases)));
                var sizeMap = SaleFileImport.SizeAliasMap(sizes.Select(s => s.Code));

                // Parsing a large sheet is CPU work; off the UI thread so the window stays alive.
                return await Task.Run(() => SaleFileImport.Plan(picker.FileName, gradeMap, sizeMap));
            }
        }

        plan = await ReadWorkbookAsync();
        if (plan is null) return;

        // A grade the workbook names and the catalogue lacks. Same offer the two stock importers
        // make, and for the same reason -- and offered BEFORE the sizes, because a file naming both
        // should ask once for each rather than sending the user round the loop twice.
        if (plan.UnknownGrades.Count > 0)
        {
            if (!await AddMissingGradesAsync(plan.UnknownGrades,
                                             System.IO.Path.GetFileName(picker.FileName), ImportExcel,
                [
                    ("Read correctly", $"{plan.LineCount:N0} line(s) on {plan.Invoices.Count:N0} invoice(s)"),
                    (plan.UnknownGrades.Count == 1 ? "The name" : "The names",
                        string.Join(", ", plan.UnknownGrades.Take(4))),
                    ("Rows affected", $"{plan.SkippedRows:N0} skipped"),
                ]))
            {
                Say("Import cancelled — a grade in the workbook is not in the catalogue");
                return;
            }

            plan = await ReadWorkbookAsync();
            if (plan is null) return;
        }

        // Same rule as the stock workbook: an unknown sieve is a skipped row here, not a failed
        // file, so refusing to add it has to stop the import explicitly. An invoice imported with
        // its size rows dropped is a sale whose weight no longer matches the paper.
        if (plan.UnknownSizes.Count > 0)
        {
            if (!await AddMissingSizesAsync(plan.UnknownSizes,
                                            System.IO.Path.GetFileName(picker.FileName), ImportExcel))
            {
                Say("Import cancelled — a sieve size in the workbook is not in the catalogue");
                return;
            }

            plan = await ReadWorkbookAsync();
            if (plan is null) return;
        }

        // 1-3 · nothing missing, or stop and say exactly what.
        if (!plan.IsValid)
        {
            ImportStatus.Text = "";
            MessageBox.Show(this, SaleFileImport.ProblemText(plan), "Cannot import this file",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            Say($"Import cancelled · {plan.Problems.Count} problem(s) in the file");
            return;
        }

        // 4-5 · existing data is destroyed, so say so plainly and get a yes first.
        var existing = await Read(Repo.ImportedInvoiceIdsAsync);
        if (existing is null) return;

        // WHAT THE SHELF CANNOT COVER, read before the question is asked rather than reported after
        // it has been answered.
        //
        // A failed read is not fatal here. The import is then no worse off than it was before this
        // check existed -- it goes ahead and reports the shortfall afterwards, as it always did --
        // and refusing an import outright because a second read failed would be a worse trade.
        var position = await Read(Repo.StockAsync);
        var salesMoves = position is null ? null : await Read(Repo.ImportedSalesMovementsAsync);
        var migLines = salesMoves is null ? null : await Read(Repo.ImportedSaleLinesAsync);

        var shortfalls = position is null || salesMoves is null || migLines is null
            ? null
            : ShortfallLines(plan, position, salesMoves, migLines, existing);

        if (!ConfirmImport(plan, picker.FileName, existing.Count, shortfalls))
        { Say("Import cancelled", neutral: true); return; }

        // 6-9 · clear the old, write the new, report what landed.
        // The whole window is disabled behind this, so a second import cannot be started and no
        // screen can read the tables while they are half-replaced. try/finally, because a network
        // failure must still give the app back.
        ImportResult? result;
        var progressDialog = AppProgressDialog.Start(this, "Importing data, please wait…");
        try
        {
            result = await Read(() => SaleImporter.RunAsync(plan, progressDialog.Progress));
        }
        finally
        {
            progressDialog.Finish();
        }

        ImportStatus.Text = "";
        // Read() has already put the database's own reason on the status bar; this line used to
        // overwrite it with a generic one, leaving "Grade 1MB does not use size -2" unseen.
        if (result is null) { Say($"Import failed — nothing was written. {_lastFailure}"); return; }

        var notes = ImportNotes(plan, result);

        AppDialog.Info(this,
            title: "Import complete",
            headline: "Import complete",
            subhead: $"{System.IO.Path.GetFileName(picker.FileName)} · "
                     + $"{plan.FirstDate:dd MMM yyyy} — {plan.LastDate:dd MMM yyyy}",
            facts:
            [
                ("Invoices imported", $"{result.Invoices:N0}"),
                ("Lines imported", $"{result.Lines:N0}"),
                ("Receipts imported", $"{result.Receipts:N0}"),
                ("Previous invoices replaced", $"{result.DeletedInvoices:N0}"),
                // 0049. Every imported sale takes its carats out, as one typed into the app does.
                // Reported plainly, because a sales import changing the stock position is the last
                // thing that should come as a surprise.
                ("Stock taken out", result.StockLines == 0
                    ? "nothing — no line on this sheet moved any weight"
                    : $"{result.StockLines:N0} line(s)"),
                // 0050. The WEIGHT beside the count. A line count says how much of the sheet moved
                // stock; it does not say how much stock moved, and on an import of this size that
                // is the figure worth reading before the Stock page is opened.
                ("Carats taken out", $"{result.StockCt:N4} ct"),
            ],
            listTitle: notes.Count == 0 ? null : "Worth knowing",
            bullets: notes,
            note: notes.Count == 0 ? "Every row in the workbook was imported." : null);
        // The import creates buyers for names the database did not have. Without this the Sales
        // entry picker and the dashboard's buyer filter keep the list loaded at startup, so a buyer
        // that now owns invoices cannot be chosen until the app is restarted.
        await LoadPartiesAsync();
        if (SalesEntryTab.IsSelected) _ = LoadImportedSalesAsync();   // Import on Sales entry (Dec 2026)

        Say($"Imported {result.Invoices:N0} invoices · {result.Lines:N0} lines · " +
            $"{result.Receipts:N0} receipts", ok: true, popup: false);   // the import dialog said it
    }

    /// <summary>
    /// The "this destroys what is there" dialog. Skipped rows are named before the user commits,
    /// never after — silently importing 1,369 of 1,437 rows and reporting only the good news is
    /// how a migration loses data unnoticed.
    /// </summary>
    // ── Stock import ────────────────────────────────────────────────────────
    // Deliberately its own handler rather than a branch inside the sales one. They read different
    // sheets, map different columns and replace different tables; the only thing they share is the
    // shape of the flow — check, confirm, write, report.

    /// The stock imports live on the Stock page (Dec 2026): it is reloaded once one has finished.
    private async void ImportStock_Click(object sender, RoutedEventArgs e)
    {
        await ImportStockAsync();
        LoadStock_Click(sender, e);
    }

    private async void ImportStockPdf_Click(object sender, RoutedEventArgs e)
    {
        await ImportStockPdfAsync();
        LoadStock_Click(sender, e);
    }

    private async Task ImportStockAsync()
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose the stock workbook to import",
            Filter = "Excel workbook (*.xlsx)|*.xlsx",
            CheckFileExists = true,
        };
        if (picker.ShowDialog(this) != true) return;

        StockImportPlan? plan;
        List<Grade>? grades = null;
        List<SizeBucket>? sizes = null;

        // A local function, not a straight-line block, so the workbook can be read a SECOND time
        // against a catalogue that has just gained a size. Same shape as the PDF importer above:
        // a plan read against one catalogue must never be imported against another.
        async Task<StockImportPlan?> ReadWorkbookAsync()
        {
            using (Busy(ImportStock, "Checking…", ImportStock))
            {
                // Offline, fall back to the catalogue already in memory — it was loaded at sign-in and
                // grades and sizes do not change while a connection is down. Without this the handler
                // returned here on the failed read and never reached the offline branch below, so
                // picking a file simply did nothing: no dialog, no queue, no explanation.
                if (Db.IsOnline)
                {
                    grades = await Read(Repo.GradesAsync);
                    sizes = await Read(Repo.SizesAsync);
                }
                else
                {
                    grades = [.. Catalogue.Grades];
                    sizes = [.. Catalogue.ActiveSizes];
                }

                if (grades is null || sizes is null) return null;
                sizes = ImportableSizes(sizes);

                // Never signed in online this session, so there is no cached catalogue to validate
                // against. Saying so beats validating every row against an empty list and reporting
                // that the workbook names grades the catalogue does not have.
                if (grades.Count == 0 || sizes.Count == 0)
                {
                    Say("The catalogue has not loaded yet — connect once before importing offline");
                    return null;
                }

                // Grade aliases are the same ones the sale import uses. Sizes need their own map: the
                // stock sheet writes them bare ("6.5", "11") where the sale file signs them.
                var gradeMap = SaleFileImport.AliasMap(grades.Select(g => (g.Code, g.Aliases)));
                var sizeMap = StockFileImport.SizeMap(sizes.Select(s => s.Code));

                return await Task.Run(() => StockFileImport.Plan(picker.FileName, gradeMap, sizeMap));
            }
        }

        plan = await ReadWorkbookAsync();
        if (plan is null) return;

        // A grade the workbook names and the catalogue lacks. Same offer the printed sheet gets,
        // and for the same reason: the office adds a grade when the office adds a grade, and a
        // workbook naming one is a catalogue that has not caught up rather than a bad file.
        if (plan.Problems.Count == 1 && plan.UnplacedRows > 0
            && await AddMissingGradesAsync(plan, System.IO.Path.GetFileName(picker.FileName),
                                           ImportStock))
        {
            plan = await ReadWorkbookAsync();
            if (plan is null) return;
        }

        // A sieve size the workbook names and the catalogue lacks. Unlike the PDF reader, this one
        // does NOT invalidate the plan over it -- the row is an exception and the rest of the file
        // still imports -- so saying no has to stop the import HERE. Letting it run would post a
        // stock position with a whole sieve silently missing from it, which is worse than no import.
        if (plan.UnknownSizes.Count > 0)
        {
            if (!await AddMissingSizesAsync(plan.UnknownSizes,
                                            System.IO.Path.GetFileName(picker.FileName), ImportStock))
            {
                Say("Stock import cancelled — a sieve size in the workbook is not in the catalogue");
                return;
            }

            plan = await ReadWorkbookAsync();
            if (plan is null) return;
        }

        if (!plan.IsValid)
        {
            ImportStatus.Text = "";
            MessageBox.Show(this, "This file cannot be imported:\n\n" + StockFileImport.ProblemText(plan),
                "Cannot import this file", MessageBoxButton.OK, MessageBoxImage.Warning);
            Say($"Stock import cancelled · {plan.Problems.Count} problem(s) in the file");
            return;
        }

        // The workbook carries no date anywhere — not one cell uses a date format — so the snapshot
        // date has to be asked for. Defaulting it silently would stamp today onto a January count.
        var answer = AppFormDialog.Show(this, "Stock date", "What date is this stock position?",
            "The workbook holds no date of its own, so the parcels need one.",
            [new FormFieldSpec("Date (dd-MM-yyyy)", DateTime.Today.ToString("dd-MM-yyyy"))],
            v => ParseStockDate(v[0]) is null ? "Enter a date as dd-MM-yyyy." : null,
            "Continue");
        if (answer is null) { Say("Stock import cancelled"); return; }
        if (ParseStockDate(answer[0]) is not { } asAt) { Say("Stock import cancelled"); return; }

        // Offline: everything up to here worked from the catalogue already in memory, so the file
        // is fully validated and only the write is impossible. Park it rather than refuse it —
        // refusing means the count is re-keyed later from a workbook nobody can find.
        var existing = Db.IsOnline ? await Read(Repo.ImportedStockIdsAsync) : null;
        if (existing is null && Db.IsOnline) return;

        var gradeIds = grades.ToDictionary(g => g.Code, g => g.GradeId, StringComparer.Ordinal);
        var sizeIds = sizes.ToDictionary(s => s.Code, s => s.SizeId, StringComparer.Ordinal);

        if (existing is null)
        {
            await QueueStockImportAsync(plan, picker.FileName, asAt, gradeIds, sizeIds);
            return;
        }

        // ── REPLACE, OR ADD TO WHAT IS THERE ──────────────────────────────────
        //
        // On request: the old data is no longer removed just because a workbook was imported. The
        // question is asked with the SAME dialog the printed sheet uses -- it is the same question,
        // and two wordings of it would eventually mean two different things.
        //
        // A workbook used to be treated as a full count that could only replace. It still can; it
        // is simply no longer made to.
        bool replace = true;

        // Null means the list could not be read, which before 0027 is what happens: the view does
        // not exist. There is nothing to name and nothing to add to on such a database --
        // import_stock only replaces there, and ImportStockAsync falls back to
        // replace_imported_stock -- so offering a choice it cannot honour would be a lie. The
        // old replace-only confirmation stands on it, exactly as it did.
        //
        // The "!" is about the GENERIC, not the value: Read<T> is constrained to a non-nullable
        // reference type and this is the one repo call that answers null on purpose.
        var batches = await Read<List<VStockImportBatch>>(
            async () => (await Repo.StockImportBatchesAsync())!);

        if (batches is null)
        {
            if (!ConfirmStockImport(plan, picker.FileName, existing.Count, asAt))
            { Say("Stock import cancelled"); return; }
        }
        else
        {
            var choice = AskReplaceOrAdd(plan, System.IO.Path.GetFileName(picker.FileName),
                                         asAt, batches);
            if (choice == AppDialog.Answer.Cancel) { Say("Stock import cancelled"); return; }
            replace = choice == AppDialog.Answer.Primary;
        }

        StockImportResult? result;
        var progressDialog = AppProgressDialog.Start(
            this, replace ? "Importing stock, please wait…" : "Adding to the stock, please wait…");
        try
        {
            result = await Read(() => Repo.ImportStockAsync(plan.Rows, asAt, gradeIds, sizeIds,
                                                            progressDialog.Progress,
                                                            new Repo.StockImportMode(replace, Guid.NewGuid(), "excel")));
        }
        finally
        {
            progressDialog.Finish();
        }

        ImportStatus.Text = "";
        if (result is null)
        {
            // The database's own words, in full. A refusal can name several buckets and the reason
            // for each; the bar alone showed the first line and cut the rest.
            ShowWriteRefusal(replace ? "The stock could not be replaced"
                                     : "The stock could not be added to",
                             System.IO.Path.GetFileName(picker.FileName));
            return;
        }

        List<string> notes = [];
        if (plan.SkippedRows > 0)
            notes.AddRange(StockFileImport.ExceptionText(plan)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimStart(' ', '•').Trim()));

        // "Carats" and "Stock value" used to be the labels on these two figures, and they are not
        // the position — they are the sum of what the FILE held. A replace deletes only movements
        // with ref_type = 'stock_import' (0018), so hand intakes, sales, rejections and conversions
        // all survive it. On any database that has traded, this dialog and the Stock page therefore
        // disagree, and the dialog was the one being read as the answer.
        //
        // Both numbers are now shown side by side, each named. Showing only the workbook's invited
        // the misreading; showing only the position would hide whether the file landed. Together
        // they answer the two different questions a user actually has, and the gap between them is
        // the trading that happened since — which is information, not a discrepancy.
        bool everythingLanded = notes.Count == 0;

        var position = await CurrentStockAsync();

        // Grouped as two blocks: what the FILE held, then what the LEDGER now holds. The counts sit
        // beside their own carats so "62" and "63" are read as answers to two different questions
        // rather than as a discrepancy. result.Parcels is the count the database confirmed writing
        // (ImportStockAsync throws if it differs from the rows sent), so it is both "what the
        // workbook held" and "what landed" — one number, not two.
        List<(string, string)> facts =
        [
            ("Buckets in this workbook", $"{result.Parcels:N0}"),
            ("Carats in this workbook", $"{result.TotalCarats:N4}"),
            ("Value in this workbook", Money.Short(result.TotalValue)),
        ];

        // Read back, not recomputed: the same v_stock_position the Stock page reads, so the two
        // screens cannot drift. Omitted rather than guessed if the read fails — the import itself
        // has already committed and must not be reported as failed over a follow-up query.
        if (position is { } p)
        {
            facts.Add(("Current stock buckets", $"{p.Buckets:N0}"));
            facts.Add(("Current stock position", $"{p.Carats:N4} ct"));
            facts.Add(("Current stock value", Money.Short(p.Value)));
        }

        // What happened to what was already imported. It is a choice now, so it is reported rather
        // than assumed.
        facts.Add(replace
            ? ("Previous parcels replaced", $"{result.ReplacedParcels:N0}")
            : ("Previous imports", "kept — this workbook was added to them"));

        if (position is { } q)
        {
            int bucketGap = q.Buckets - result.Parcels;
            decimal caratGap = q.Carats - result.TotalCarats;

            // One sentence covering whichever of the two actually differs, rather than two notes
            // saying the same thing about the same cause.
            List<string> differs = [];
            if (bucketGap != 0) differs.Add($"{Math.Abs(bucketGap):N0} bucket(s)");
            if (Math.Abs(caratGap) >= 0.0001m) differs.Add($"{caratGap:+#,##0.0000;-#,##0.0000} ct");

            if (differs.Count > 0)
                notes.Add($"Current stock differs from this workbook by {string.Join(" and ", differs)}. "
                        + "The difference is caused by hand intakes, sales, conversions, or stock "
                        + "adjustments recorded after the import.");
        }

        notes.Add(replace
            ? "Only previously imported parcels were replaced. Hand intakes, sales and "
            + "adjustments are untouched."
            : "Nothing was deleted. This workbook was added to the stock already imported, and "
            + "hand intakes, sales and adjustments are untouched.");

        AppDialog.Info(this,
            title: replace ? "Stock import complete" : "Stock added",
            headline: replace ? "Stock import complete" : "Stock added to what was there",
            subhead: $"{System.IO.Path.GetFileName(picker.FileName)} · as at {asAt:dd MMM yyyy}",
            facts: facts,
            listTitle: "Worth knowing",
            bullets: notes,
            // Kept: this line prints only when UnplacedRows and SkippedRows are both zero, which is
            // the one assurance the dialog gives that no holding was quietly dropped.
            note: everythingLanded ? "Every holding in the workbook was imported." : null);

        // Same reason as the sale import: the catalogue on screen predates the write.
        await LoadPartiesAsync();

        Say($"{(replace ? "Stock imported" : "Stock added")} · {result.Parcels:N0} parcel(s), "
            + $"{result.TotalCarats:N2} ct", ok: true, popup: false);   // the import dialog said it
    }

    // ── Stock import · the printed sheet ────────────────────────────────────────
    //
    // Same destination as the workbook importer, and deliberately the same plumbing: the PDF reader
    // hands back a StockImportPlan of StockRows, which is exactly what StockFileImport produces, so
    // the validation, the confirmation, the write and the report afterwards are all the existing
    // ones. The only genuinely new decisions are what a print says (PdfStockImport) and whether this
    // sheet REPLACES the imported position or ADDS to it.
    //
    // That second question is asked by BOTH importers now, through the same AskReplaceOrAdd dialog.
    // A workbook is usually a full count and a printed sheet is often one parcel lot, but which of
    // the two a given file is turns out to be the office's answer rather than the file format's --
    // so neither importer decides it any more.

    private async Task ImportStockPdfAsync()
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose the printed stock sheet to import",
            Filter = "Stock sheet (*.pdf)|*.pdf",
            CheckFileExists = true,
        };
        if (picker.ShowDialog(this) != true) return;

        // OFFLINE, THIS QUEUES A REPLACE — and only a replace.
        //
        // It used to refuse outright. The reason was never the PDF: a queued replace can be checked
        // against a fingerprint before it replays (0018), and a queued APPEND cannot — replaying one
        // after somebody else has imported would add a second copy of the same carats, with no way
        // to tell that apart from a genuine second lot. So the append is what cannot wait, not the
        // sheet, and refusing the whole button over it stopped a count being taken on a laptop with
        // no signal.
        //
        // The replace-or-add question is therefore SKIPPED while offline rather than asked and
        // ignored. Asking it and then quietly queueing a replace either way would be worse than not
        // asking: the answer would look honoured and would not be.

        // The catalogue this sheet was read against. Held outside the reader because the import
        // needs the same one to turn codes into ids — a sheet read against a catalogue that has
        // since gained a grade would look up an id that was not there when it was parsed.
        List<Grade>? grades = null;
        List<SizeBucket>? sizes = null;

        // Read against the catalogue as it stands right now. Called twice when grades are added in
        // between, because the second read has to see them.
        async Task<StockImportPlan?> ReadSheetAsync()
        {
            using (Busy(ImportStockPdf, "Reading…", ImportStockPdf))
            {
                // Offline, the catalogue already in memory: it was loaded at sign-in, and grades and
                // sizes do not change while a connection is down. Same fallback the workbook path
                // uses, for the same reason — without it the read fails and the button appears to do
                // nothing at all.
                if (Db.IsOnline)
                {
                    grades = await Read(Repo.GradesAsync);
                    sizes = await Read(Repo.SizesAsync);
                }
                else
                {
                    grades = [.. Catalogue.Grades];
                    sizes = [.. Catalogue.ActiveSizes];
                }

                if (grades is null || sizes is null) return null;
                sizes = ImportableSizes(sizes);

                // Never signed in online this session, so there is no cached catalogue to read the
                // sheet against. Saying so beats reporting that every grade on it is unknown.
                if (grades.Count == 0 || sizes.Count == 0)
                {
                    Say("The catalogue has not loaded yet — connect once before importing offline");
                    return null;
                }

                var gradeLabels = PdfGradeLabelMap(grades);
                var sizeLabels = PdfSizeLabelMap(sizes.Select(s => s.Code));

                return await Task.Run(() => PdfStockFile.Plan(picker.FileName, gradeLabels, sizeLabels));
            }
        }

        var plan = await ReadSheetAsync();
        if (plan is null) return;

        // A sheet whose ONLY fault is a name the catalogue has never seen is not a bad sheet — it
        // is a catalogue that has not caught up. The office adds a grade when the office adds a
        // grade, and three sheets in a row have now needed one. Offering it here is the difference
        // between a stock count that loads and a stock count that waits on a developer.
        //
        // The refusal itself stays exactly as strict: nothing is created until the names are on
        // screen and somebody has agreed to them.
        //
        // Only while connected: adding a grade is a WRITE, and offering to make one that cannot be
        // made would end in a transport error over a dialog that had already said yes. Offline the
        // sheet simply fails validation below and names what it could not place, which is the truth.
        if (Db.IsOnline
            && plan.Problems.Count == 1 && plan.UnplacedRows > 0
            && await AddMissingGradesAsync(plan, System.IO.Path.GetFileName(picker.FileName),
                                          ImportStockPdf))
        {
            plan = await ReadSheetAsync();
            if (plan is null) return;
        }

        // A column headed with a sieve size the catalogue has never seen. Same reasoning as the
        // grades above, and the same shape: shown first, created only on a yes.
        //
        // NOT created silently, though the database function would allow it. The heading that
        // started this work — "1/6" where another copy of the same sheet said "14+" — was a
        // RELABELLED column, not a new sieve. Creating it unasked would have split one position
        // across two buckets and reported success.
        // Saying no deliberately falls through rather than returning: the plan is already invalid
        // (UnknownSizes is only ever populated by a FAILED checksum), so the branch below names the
        // heading and both totals. A bare "cancelled" would throw that explanation away.
        // Connected only, as the grades above: creating a sieve size is a write.
        if (Db.IsOnline && plan.UnknownSizes.Count > 0
            && await AddMissingSizesAsync(plan.UnknownSizes,
                                          System.IO.Path.GetFileName(picker.FileName), ImportStockPdf))
        {
            plan = await ReadSheetAsync();
            if (plan is null) return;
        }

        if (!plan.IsValid)
        {
            ImportStatus.Text = "";
            // Named, because the usual cause is the wrong file: a folder of invoices, receipts and
            // reports with two stock sheets in it. "This sheet cannot be imported" over a dialog
            // that never says WHICH left nothing to check against.
            string name = System.IO.Path.GetFileName(picker.FileName);
            MessageBox.Show(this, $"{name} cannot be imported:\n\n" + PdfStockFile.ProblemText(plan),
                "Cannot import this sheet", MessageBoxButton.OK, MessageBoxImage.Warning);
            Say($"Stock import cancelled · {name}");
            return;
        }

        // Every figure, shown back before anything is written. The reader reconciles to the sheet's
        // own printed totals, but reconciling to the wrong sheet is still the wrong sheet.
        if (!PdfStockPreview.Confirm(this, plan, System.IO.Path.GetFileName(picker.FileName),
                                     SizeLabel))
        { Say("Stock import cancelled"); return; }

        // The print carries no date either — the same reason the workbook is asked.
        var answer = AppFormDialog.Show(this, "Stock date", "What date is this stock position?",
            "The sheet holds no date of its own, so the parcels need one.",
            [new FormFieldSpec("Date (dd-MM-yyyy)", DateTime.Today.ToString("dd-MM-yyyy"))],
            v => ParseStockDate(v[0]) is null ? "Enter a date as dd-MM-yyyy." : null,
            "Continue");
        if (answer is null) { Say("Stock import cancelled"); return; }
        if (ParseStockDate(answer[0]) is not { } asAt) { Say("Stock import cancelled"); return; }

        // Offline: the sheet is read, reconciled to its own printed totals, shown back and dated, so
        // everything except the write has already happened. Parked as a REPLACE — the only shape the
        // outbox can guard — rather than refused, so a count taken away from a connection is not a
        // count re-keyed later from a sheet nobody can find.
        //
        // Deliberately BEFORE the batch read below: that read asks the server what is already
        // imported, which offline it cannot answer, and the replace-or-add dialog it feeds cannot be
        // honoured from a queue anyway.
        if (!Db.IsOnline)
        {
            await QueueStockImportAsync(plan, picker.FileName, asAt,
                grades!.ToDictionary(g => g.Code, g => g.GradeId, StringComparer.Ordinal),
                sizes!.ToDictionary(s => s.Code, s => s.SizeId, StringComparer.Ordinal));
            return;
        }

        // Null means the list could not be read, which before 0027 is applied is what happens: the
        // view does not exist. Stopping here rather than carrying on is the whole point — the next
        // dialog offers to DELETE what is already imported, and it cannot honestly offer that
        // against a list it could not read. Treating the failure as "nothing is imported" showed
        // "Already imported: nothing" over a ledger holding 2,950 ct.
        // The "!" is about the GENERIC, not the value: Read<T> is constrained to a non-nullable
        // reference type, and this is the one repo call that answers null on purpose. The null
        // still comes through — Read returns what it was given — and is handled below.
        var batches = await Read<List<VStockImportBatch>>(
            async () => (await Repo.StockImportBatchesAsync())!);
        if (batches is null)
        {
            AppDialog.Info(this,
                title: "Not available yet",
                headline: "This database cannot record stock imports in batches yet",
                subhead: System.IO.Path.GetFileName(picker.FileName),
                facts: [("Sheet read", $"{plan.Rows.Count:N0} holding(s), {plan.TotalCarats:N4} ct")],
                listTitle: "What to do",
                bullets:
                [
                    "Apply migration 0027 (supabase/migrations/0027_stock_import_batches.sql).",
                    "Then import this sheet again — it has already been read and checked, so nothing "
                        + "about it needs redoing.",
                ],
                note: "Nothing was written. The stock position is exactly as it was.");
            Say("Stock import cancelled — migration 0027 has not been applied", popup: false);
            return;
        }

        var choice = AskReplaceOrAdd(plan, System.IO.Path.GetFileName(picker.FileName), asAt, batches);
        if (choice == AppDialog.Answer.Cancel) { Say("Stock import cancelled"); return; }

        bool replace = choice == AppDialog.Answer.Primary;

        // Unreachable: a plan exists only if both reads succeeded. Stated so the compiler sees it.
        if (grades is null || sizes is null) return;

        var gradeIds = grades.ToDictionary(g => g.Code, g => g.GradeId, StringComparer.Ordinal);
        var sizeIds = sizes.ToDictionary(s => s.Code, s => s.SizeId, StringComparer.Ordinal);

        StockImportResult? result;
        var progressDialog = AppProgressDialog.Start(this, "Importing the stock sheet, please wait…");
        try
        {
            result = await Read(() => Repo.ImportStockAsync(plan.Rows, asAt, gradeIds, sizeIds,
                                                            progressDialog.Progress,
                                                            new Repo.StockImportMode(replace, Guid.NewGuid(), "pdf")));
        }
        finally
        {
            progressDialog.Finish();
        }

        ImportStatus.Text = "";
        // No message of our OWN here -- Read() has already put the database's words in the bar, and
        // a generic "stock import failed" was overwriting them, leaving the user looking at a
        // failure with its reason deleted a moment earlier. What this adds is room: the bar holds
        // one line, and a refusal naming three buckets needs more than one.
        if (result is null)
        {
            ShowWriteRefusal("The stock could not be replaced",
                             System.IO.Path.GetFileName(picker.FileName));
            return;
        }

        await RememberSheetSizesAsync(plan);

        await ReportStockImportAsync(result, plan, System.IO.Path.GetFileName(picker.FileName),
                                     asAt, replace);
    }

    /// <summary>
    /// Records the sieve columns the sheet just imported carried, so the Stock report opens on the
    /// same columns the office is holding rather than on whatever happens to hold carats.
    ///
    /// Written AFTER the import has succeeded, and its own failure is swallowed: this is how the
    /// report chooses its default ticks, and a config table the user may not write is a reason for
    /// the report to fall back, never a reason to report a completed import as failed.
    /// </summary>
    private async Task RememberSheetSizesAsync(StockImportPlan plan)
    {
        if (plan.SizeOrder.Count == 0) return;

        // Held in memory FIRST, so this session shows the right columns whether or not the write
        // below is allowed. app_config is what carries the answer to the next session and to the
        // other desks; it is not what this one depends on.
        _reportSheetSizes = [.. plan.SizeOrder];
        _reportSheetRates = plan.PrintedRates.ToDictionary(r => (r.Key.GradeCode, r.Key.SizeCode),
                                                           r => r.Value);

        // Every tick discarded, including any the user set by hand. A sheet has just replaced the
        // position and the columns it carried are the answer now; keeping the last sheet's
        // selection would show the new stock through the old sheet's window.
        _reportSizeBoxes.Clear();

        try
        {
            await Repo.SetConfigAsync(StockSheetSizesKey, string.Join(",", plan.SizeOrder));
            await Repo.SetConfigAsync(StockSheetRatesKey, FormatSheetRates(plan.PrintedRates));
        }
        catch (Exception) { /* this desk is already right; the next one falls back to stock */ }
    }

    /// <summary>
    /// The one question a printed sheet raises that a workbook does not: does this count replace
    /// what is already imported, or stand beside it?
    ///
    /// Shown every time, and with what is currently imported listed by batch — the choice is
    /// between two real outcomes, and "replace" throws away carats somebody counted. Neither
    /// answer is the safe default, so neither is preselected by being the only button.
    /// </summary>
    /// <summary>
    /// Offers to add the grade names a sheet uses and the catalogue does not have. True when at
    /// least one was added, which means the sheet is worth reading again.
    ///
    /// Named as printed, deliberately. Nobody here knows what "MIX" or "FL" stands for, and a
    /// guessed display name is wrong on every screen for as long as the grade exists. Renaming one
    /// later is a single update; unpicking a wrong name that has been read as correct for a month
    /// is not.
    /// </summary>
    private Task<bool> AddMissingGradesAsync(StockImportPlan plan, string fileName,
                                             System.Windows.Controls.Button busyOn) =>
        AddMissingGradesAsync(plan.UnplacedLabels, fileName, busyOn,
        [
            ("Read correctly", $"{plan.Rows.Count:N0} line(s), {plan.TotalCarats:N2} ct"),
            (plan.UnplacedLabels.Count == 1 ? "Held by that grade" : "Held by those grades",
                $"{plan.UnplacedRows:N0} line(s), {plan.UnplacedCarats:N2} ct"),
            ("Sheet total", $"{plan.TotalCarats + plan.UnplacedCarats:N2} ct"),
        ]);

    /// <summary>
    /// Offers to create the grade names a file uses and the catalogue does not have.
    ///
    /// Shared by the printed sheet, the stock workbook and the sale workbook, because the answer is
    /// the same in all three: a name the catalogue has never seen is a catalogue that has not caught
    /// up, not a bad file. The office adds a grade when the office adds a grade.
    ///
    /// The name created is the one the FILE writes -- "1 BB", not "No. 1 Bottom Black". Existing
    /// grades are never touched or renamed; this only ever adds.
    /// </summary>
    private async Task<bool> AddMissingGradesAsync(IReadOnlyList<string> missing, string fileName,
                                                   System.Windows.Controls.Button busyOn,
                                                   IReadOnlyList<(string Label, string Value)> facts)
    {
        bool one = missing.Count == 1;

        // Worded and buttoned like the sieve-size offer next to it, because it is the same
        // question about the same catalogue and the office should not have to read two dialogs to
        // learn one thing. "New grade found" states the fact first; the question follows it.
        if (!AppDialog.Confirm(this,
                title: one ? "New grade found" : "New grades found",
                headline: one ? $"\"{missing[0]}\" — add this grade?"
                              : $"{missing.Count:N0} new grades on this sheet — add them?",
                subhead: fileName,
                facts: facts,
                emphasis: "Check the name against the paper before saying yes. A grade mistyped on "
                        + "the sheet becomes a second grade holding real stock, and the position "
                        + "then splits across two rows that are the same goods. Adding takes "
                        + "nothing away: the sheet is read again and you still see every figure "
                        + "before anything is imported.",
                listTitle: one ? "The name, exactly as the sheet prints it"
                               : "The names, exactly as the sheet prints them",
                bullets: missing,
                primaryText: "Yes",
                secondaryText: "No"))
            return false;

        var failures = new List<string>();
        using (Busy(busyOn, "Adding…", busyOn))
            foreach (string label in missing)
            {
                // The label as the SHEET prints it -- "1 BB", not "No. 1 Bottom Black". A grade
                // invented under a tidier name would not match the next sheet, which prints the
                // short form, and the office would be asked to add it a second time.
                var wrote = await Repo.AddGradeAsync(label);
                if (!wrote.Ok) failures.Add($"{label} — {wrote.Failure}");
            }

        if (failures.Count > 0)
        {
            AppDialog.Info(this,
                title: "Could not add the grade(s)",
                headline: "The catalogue was not changed",
                subhead: fileName,
                facts: [],
                listTitle: "What the database said",
                bullets: failures,
                note: "Nothing was imported and the stock position is exactly as it was. "
                    + "If this says the function does not exist, apply migration 0030 "
                    + "(supabase/migrations/0030_add_grade.sql).");
            return false;
        }

        // The catalogue moved, so the pickers built from it are stale — and the second read of the
        // sheet goes through Repo.GradesAsync anyway, which will now see the new rows.
        await ReloadCatalogueAsync();
        Say($"Added {missing.Count:N0} grade(s) · {string.Join(", ", missing)}");
        return true;
    }

    /// <summary>
    /// Offers to add the sieve sizes a sheet is headed with that the catalogue does not have. True
    /// when at least one was added, which means the sheet is worth reading again.
    ///
    /// The database decides what "does not have" means, not this dialog: add_size (0034) matches on
    /// the normalised sieve key, so answering yes to "6.5+" when "+6.5" already exists returns the
    /// existing row instead of creating a twin. That check cannot live here — the app would have to
    /// reimplement it and the two would drift.
    /// </summary>
    private async Task<bool> AddMissingSizesAsync(IReadOnlyList<UnknownSize> missing, string fileName,
                                                  System.Windows.Controls.Button busyOn)
    {
        bool one = missing.Count == 1;

        // A sieve the office retired is a different proposition from one nobody has ever seen, and
        // saying "has never been seen before" about a size somebody deliberately switched off last
        // week reads as the app having lost track. Retirement is not permanent -- a sheet turning
        // up next quarter with that column on it is a normal event -- so the offer is the same, but
        // it is honest about which act it is: this one brings a row back, keeping its id and its
        // history, rather than creating anything.
        bool anyRetired = missing.Any(m => Catalogue.IsRetiredSize(m.Label));
        bool allRetired = missing.All(m => Catalogue.IsRetiredSize(m.Label));

        if (!AppDialog.Confirm(this,
                title: one ? "A sieve size this file uses is not in the catalogue"
                           : "Sieve sizes this file uses are not in the catalogue",
                headline: (allRetired, one) switch
                {
                    (true, true) => $"\"{missing[0].Label}\" was retired and this file still uses it",
                    (true, false) => $"{missing.Count:N0} sieve sizes were retired and this file still uses them",
                    (false, true) => $"\"{missing[0].Label}\" has never been seen before",
                    (false, false) => $"{missing.Count:N0} sieve sizes have never been seen before",
                },
                subhead: fileName,
                facts: [.. missing.Select(m => (m.Label,
                    $"{m.Carats:N2} ct stands under it"
                    + (Catalogue.IsRetiredSize(m.Label) ? " · retired, would be brought back" : "")))],
                emphasis: anyRetired
                    ? "A retired sieve comes back as the SAME row, so its old stock and history stay "
                    + "attached and nothing is duplicated. Check the heading against the paper all "
                    + "the same: bringing one back means the desk can book new stock to it again."
                    : "Check it against the paper before saying yes. A size relabelled by "
                    + "mistake becomes a second size holding real stock, and the position "
                    + "then splits across two buckets that are the same sieve.",
                listTitle: null,
                bullets: null,
                primaryText: (allRetired, one) switch
                {
                    (true, true) => "Bring it back and carry on",
                    (true, false) => "Bring them back and carry on",
                    (false, true) => "Add it and carry on",
                    (false, false) => "Add them and carry on",
                },
                secondaryText: "Cancel"))
            return false;

        var failures = new List<string>();
        using (Busy(busyOn, allRetired ? "Restoring…" : "Adding…", busyOn))
            foreach (string label in missing.Select(m => m.Label))
            {
                // The LABEL is what the file printed and what the dialog showed; the CODE is
                // what gets stored. "'+18" is the first and must never be the second.
                var wrote = await Repo.AddSizeAsync(StockFileImport.CleanCode(label));
                if (!wrote.Ok) failures.Add($"{label} — {wrote.Failure}");
            }

        if (failures.Count > 0)
        {
            AppDialog.Info(this,
                title: "Could not add the size(s)",
                headline: "The catalogue was not changed",
                subhead: fileName,
                facts: [],
                listTitle: "What the database said",
                bullets: failures,
                note: "Nothing was imported and the stock position is exactly as it was. "
                    + "If this says the function does not exist, apply migration 0034; if it says the sieve "
                    + "is retired and cannot take new stock, apply 0036, which lets a retired one "
                    + "be brought back "
                    + "(supabase/migrations/0034_add_size.sql).");
            return false;
        }

        await ReloadCatalogueAsync();
        Say($"{(allRetired ? "Restored" : "Added")} {missing.Count:N0} size(s) · "
            + string.Join(", ", missing.Select(m => m.Label)));
        return true;
    }

    /// <summary>
    /// The upload already standing that this sheet is a copy of, or null.
    ///
    /// "The same file" is judged on what it HOLDS, not on its name: the same number of holdings,
    /// the same total carats and the same total value as a batch still in the ledger. A renamed
    /// copy is caught; a genuine recount, which never lands on all three to the paisa, is not.
    /// Compared at the precision v_stock_import_batch rounds to (4 dp carats, 2 dp value).
    /// Only batches still standing count -- one a later full count replaced is gone from the view.
    /// </summary>
    public static VStockImportBatch? DuplicateBatch(IReadOnlyList<StockRow> rows,
                                                    IEnumerable<VStockImportBatch> batches)
    {
        if (rows.Count == 0) return null;
        decimal carats = Math.Round(rows.Sum(r => r.WeightCt), 4);
        decimal value  = Math.Round(rows.Sum(r => r.WeightCt * r.PricePerCt), 2);
        return batches.FirstOrDefault(b => b.Parcels == rows.Count
                                        && Math.Round(b.Carats, 4) == carats
                                        && Math.Round(b.Value, 2) == value);
    }

    private AppDialog.Answer AskReplaceOrAdd(StockImportPlan plan, string fileName, DateOnly asAt,
                                             IReadOnlyList<VStockImportBatch> batches)
    {
        // ALREADY UPLOADED. Asked before replace-or-add, because "Add" on a copy doubles every
        // bucket in it -- the one import mistake that silently corrupts the position. Both
        // importers come through here, so neither can skip it. Cancel writes nothing.
        if (DuplicateBatch(plan.Rows, batches) is { } same)
        {
            AppDialog.Info(this,
                title: "Already uploaded",
                headline: "This stock file has already been uploaded",
                subhead: fileName,
                facts:
                [
                    ("This file", $"{plan.Rows.Count:N0} holding(s), {plan.TotalCarats:N4} ct"),
                    ("Already in stock", $"{same.Parcels:N0} holding(s), {same.Carats:N4} ct, "
                                         + $"{Money.Short(same.Value)}"),
                    ("Uploaded as at", $"{same.AsAt:dd MMM yyyy} · {same.Source.ToUpperInvariant()}"),
                ],
                listTitle: "What to do",
                bullets:
                [
                    "Nothing needs doing if this is the same count — it is already in the stock.",
                    "If the stock has changed, upload the corrected file instead.",
                ],
                note: "Nothing was written. The stock position is exactly as it was.");
            return AppDialog.Answer.Cancel;
        }

        decimal onHand = batches.Sum(b => b.Carats);

        List<(string, string)> facts =
        [
            ("This sheet", $"{plan.Rows.Count:N0} holding(s), {plan.TotalCarats:N4} ct"),
            ("As at", asAt.ToString("dd MMM yyyy")),
            ("Already imported", batches.Count == 0
                ? "nothing"
                : $"{batches.Count:N0} import(s), {onHand:N4} ct"),
        ];

        if (batches.Count > 0)
            facts.Add(("If both are kept", $"{onHand + plan.TotalCarats:N4} ct"));

        // Named, not counted: "2 imports" tells nobody which two, and the person choosing has to
        // recognise the one they are about to delete.
        List<string> bullets = batches
            .Take(6)
            .Select(b => $"{b.Source.ToUpperInvariant()} · {b.AsAt:dd MMM yyyy} · "
                       + $"{b.Parcels:N0} parcel(s), {b.Carats:N4} ct"
                       + (b.BatchId is null ? " · imported before batches were recorded" : ""))
            .ToList();
        if (batches.Count > 6) bullets.Add($"… and {batches.Count - 6:N0} more");

        return AppDialog.Choose(this,
            title: "Replace or add?",
            headline: "Replace the imported stock, or add this sheet to it?",
            subhead: fileName,
            facts: facts,
            emphasis: batches.Count == 0
                ? "Nothing has been imported yet, so both answers do the same thing here."
                : $"Removing the old data deletes {onHand:N4} ct of previously imported stock and "
                + "leaves only this sheet. Hand-entered intakes, sales, conversions and "
                + "adjustments are untouched either way.",
            listTitle: batches.Count == 0 ? null : "Currently imported",
            bullets: bullets,
            primaryText: "Remove old & import latest",
            tertiaryText: "Keep old & add latest",
            cancelText: "Cancel");
    }

    /// <summary>
    /// What an import landed, read back out of the ledger. Shared by both stock importers so the
    /// two cannot come to describe the same write differently.
    /// </summary>
    private async Task ReportStockImportAsync(StockImportResult result, StockImportPlan plan,
                                              string fileName, DateOnly asAt, bool replaced)
    {
        List<string> notes = [];
        if (plan.SkippedRows > 0)
            notes.AddRange(PdfStockFile.ProblemText(plan)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimStart(' ', '•').Trim()));

        var position = await CurrentStockAsync();

        List<(string, string)> facts =
        [
            ("Buckets in this sheet", $"{result.Parcels:N0}"),
            ("Carats in this sheet", $"{result.TotalCarats:N4}"),
            ("Value in this sheet", Money.Short(result.TotalValue)),
        ];

        if (position is { } p)
        {
            facts.Add(("Current stock buckets", $"{p.Buckets:N0}"));
            facts.Add(("Current stock position", $"{p.Carats:N4} ct"));
            facts.Add(("Current stock value", Money.Short(p.Value)));
        }

        facts.Add(("Previous parcels replaced", $"{result.ReplacedParcels:N0}"));
        // The id the database stamped, so this import can be found again in rough_intake.
        if (result.BatchId is { } id) facts.Add(("Import batch", id.ToString()[..8]));

        notes.Add(replaced
            ? "Everything previously imported was replaced by this sheet. Hand intakes, sales and "
              + "adjustments are untouched."
            : "This sheet was added to what was already imported; nothing was removed. Both imports "
              + "now count towards the position, and each is tagged with its own batch.");

        AppDialog.Info(this,
            title: "Stock import complete",
            headline: replaced ? "Stock replaced" : "Stock added",
            subhead: $"{fileName} · as at {asAt:dd MMM yyyy}",
            facts: facts,
            listTitle: "Worth knowing",
            bullets: notes,
            note: plan.SkippedRows == 0 ? "Every holding on the sheet was imported." : null);

        // Everything on screen predates the write. The Stock page and the Stock report are both
        // repainted rather than left to be refreshed by hand — an import that lands while the page
        // still shows the old position is exactly the confusion the breakdown card exists to end.
        // Only if they have been opened: _stock is empty until the page is first loaded, and
        // populating it here would leave the page looking loaded without its filters ever having run.
        await LoadPartiesAsync();
        if (_stock.Count > 0) LoadStock_Click(this, new RoutedEventArgs());
        if (_reportRows.Count > 0) await LoadStockReportAsync();

        Say($"Stock {(replaced ? "replaced" : "added")} · {result.Parcels:N0} parcel(s), "
          + $"{result.TotalCarats:N2} ct", ok: true, popup: false);   // the import dialog said it
    }

    /// <summary>
    /// The position as the ledger now holds it, for the import report. Reads v_stock_position —
    /// the same view the Stock page reads — so the figure in the dialog and the figure on the page
    /// cannot disagree. Null if the read fails: the import has already committed by this point,
    /// and a follow-up query that times out must not turn a successful import into an error.
    ///
    /// Buckets counts BalanceCt > 0, which is exactly what the page's "Buckets in stock" tile
    /// counts (StockKpiActive). Counting != 0 here instead would report a different 63 from the
    /// one on screen, which is the confusion this dialog exists to end.
    /// </summary>
    private static async Task<(int Buckets, decimal Carats, decimal Value)?> CurrentStockAsync()
    {
        try
        {
            var rows = await Repo.StockAsync();
            return (rows.Count(r => r.BalanceCt > 0),
                    rows.Sum(r => r.BalanceCt),
                    rows.Sum(r => r.StockValue));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// The workbook is Indian-dated and so is the app; the invariant forms are accepted too so a
    /// pasted ISO date is not rejected for being unambiguous.
    private static DateOnly? ParseStockDate(string text) =>
        DateOnly.TryParseExact(text.Trim(), ["dd-MM-yyyy", "d-M-yyyy", "dd/MM/yyyy", "yyyy-MM-dd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>
    /// Parks a validated stock import until the network is back.
    ///
    /// The guard is the fingerprint of the imported position as this machine last saw it. A stock
    /// import is a REPLACE — it deletes every movement the previous import wrote — so replaying one
    /// blind after a reconnect could erase a colleague's newer import. Replay compares the guard
    /// against the server and holds the entry rather than overwrite anything it cannot account for.
    ///
    /// _lastStockFingerprint is whatever the last successful online read saw. If this session has
    /// never been online it is null, and the queue then refuses to auto-apply at all — "unknown" is
    /// not "unchanged", and the difference is somebody's day of work.
    /// </summary>
    private async Task QueueStockImportAsync(StockImportPlan plan, string path, DateOnly asAt,
                                             Dictionary<string, long> gradeIds,
                                             Dictionary<string, long> sizeIds)
    {
        if (!AppDialog.Confirm(this,
                title: "No connection",
                headline: "Save this import until the connection is back?",
                subhead: System.IO.Path.GetFileName(path),
                facts:
                [
                    ("Parcels", $"{plan.Rows.Count:N0}"),
                    ("Carats in this workbook", $"{plan.TotalCarats:N4}"),
                    ("As at", asAt.ToString("dd MMM yyyy")),
                ],
                emphasis: "The file has already been checked in full. Nothing is written until the "
                        + "connection returns, and it is applied only if no one else has imported "
                        + "in the meantime.",
                listTitle: null, bullets: null,
                primaryText: "Save for later", secondaryText: "Cancel"))
        { Say("Stock import cancelled"); return; }

        string payload = Repo.StockImportPayload(plan.Rows, asAt, gradeIds, sizeIds);

        await Outbox.EnqueueAsync("rpc/replace_imported_stock", payload, Guid.NewGuid(),
                                  guard: _lastStockFingerprint);

        await ShowPendingAsync();
        AppDialog.Info(this,
            title: "Saved for later",
            headline: "Import saved — waiting for a connection",
            subhead: System.IO.Path.GetFileName(path),
            facts:
            [
                ("Parcels waiting", $"{plan.Rows.Count:N0}"),
                ("Carats", $"{plan.TotalCarats:N4}"),
                ("As at", asAt.ToString("dd MMM yyyy")),
            ],
            listTitle: "What happens next",
            bullets:
            [
                "It is applied automatically as soon as the app is online again.",
                "Nothing has changed in the database yet — the Stock page still shows the old position.",
                "If someone else imports before the connection returns, this one is held rather than "
                + "applied, and the header will say so.",
            ],
            note: "Saved on this machine. It survives closing the app.");
    }

    private bool ConfirmStockImport(StockImportPlan plan, string path, int existingCount, DateOnly asAt)
    {
        // Says what is NOT deleted as well as what is. "the movements that came with them" was
        // true but easy to read as "the movements" — and a replace leaves every hand intake, sale
        // and adjustment exactly where it was.
        string scope = existingCount == 0
            ? "There is no previously imported stock to replace."
            : $"This will DELETE the {existingCount:N0} previously imported stock parcel(s) and only "
              + "the movements that came with them. Hand intakes, sales and adjustments are kept.";

        var skipped = plan.SkippedRows == 0
            ? null
            : StockFileImport.ExceptionText(plan)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimStart(' ', '•').Trim());

        return AppDialog.Confirm(this,
            title: "Replace imported stock",
            headline: "Replace imported stock?",
            subhead: $"{System.IO.Path.GetFileName(path)} · checked and ready",
            facts:
            [
                ("Parcels", $"{plan.Rows.Count:N0}"),
                ("Grades", $"{plan.GradeCount:N0}"),
                // Same wording as the completion dialog: these are the workbook's figures, and on
                // a book that has traded they are not the position the Stock page will show.
                ("Carats in this workbook", $"{plan.TotalCarats:N4}"),
                ("Value in this workbook", Money.Short(plan.TotalValue)),
                ("As at", asAt.ToString("dd MMM yyyy")),
            ],
            emphasis: scope,
            listTitle: skipped is null ? null : $"{plan.SkippedRows:N0} holding(s) will be skipped",
            bullets: skipped,
            primaryText: "Replace stock",
            secondaryText: "Cancel");
    }

    /// <summary>
    /// The grade × size buckets this workbook sells more from than the shelf holds, worked out
    /// BEFORE anything is written.
    ///
    /// WHY THIS EXISTS. The import has always capped a line at what its bucket holds (0051) and
    /// said so afterwards — "2.79 ct could not be taken out of stock across 3 bucket(s)". That note
    /// is true, and it is also the last time anyone sees it: click Done and the only trace left is
    /// a difference between the Invoices page and the Stock page, with nothing naming the lines
    /// that caused it. Finding one afterwards meant reading the ledger movement by movement.
    ///
    /// So the same arithmetic runs FIRST, against the plan and the live position, and goes in front
    /// of the person about to commit it. A sheet that would not deduct in full can then be fixed —
    /// a sieve corrected on a row, or the stock counted again — BEFORE it becomes a mismatch,
    /// rather than investigated after.
    ///
    /// THE BUCKET IS THE UNIT, not the line, because that is how 0051 shares a bucket out: lines
    /// are filled oldest first and the shortfall lands on whichever is last. Naming a line here
    /// would name one that is only short because of the order it happens to sit in.
    ///
    /// SELECTION, matching what the import actually deducts since 0055: a SALE for the selection.
    /// The REJECTION it also writes is a record and leaves the bucket alone.
    ///
    /// It changes nothing about what is imported or how much is deducted. It only means the figure
    /// is known in time to act on.
    /// </summary>
    public static List<string> ShortfallLines(
        ImportPlan plan, List<VStockPosition> stock,
        List<VStockMovement> salesMovements, List<VSalesLine> importedLines,
        IReadOnlyCollection<long> importedInvoiceIds)
    {
        // WHAT THE PREVIOUS IMPORT IS STILL HOLDING, given back to each bucket first.
        //
        // replace_imported_sales DELETES its own movements before it caps anything, so on a
        // re-import the shelf those lines meet is today's balance plus whatever the last run took
        // out of that bucket. Judged against the raw balance instead, a sheet imported twice would
        // report almost every busy bucket as short by roughly what it had just sold -- measured on
        // this database, 302.99 ct on a bucket that is not short at all. A warning that is wrong on
        // every re-import is worse than none, because it teaches the desk to click past it.
        //
        // Scoped to the MIG- lines, and deliberately not to every sales_line movement: an invoice
        // typed in the app is not the import's to give back, and crediting it would make the shelf
        // look larger than it is and UNDER-warn, which is the dangerous direction to be wrong in.
        var importedLineIds = importedLines.Select(l => l.LineId).ToHashSet();
        var invoiceIds = importedInvoiceIds.ToHashSet();

        // Not the REJECTION rows: since 0055 they never took anything out, so there is nothing of
        // theirs to give back, and crediting them would make the shelf look larger than it is.
        var back = salesMovements
            .Where(m => m.MovementType != Movement.REJECTION)
            .Where(m => m.RefId is { } id
                        && (m.RefType == "sales_line" ? importedLineIds.Contains(id)
                                                      : invoiceIds.Contains(id)))
            .GroupBy(m => (m.GradeCode, m.SizeCode))
            .ToDictionary(g => g.Key, g => g.Sum(m => m.WeightCt));

        var have = stock.ToDictionary(
            p => (p.GradeCode, p.SizeCode),
            p => p.BalanceCt + back.GetValueOrDefault((p.GradeCode, p.SizeCode), 0m));

        return plan.Invoices
            .SelectMany(i => i.Lines)
            .GroupBy(l => (l.GradeCode, l.SizeCode))
            .Select(g => new
            {
                g.Key.GradeCode,
                g.Key.SizeCode,
                Wants = g.Sum(l => l.SelectionCt),
                Has = have.GetValueOrDefault(g.Key, 0m),
            })
            .Where(b => b.Wants - b.Has > 0.00005m)
            .OrderByDescending(b => b.Wants - b.Has)
            .Select(b =>
                // SHORT OF, not a sum the reader has to check.
                //
                // The figure this compares against is NOT the one on the Stock page, and cannot be:
                // replace_imported_sales removes the previous import's own movements before it
                // deducts anything, so the shelf these lines meet is today's balance plus whatever
                // the last run took out of this bucket. On a bucket the last import emptied that is
                // 4.1100 ct where Stock reads 0.0000 -- both true, of different questions.
                //
                // Naming the arithmetic on every line was the first attempt and it was worse:
                // "stock will hold 4.1100 ct (0.0000 ct on the shelf now, plus 4.1100 ct the last
                // import takes back)" is four numbers, one of them a parenthesised zero, and it
                // explains the mechanism to somebody who only asked whether the sheet will import.
                //
                // So the line says the ONE thing that is actionable -- how much will not come out
                // -- and the heading above the list says once, in words, which shelf is meant.
                Carats.Short(b.GradeCode, b.SizeCode, b.Wants, b.Has, StockScope.Deductible))
            .ToList();
    }

    private bool ConfirmImport(ImportPlan plan, string path, int existingCount,
                               List<string>? shortfalls = null)
    {
        string scope = existingCount == 0
            ? "There is no previous import to replace."
            : $"This will DELETE the {existingCount:N0} previously imported invoice(s), " +
              "along with their lines and receipts.";

        // THE SHORTFALL TAKES THE LIST when there is one, because it is the thing worth stopping
        // for. A skipped row will not be imported at all and is already counted in the emphasis
        // line; a shortfall is a row that WILL import and whose carats will not fully move, which
        // is the harder fault to notice once the dialog is gone.
        bool anyShort = shortfalls is { Count: > 0 };

        var skipped = plan.SkippedRows == 0
            ? null
            : SaleFileImport.ExceptionText(plan)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimStart(' ', '•').Trim());

        return AppDialog.Confirm(this,
            title: "Replace imported sales data",
            headline: "Replace imported sales data?",
            subhead: $"{System.IO.Path.GetFileName(path)} · checked and ready",
            facts:
            [
                ("Invoices", $"{plan.Invoices.Count:N0}"),
                ("Lines", $"{plan.LineCount:N0}"),
                ("Receipts", $"{plan.ReceiptCount:N0}"),
                ("Dates", $"{plan.FirstDate:dd MMM yyyy} — {plan.LastDate:dd MMM yyyy}"),
            ],
            emphasis: scope + " Invoices entered in the app are numbered separately and are not "
                      + "affected."
                      + (anyShort
                            ? $" {shortfalls!.Count} grade/size bucket(s) hold less than this sheet "
                              + "sells: those sales would be invoiced in full but only partly deducted."
                            : "")
                      + (anyShort && plan.SkippedRows > 0
                            ? $" {plan.SkippedRows:N0} row(s) will also be skipped."
                            : ""),
            listTitle: (anyShort, plan.SkippedRows) switch
            {
                // The heading carries the scope for every line beneath it, so no line has to.
                // "available to this import" is the whole of the answer to "why does Stock say
                // 0.0000?": these carats are the ones this sheet's previous import is holding, and
                // they come back to the shelf the moment it is replaced.
                (true, _) => existingCount == 0
                    ? "Stock cannot cover every line on this sheet"
                    : "Stock cannot cover every line on this sheet — measured against what is "
                      + "available to this import, which is the shelf today plus everything the "
                      + "previous import of this sheet is holding",
                (false, 0) => null,
                _ => $"{plan.SkippedRows:N0} row(s) will be skipped and not imported",
            },
            bullets: anyShort ? shortfalls : skipped,
            primaryText: "Import now",
            secondaryText: "Cancel");
    }

    /// What the import did that the four headline figures do not say. Each note is its own line
    /// rather than a paragraph, because each is a separate thing the user may need to act on.
    private static List<string> ImportNotes(ImportPlan plan, ImportResult result)
    {
        var notes = new List<string>();

        if (plan.SkippedRows > 0)
            notes.Add($"{plan.SkippedRows:N0} row(s) were skipped: the catalogue could not resolve "
                      + "their grade or size.");
        if (result.BuyersCreated > 0 || result.BrokersCreated > 0)
            notes.Add($"Added {result.BuyersCreated} buyer(s) and {result.BrokersCreated} broker(s) "
                      + "named in the file.");
        if (plan.SplitSrCount > 0)
            notes.Add($"{plan.SplitSrCount} Sr. number(s) covered rows with different dates or "
                      + "buyers and became separate invoices.");

        // 0051. The import empties a bucket but never overdraws it. Where the shelf could not cover
        // the sheet the difference was left behind, and that is a thing to act on rather than a
        // number to find later: the invoices say more went out than the stock ledger does.
        if (result.ShortCt > 0)
            notes.Add($"{result.ShortCt:N4} ct could not be taken out of stock across "
                      + $"{result.ShortBuckets:N0} grade/size bucket(s) — there was not that much "
                      + "there. Stock was emptied rather than driven negative, so those sales are "
                      + "invoiced in full but only partly deducted.");

        // Capping a receipt is a change to what the file said, so it is reported rather than done
        // quietly. The residue is the workbook rounding Rec. Amt to whole rupees against an amount
        // Postgres recomputes from the lines.
        var capped = plan.Invoices.Where(i => i.Total > 0 && i.Received > i.Total).ToList();
        if (capped.Count > 0)
            notes.Add($"{capped.Count:N0} receipt(s) exceeded the invoice total by "
                      + $"{capped.Sum(i => i.Received - i.Total):N2} in all, and were capped at the "
                      + "amount owed so no invoice is left over-received.");

        return notes;
    }

    // ── plumbing ────────────────────────────────────────────────────────────

    /// Reads throw; a screen shows the reason instead of an unexplained empty grid.
    /// <param name="veil">
    /// False for reads that answer a filter rather than a page load. The veil is a full-screen
    /// spinner over the whole window: right for "the page is arriving", wrong for "you nudged a
    /// date", where it blanks the very figures being narrowed. Errors are still reported.
    /// </param>
    private async Task<T?> Read<T>(Func<Task<T>> read, bool veil = true) where T : class
    {
        if (veil) BeginBusy();
        try
        {
            var result = await read();
            Db.NoteTransport(null);
            _lastFailure = null;

            // A "cannot reach the server" is deliberately permanent — an empty grid with no message
            // reads as "there is no data" rather than "this did not load". But permanent meant it
            // outlived the reconnect: the network came back, the page filled with 10 settings, and
            // the red line underneath still said the server was unreachable. A read that succeeds
            // is proof the last transport failure is over, so it clears its own obituary.
            if (_transportFailed)
            {
                _transportFailed = false;
                if (Friendly.Translates(Status.Text)) { Status.Text = ""; Status.ToolTip = null; }

                // Put the header back to what it says on a healthy connection, so the pill does not
                // sit on "Offline" through a page that has just loaded.
                Pill(true, $"{Db.Active.Name} · {Catalogue.Grades.Count} grades · {_invoice.Buyers.Count} buyers");
            }
            return result;
        }
        catch (Exception ex)
        {
            // Tells Db what this proved. Nothing else did: IsOnline was set only by the sign-in
            // path, so a read failing on "no such host" left it reading true and every offline
            // branch in the app was unreachable.
            Db.NoteTransport(ex);
            _transportFailed = true;

            // The header said "Connected · 23 grades · 13 buyers" while the footer said the server
            // could not be reached — the pill was written once at sign-in and never revisited. Two
            // parts of one screen contradicting each other about the connection is worse than
            // either message alone.
            if (!Db.IsOnline) Pill(false, "Offline — changes are saved on this machine");

            // Kept whole, unflattened, for callers that can afford a dialog. The status bar gets
            // the same words on one line; a refusal naming several buckets deserves both.
            _lastFailure = Friendly.Message(ex.Message);

            Say(ex.Message);
            return null;
        }
        finally { if (veil) EndBusy(); }
    }

    /// Set when a read failed with a message that stays on screen, so the next successful read
    /// knows there is something stale to clear.
    private bool _transportFailed;

    /// The database's own words from the last failed read or write, with the PostgREST envelope
    /// already opened. Held because the status bar is one line and some refusals are a list.
    private string? _lastFailure;

    /// <summary>
    /// How many reads or writes are in flight. Counted rather than a flag because they nest —
    /// a Busy scope around a handler that itself calls Read would otherwise switch the bar off
    /// halfway through the work it is reporting.
    /// </summary>
    private int _inFlight;

    private void BeginBusy()
    {
        if (++_inFlight != 1 || BusyVeil is null) return;

        BusyVeil.Visibility = Visibility.Visible;
        Fade(BusyVeil, 1, 160, null);
    }

    private void EndBusy()
    {
        if (--_inFlight > 0) return;

        _inFlight = 0;
        if (BusyVeil is null) return;

        // Collapsed only after the fade, or the veil vanishes mid-animation and the page snaps in.
        Fade(BusyVeil, 0, 220, () => { if (_inFlight == 0) BusyVeil.Visibility = Visibility.Collapsed; });
    }

    private static void Fade(UIElement target, double to, int ms, Action? then)
    {
        var fade = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
        if (then is not null) fade.Completed += (_, _) => then();
        target.BeginAnimation(OpacityProperty, fade);
    }

    private void Pill(bool ok, string message)
    {
        SyncText.Text = message;
        SyncText.Foreground = (Brush)FindResource(ok ? "TextMutedBrush" : "DangerBrush");
    }

    /// Initials for the avatar chip — "Asha Patel" → "AP".
    private static string Initialise(string? name)
    {
        var words = (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? "?" : string.Concat(words.Take(2).Select(w => char.ToUpperInvariant(w[0])));
    }

    private void ThemeToggle_Click(object sender, RoutedEventArgs e) => ThemeManager.Toggle();

    /// <summary>
    /// Signs out and returns to the login screen.
    ///
    /// RESTARTS the application rather than reusing this window, and that is deliberate. Whoever
    /// signs in next may be on the other database, or on this one with a different role -- and the
    /// navigation, the static catalogue and every tab's cache were all built for the person who is
    /// leaving. Reloading only the parts we remembered to reload is how a "sales" user ends up
    /// looking at the previous owner's Settings tab, or at the other company's figures.
    ///
    /// The same rule already covers a sign-in after an idle timeout. One rule, no exceptions, no
    /// list of caches to keep in step as the app grows.
    /// </summary>
    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        // Signing out mid-write would leave the desk with no window and no idea whether the write
        // landed. The database survives either way -- the person watching does not know that.
        if (_inFlight > 0)
        {
            Say("Something is still being saved. Wait for it to finish, then sign out.");
            return;
        }

        if (!AppDialog.Confirm(this,
                title: "Sign out",
                headline: $"Sign out of {Db.Active.Name}?",
                subhead: Db.CurrentUser?.FullName,
                facts: [],
                emphasis: "Solitaire Desk will close and reopen at the sign-in screen.",
                listTitle: null,
                bullets: null,
                primaryText: "Sign out",
                secondaryText: "Stay signed in"))
            return;

        await Db.SignOutAsync();

        if (Environment.ProcessPath is { } exe) System.Diagnostics.Process.Start(exe);
        Application.Current.Shutdown();
    }

    /// Top-bar caption per screen. Same strings the nav uses, so the two never disagree.
    private static readonly Dictionary<string, string> ScreenSubtitles = new()
    {
        ["Sales entry"] = "Keyboard-first invoice entry",
        ["Memo entry"] = "Goods out on memo, held out of stock",
        ["Invoices"] = "Search, edit, post, receipts",
        ["Sales report"] = "Confirmed sales by line, buyer, grade and period",
        ["Receivables"] = "Ageing and collections",
        ["Stock"] = "Grade × sieve-size position",
        ["Intake & movements"] = "Rough intake, conversions, rejections",
        ["Master data"] = "Grades, buyers, brokers",
        ["Dashboard"] = "Trading position at a glance",
        ["Audit"] = "Every change, who and when",
        ["Users"] = "Accounts and roles",
        ["Settings"] = "Policies and thresholds",
    };

    /// <summary>
    /// Reloads the page currently on screen. Used after an idle sign-out and a fresh sign-in: the
    /// window outlived the session, so everything on it was fetched with a token that is gone.
    /// </summary>
    /// <summary>
    /// Reload the catalogue and the parties without signing out.
    ///
    /// LoadPartiesAsync is the same call sign-in makes, so this is exactly a re-read rather than a
    /// second, slightly different refresh path that could drift from it.
    ///
    /// Offline is refused rather than attempted: a failed read here would leave the pickers holding
    /// whatever survived, which is worse than not having tried.
    /// </summary>
    private async void RefreshCatalogue_Click(object sender, RoutedEventArgs e)
    {
        // No !Db.IsOnline guard, for the reason above TrySyncAsync. This is the button somebody
        // presses when the wifi comes back, and refusing to try was how it answered -- so the flag
        // it was consulting could never be cleared by the one control that looks like it should
        // clear it. LoadPartiesAsync has its own try/catch and reports failure through Pill and
        // Say, so the guard was duplicating protection that already existed a layer down.

        // Busy rather than a bare IsEnabled: it swaps the caption too, so the button says what is
        // happening instead of just going dead. Sign out is disabled alongside it — signing out
        // mid-reload restarts the app over a read that is already in flight.
        using (Busy(RefreshCatalogue, "Refreshing…", RefreshCatalogue, SignOut))
        {
            await LoadPartiesAsync();

            // Every Grade and SizeBucket in memory is a NEW object after that call, and the entry
            // grid binds SelectedItem by reference — so a half-typed line would show empty Grade
            // and Size cells and read as lost work. Re-point them to the equivalent rows first.
            _invoice.CatalogueChanged();

            ReloadCurrentTab();
            Say($"Catalogue reloaded · {Catalogue.Grades.Count:N0} grades, "
                + $"{Catalogue.ActiveSizes.Count:N0} sizes, {_invoice.Buyers.Count:N0} buyers");
        }
    }

    /// <summary>
    /// The database's refusal, shown as a dialog rather than a line at the foot of the window.
    ///
    /// A stock import that is refused says WHY, and the why can be a list: which bucket, what the
    /// sheet brings, what has gone out against it. That does not fit on one line, and the one line
    /// it was getting cut the explanation off mid-sentence. The bar still carries the same words --
    /// this adds a place where all of them fit.
    ///
    /// The message is split the way the database writes it: the opening sentence is the headline,
    /// the "- bucket ..." lines become the list, and whatever closes it becomes the note. A message
    /// with no list at all still renders -- it simply has no bullets.
    /// </summary>
    private void ShowWriteRefusal(string title, string fileName)
    {
        if (string.IsNullOrWhiteSpace(_lastFailure)) return;

        var lines = _lastFailure.Split('\n')
                                .Select(l => l.Trim())
                                .Where(l => l.Length > 0)
                                .ToList();

        var bullets = lines.Where(l => l.StartsWith("- ", StringComparison.Ordinal))
                           .Select(l => l[2..].Trim())
                           .ToList();

        var prose = lines.Where(l => !l.StartsWith("- ", StringComparison.Ordinal)).ToList();

        AppDialog.Refused(this,
            title: title,
            headline: prose.Count > 0 ? prose[0] : "The import was refused",
            subhead: fileName,
            facts: [],
            listTitle: bullets.Count > 0 ? "Which buckets" : null,
            bullets: bullets.Count > 0 ? bullets : null,
            note: prose.Count > 1 ? string.Join(" ", prose.Skip(1)) : null);
    }

    private void ReloadCurrentTab()
    {
        _dashStock = null;
        _dashInvoices = null;
        if (Tabs.SelectedItem is TabItem tab) LoadTabData(tab.Header?.ToString() ?? "");
    }

    private void Tabs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Tabs || Tabs.SelectedItem is not TabItem tab) return;

        FieldError.ClearAll();

        string header = tab.Header?.ToString() ?? "";
        if (header != "Stock report") SetReportFullScreen(false);   // full screen belongs to the Stock report
        ScreenTitle.Text = header;
        ScreenSub.Text = ScreenSubtitles.GetValueOrDefault(header, "");
        Status.Text = "";                      // a message belongs to the screen that raised it

        LoadTabData(header);
    }

    /// <summary>
    /// Fetches whatever the named page shows. Separate from Tabs_Changed so the same reload can be
    /// triggered without a tab change — after an idle sign-out and a fresh sign-in, the window is
    /// still showing data fetched with a token that no longer exists.
    /// </summary>
    private void LoadTabData(string header)
    {
        var e = new RoutedEventArgs();

        switch (header)
        {
            // Without this the tab keeps no focus of its own, so WPF hands it to the first
            // focusable control on the page — the date picker — every time you come back. That lit
            // its focus ring on a field nobody had chosen, and put the caret on the one header
            // value that is already correct. Focus belongs where the work starts.
            case "Sales entry":
                QueuePartyWidths();
                FocusWhereEntryResumes();
                _ = LoadConfirmedTodayAsync();
                if (_importedSales is null) _ = LoadImportedSalesAsync();
                break;
            case "Memo entry": _ = LoadMemosAsync(); break;
            case "Invoices": LoadInvoices_Click(this, e); break;
            case "Sales report": _ = LoadSalesReportAsync(); break;
            case "Receivables": LoadReceivables_Click(this, e); break;
            // THE SEARCH BOX, not whatever happens to be first in the tab order.
            //
            // Left alone, WPF gives the tab's focus to its first focusable control, which on this
            // page is the GRADE filter -- and that combo is editable (PickerSearch), so the page
            // opened with an accent ring and a caret sitting in it, on a screen nobody had touched.
            // It reads as a field waiting to be filled in.
            //
            // Search is where a caret belongs on a page whose job is finding a bucket, and it is
            // the same box Ctrl+F would take you to. At Input priority because the tab's own focus
            // pass lands after this handler returns and would otherwise win.
            case "Stock":
                LoadStock_Click(this, e);
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
                    new Action(() => StockSearch?.Focus()));
                break;
            case "Stock report": _ = LoadStockReportAsync(); break;
            // Was missing, and nobody noticed while the page carried a Refresh of its own. It does
            // not any more, so this is the only way its counters are reloaded.
            case "Intake & movements": RefreshMovements_Click(this, e); break;
            case "Master data": _ = LoadMasterAsync(); break;
            // At startup it waits for LoadPartiesAsync; ReloadAfterStartupAsync loads it then.
            case "Dashboard": if (_startup is { IsCompleted: true }) LoadDashboard_Click(this, e); break;
            case "Audit": LoadAudit_Click(this, e); break;
            case "Users": LoadUsers_Click(this, e); break;
            case "Settings": LoadSettings_Click(this, e); break;
        }
    }

    /// <summary>
    /// Where a keyboard-first invoice screen should resume: the buyer while there is not one, and
    /// the lines afterwards. Deferred to Input priority because the tab's content is still being
    /// realised when SelectionChanged fires, and focusing an unrealised element silently does
    /// nothing — leaving focus on the date picker, which is the whole problem.
    /// </summary>
    private void FocusWhereEntryResumes() => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
    {
        if (_invoice.BuyerId is null) BuyerPicker.Focus();
        else Grid.Focus();
    });

    private static (Grade?, SizeBucket?) Pick(ComboBox gradeBox, ComboBox sizeBox)
        => (gradeBox.SelectedItem as Grade, sizeBox.SelectedItem as SizeBucket);

    /// <summary>
    /// An optional price box. Blank means NULL — "no price given" — not zero: a persisted 0 is a
    /// real price per carat to every view that reads it, and nothing afterwards can tell the two
    /// apart. False means the box holds something that is not a price at all.
    /// </summary>
    private static bool TypedPrice(TextBox box, out decimal? price)
    {
        price = null;
        if (string.IsNullOrWhiteSpace(box.Text)) return true;
        if (!decimal.TryParse(box.Text, out decimal typed) || typed < 0) return false;

        price = typed;
        return true;
    }

    /// <summary>
    /// The column a line message is about. Matched on the message rather than on a code, because
    /// the message is what the user is reading and the two must agree -- a mapping keyed off
    /// something invisible drifts the moment somebody rewords a sentence.
    /// </summary>
    private static string ColumnHeaderFor(string message) =>
        message switch
        {
            _ when message.Contains("Grade is required") => "Grade",

            // Move to stock's refusal names the empty line rather than one bad value, and Grade is
            // where that line gets filled in from, so it is written there.
            _ when message.Contains("Pick a grade and size") => "Grade",

            _ when message.Contains("Size is required") => "Size",
            _ when message.Contains("does not use size") => "Size",
            _ when message.Contains("Weight") => "Weight ct",
            _ when message.Contains("Price") => "Price",
            _ => "",
        };

    /// <summary>
    /// Put a line message on the cell it is about.
    ///
    /// A DataGrid virtualises its rows, so the cell to write under may not exist as a visual at
    /// all until the row is scrolled to and the layout has run -- hence ScrollIntoView and
    /// UpdateLayout before anything is looked up. When the cell still cannot be found the message
    /// goes to the status bar rather than nowhere: a validation message that silently fails to
    /// appear is worse than one in the wrong place.
    /// </summary>
    private void ShowLineError(SaleLine bad, string error)
    {
        ShowRow(bad);
        Grid.UpdateLayout();

        int column = Grid.Columns
            .Select((c, i) => (Header: c.Header?.ToString() ?? "", Index: i))
            .FirstOrDefault(c => c.Header == ColumnHeaderFor(error)).Index;

        Grid.CurrentCell = new DataGridCellInfo(bad, Grid.Columns[column]);
        Grid.Focus();

        // THE CARET, NOT THE SENTENCE. The message itself goes in the dialog Complete raises, on
        // the desk's instruction, and this takes the keyboard to the cell it is about so the box to
        // fix is already under the caret when that dialog is dismissed.
        //
        // It used to write the sentence under the cell as well. There is nowhere for it to go: a
        // cell's bottom edge is the next row's top, so the message landed across the row below --
        // "Line 2: Grade is required" painted over the line-3 picker. Growing the row to make room
        // opened a band of empty space ABOVE the field instead, because a grown row centres its
        // cell. Two placements, two new faults; the dialog has room and needs no space made for it.
        //
        // Nothing is lost: the row still colours itself and carries the text on its tooltip, and
        // the dialog names every problem rather than only the first.
    }

    // Grid_CurrentCellChanged and _lineErrorCell lived here. Their whole job was taking a line
    // message down off a cell before the DataGrid recycled that container onto another row --
    // necessary while line problems were adorned onto cells, and nothing at all now they go in the
    // dialog. A handler that can only ever return on its first line is worse than no handler.

    /// <summary>
    /// A validation message shown under the field it is about, with the caret sent there.
    ///
    /// This replaces Say for FIELD problems only. Say still carries everything that is about the
    /// screen rather than about one control -- "Import cancelled", "Memo saved", a transport
    /// failure -- because those belong to no field and a message pinned under an arbitrary box
    /// would be worse than one in the status bar.
    ///
    /// The message text is not touched on the way through: this changes where it appears, not what
    /// it says.
    /// </summary>
    private static void Field(Control target, string message)
    {
        FieldError.Show(target, message);
        target.Focus();
        if (target is TextBox box) box.SelectAll();
    }

    /// <summary>
    /// The status bar. Every message on every screen comes through here.
    ///
    /// THREAD-SAFE ON PURPOSE, and it is not a nicety. Most callers are the catch block of an
    /// `async void` click handler, and an exception escaping one of those does not fail the
    /// operation -- it ends the process, because there is no caller left to catch it. So a
    /// continuation that resumed anywhere but the UI thread turned a database error that had
    /// already been caught and handled into a crash, with the original error never shown.
    ///
    /// Marshalled rather than asserted: a caller reaching this line is already reporting a failure
    /// and must not be handed a second one. BeginInvoke rather than Invoke -- reporting is not
    /// worth blocking a background thread on, and Invoke from a thread the dispatcher is waiting on
    /// would deadlock.
    /// </summary>
    /// <param name="tone">
    /// How it should read. The bar had only two: green for ok, RED FOR EVERYTHING ELSE -- so every
    /// neutral acknowledgement in the app was painted as a failure. "Deal details closed — the line
    /// is unchanged" is not an error; neither is "Not confirmed — nothing was posted", nor "Update
    /// cancelled — nothing was changed". Each of them reports that nothing happened, and each sat
    /// in the bar in the same red a refused write uses.
    ///
    /// A third tone rather than bending one of the two: calling a no-op "ok" would be as wrong in
    /// the other direction, and would clear after four seconds as though something had been done.
    /// </param>
    /// <param name="popup">
    /// Whether a CONFIRMATION also gets a box of its own. True by default, on request: the bar is
    /// one line at the very bottom edge of the window, a long way from whatever was just pressed,
    /// and it clears itself after four seconds — so a desk that looked away missed the only thing
    /// that said the work landed.
    ///
    /// Passed false in two cases, and only those. Where the caller ALREADY shows its own dialog
    /// about the same event (Confirm sale, the three importers) a second box would be the same
    /// news twice. And where the message describes the SCREEN rather than a piece of work —
    /// "Showing 15 of 341 buckets", which fires on every keystroke in the stock search — a box
    /// would interrupt the very typing that raised it.
    ///
    /// It has no effect on a refusal or a neutral note; those have never had a box from here.
    /// </param>
    private void Say(string message, bool ok = false, bool neutral = false, bool popup = true)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => Say(message, ok, neutral, popup)); return; }

        // Token brushes, not Brushes.SeaGreen/Firebrick — those don't follow the light/dark swap.
        Status.Foreground = (Brush)FindResource((neutral, ok) switch
        {
            (true, _) => "TextMutedBrush",
            (false, true) => "SuccessBrush",
            (false, false) => "DangerBrush",
        });

        // Every message on every screen passes through here, so this is the one place a database
        // failure has to be made readable. The original is kept on the tooltip — a support call
        // still needs the real text, it just should not be the first thing a user reads.
        string friendly = Friendly.Message(message);

        // The bar is a single line that does not wrap, and a database refusal can name several
        // buckets on several lines. Flattened with a separator so every one of them is still on
        // screen instead of the first line only -- and the unflattened text goes on the tooltip,
        // where line breaks survive and a support call can read the whole thing.
        Status.Text = System.Text.RegularExpressions.Regex.Replace(friendly, "[\r\n]+", "  ·  ").Trim();
        if (friendly.Contains('\n')) Status.ToolTip = friendly;
        else Status.ToolTip = Friendly.Translates(message) ? message : null;

        // How long it stays depends on what it is. The rule used to be "confirmations clear,
        // everything else is permanent", which left a prompt like "Pick a grade and size" sitting
        // in the bar long after the user had picked one.
        //
        //   confirmation ...... 4s. It reports something that already happened.
        //   prompt / refusal ... 8s. Long enough to read twice, short enough not to describe a
        //                        screen the user has since moved on from.
        //   backend failure .... stays. A read that failed leaves an empty grid behind, and an
        //                        empty grid with no message reads as "there is no data" rather
        //                        than "this did not load". Friendly.Translates is what tells the
        //                        two apart: it only rewrites database and transport errors.
        _statusTimer.Stop();
        if (ok) { _statusTimer.Interval = ConfirmationLinger; _statusTimer.Start(); }
        else if (!Friendly.Translates(message)) { _statusTimer.Interval = PromptLinger; _statusTimer.Start(); }
        // Errors used to stay until clicked. On request every message now goes by itself -- an error
        // after 15 s, long enough to read -- and the X beside it closes it at once.
        else { _statusTimer.Interval = ErrorLinger; _statusTimer.Start(); }

        // AND IN A BOX, on request. See the popup parameter above for the cases that opt out.
        // Last, so the bar is already written when the modal goes up and is still there behind it.
        //
        // CONFIRMATIONS ONLY, deliberately. Making every refusal modal from here was tried and is
        // the wrong place for it: Say is the sink for EVERY message in the app, most of its callers
        // are the catch block of an async void handler, and it is called from background threads --
        // so a modal here blocks a reload nobody started and can deadlock a probe outright, which
        // is exactly what it did. A refused BUTTON PRESS is a different thing, and Refuse below is
        // what says it in a box.
        if (ok && popup) ShowDone(friendly);
    }

    /// <summary>
    /// A refused press: the bar AND a box, because the bar alone reads as a button that did
    /// nothing.
    ///
    /// The status line sits at the very bottom of a 900px window, a long way from whatever was just
    /// clicked -- "Nothing to print, add a line first" was answering a press nobody could see it
    /// answering. This is for the refusals a person caused by pressing something, and only those:
    /// Say stays the quiet sink for everything else, including the background failures that must
    /// not interrupt.
    /// </summary>
    private void Refuse(string message)
    {
        Say(message, popup: false);
        ShowRefused(message);
    }

    /// <summary>
    /// A refused press, in a box. ShowDone's opposite number, and deliberately the same shape: the
    /// first line is the headline, the rest are bullets under "Also".
    /// </summary>
    private void ShowRefused(string message)
    {
        var lines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                           .Select(l => l.Trim())
                           .Where(l => l.Length > 0)
                           .ToList();
        if (lines.Count == 0) return;

        AppDialog.Refused(this,
            title: "Not yet",
            headline: lines[0],
            subhead: null,
            facts: [],
            listTitle: lines.Count > 1 ? "Also" : null,
            bullets: lines.Count > 1 ? lines.Skip(1) : null,
            note: null);
    }

    /// <summary>
    /// A confirmation, in the app's own dialog rather than only along the bottom edge.
    ///
    /// Info's shape: the green tick, one Done button, nothing to decide. It reports something that
    /// has already happened, so there is no answer to collect and no way to undo it from here.
    ///
    /// A multi-line confirmation keeps its shape. Several of these name a list — three memos
    /// printed, five sizes restored — and the bar flattens them onto one line with separators
    /// because it has to. The box does not, so the first line is the headline and the rest are
    /// listed under it.
    /// </summary>
    private void ShowDone(string message)
    {
        var lines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                           .Select(l => l.Trim())
                           .Where(l => l.Length > 0)
                           .ToList();
        if (lines.Count == 0) return;

        AppDialog.Info(this,
            title: "Done",
            headline: lines[0],
            subhead: null,
            facts: [],
            listTitle: lines.Count > 1 ? "Also" : null,
            bullets: lines.Count > 1 ? lines.Skip(1) : null,
            note: null);
    }

    /// Status text is transient: it clears itself so a stale instruction cannot be mistaken for
    /// the current state of the screen. The interval is set per message — see Say.
    private static readonly TimeSpan ConfirmationLinger = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PromptLinger = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ErrorLinger = TimeSpan.FromSeconds(15);

    private void StatusClose_Click(object sender, RoutedEventArgs e)
    {
        _statusTimer.Stop();
        Status.Text = "";
        Status.ToolTip = null;
    }
    private readonly DispatcherTimer _statusTimer = new() { Interval = ConfirmationLinger };
}

public sealed class RelayCommand(Action execute) : ICommand
{
    // Nothing here ever changes its mind about being executable, so there is no event to raise and
    // nothing to subscribe. The accessors exist only because ICommand requires them.
    public event EventHandler? CanExecuteChanged
    {
        add { /* never raised — CanExecute is always true */ }
        remove { /* nothing was ever added */ }
    }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => execute();
}

/// ponytail: WPF has no input box. Twelve lines beats a dialog-library dependency.
// Prompt.Ask lived here: a hand-built Window with one OK button, no Cancel, no styling, and no
// validation — a blank answer closed it and the refusal appeared in the status bar behind a dialog
// that had already gone. Its only caller was the cancellation reason, which now uses AppFormDialog
// like every other form in the app. Deleted rather than left available: a second, worse prompt is
// something the next person reaches for.

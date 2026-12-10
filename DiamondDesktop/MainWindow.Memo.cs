using System.Windows;
using DiamondDesktop.Data;

namespace DiamondDesktop;

/// <summary>
/// Memo entry page (Dec 2026). See Memo.cs for how the carats are held and given back.
///
/// Lines of a memo that share a grade are one expandable row (the same grouping the
/// printed memo uses); expanded, each line is its own row. Edit and Delete on a group row act on
/// all its lines at once, on a line row on that line alone.
/// </summary>
public partial class MainWindow
{
    private List<MemoRow> _memoRows = [];
    private List<MemoEntry> _memos = [];
    private List<MemoEntry> _deletedMemos = [];
    private Dictionary<(long, long), VStockPosition> _memoStock = [];
    private readonly HashSet<string> _memoOpen = [];

    /// Reads the memos on this PC and the Stock page's figures for their buckets.
    private async Task LoadMemosAsync()
    {
        var all = await Read(MemoStore.LoadAsync) ?? [];
        _memos = all.Where(m => !m.IsDeleted).ToList();
        _deletedMemos = all.Where(m => m.IsDeleted).OrderByDescending(m => m.DeletedAt).ThenByDescending(m => m.No).ToList();
        // One row per deleted LINE, so a memo of several lines shows each of them.
        var deletedRows = _deletedMemos.SelectMany(m => m.Lines.Select(l => new MemoRow { Memo = m, Item = l })).ToList();
        DeletedMemoGrid.ItemsSource = deletedRows;
        DeletedMemoCount.Text = deletedRows.Count.ToString();
        List<VStockPosition>? stock = _memos.Count == 0 ? [] : await Read(Repo.StockAsync);
        _memoStock = (stock ?? []).ToDictionary(s => (s.GradeId, s.SizeId));
        ShowMemoRows();

        int lines = _memos.Sum(m => m.Lines.Count);
        decimal held = _memos.Sum(m => m.Lines.Sum(l => l.WeightCt));
        decimal value = _memos.Sum(m => m.Lines.Sum(l => LineRow(m, l).StockValue));
        MemoChip.Text = _memos.Count == 0 ? "No memos" : Plural(_memos.Count, "memo");
        MemoCount.Text = $"{Plural(lines, "line")} on {Plural(_memos.Count, "memo")}";
        MemoHoldChipText.Text = $"{held:N4} ct held";
        MemoHoldChip.Visibility = held > 0 ? Visibility.Visible : Visibility.Collapsed;
        MemoSummary.Text = _memos.Count == 0
            ? "Goods out on memo, held out of stock until the memo is deleted"
            : $"{held:N4} ct out on {Plural(_memos.Count, "memo")} · value at cost {Money.Exact(value)}";
    }

    private MemoRow LineRow(MemoEntry m, MemoItem l, bool child = false) =>
        new() { Memo = m, Item = l, IsChild = child, Bucket = _memoStock.GetValueOrDefault((l.GradeId, l.SizeId)) };

    /// One row per memo (Dec 2026): every line of it under one arrow, collapsed until opened.
    /// Edit and Delete on that row act on the whole memo.
    private void ShowMemoRows()
    {
        var rows = new List<MemoRow>();
        foreach (var m in _memos.OrderByDescending(m => m.Date).ThenByDescending(m => m.No))
        {
            string key = m.ClientRef.ToString();
            bool open = _memoOpen.Contains(key);
            rows.Add(new MemoRow { Memo = m, Items = m.Lines, Summary = MemoStore.GroupHead(m, m.Lines), IsOpen = open, GroupKey = key });
            if (open) rows.AddRange(m.Lines.Select(l => LineRow(m, l, child: true)));
        }
        _memoRows = rows;
        MemoGrid.ItemsSource = _memoRows;
    }

    private void ToggleMemo_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MemoRow { IsHead: true } row) return;
        if (!_memoOpen.Remove(row.GroupKey)) _memoOpen.Add(row.GroupKey);
        ShowMemoRows();
    }

    private async void AddMemo_Click(object sender, RoutedEventArgs e)
    {
        // One window: Next saves the memo and turns it into the print adjustment.
        var dialog = new MemoDialog(_invoice.Buyers, _invoice.Brokers) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Result is not { } memo) return;          // closed before Next: nothing was saved

        Say(dialog.Outcome ?? $"{memo.MemoNo} saved · {memo.Lines.Sum(l => l.WeightCt):N4} ct held out of stock", ok: true);
        await LoadMemosAsync();
    }

    /// Edit memo on this row's lines: one line, or every line of the group.
    private async void EditMemoRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MemoRow row) return;
        var memo = await Read(() => MemoStore.FindAsync(row.Memo.ClientRef));
        if (memo is not { IsDeleted: false }) { Refuse($"{row.MemoNo} could not be read — it may have been deleted. Press Refresh."); await LoadMemosAsync(); return; }

        var dialog = new MemoDialog(_invoice.Buyers, _invoice.Brokers, memo, mode: MemoMode.Edit,
                                    onlyLines: row.Lines.Select(l => l.LineKey).ToList()) { Owner = this };
        // Next saves the edit and moves on to its print adjustment; Cancel there keeps the edit.
        dialog.ShowDialog();
        if (dialog.Result is not { } saved) return;
        Say(dialog.Outcome ?? $"{saved.MemoNo} updated · {saved.Lines.Sum(l => l.WeightCt):N4} ct held out of stock", ok: true);
        await LoadMemosAsync();
    }

    /// Delete this row's lines: one line, or every line of the group. Each line's carats go back.
    private async void DeleteMemoRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MemoRow row) return;
        var lines = row.Lines;
        decimal ct = lines.Sum(l => l.WeightCt);
        // Listed from the lines: the memo's row leaves Size and Grade empty when it has several.
        string sizes = string.Join(", ", lines.Select(l => SizeNames.Short(l.SizeCode)).Distinct());
        string grades = string.Join(", ", lines.Select(l => GradeNames.Short(l.GradeCode)).Distinct());
        string what = lines.Count == 1 ? $"{grades} × {sizes}" : $"{lines.Count} lines ({grades} · {sizes})";
        bool wholeMemo = lines.Count == row.Memo.Lines.Count;
        if (!AppDialog.Confirm(this, lines.Count == 1 ? "Delete memo line" : "Delete memo lines",
                $"Delete {what} · {ct:N4} ct from {row.MemoNo}?",
                $"{ct:N4} ct go back to stock.",
                [("Memo", row.MemoNo), ("Buyer", row.BuyerName), ("Size", sizes), ("Grade", grades), ("Carats", $"{ct:N4}")],
                wholeMemo ? "These are all the memo's lines, so the memo goes too." : null,
                null, null, "Delete", "Keep"))
            return;

        int done = 0;
        var released = new List<MemoItem>();
        foreach (var l in lines)
        {
            if (await Repo.ReleaseLineAsync(row.Memo.ClientRef, l.LineKey) is { } refused)
            {
                AppDialog.Refused(this, "Memo line not deleted", "The carats could not be given back to stock.",
                                  refused, [], null, null,
                                  done == 0 ? "Nothing was changed. Try again." : $"{done} of {lines.Count} line(s) were deleted before this. Try again for the rest.");
                break;
            }
            released.Add(l);
            done++;
        }
        try
        {
            // The whole memo, every line's carats back: kept as a deleted memo (Dec 2026), listed
            // under Deleted memos. Anything less takes off just the lines that went back.
            if (wholeMemo && done == lines.Count)
            {
                // Anything still held under this memo (a line another PC added since) goes back too.
                if ((await Repo.ReleaseEntryAsync(row.Memo.ClientRef)).Failure is { } left)
                    throw new InvalidOperationException(left);
                await MemoStore.MarkDeletedAsync(row.Memo, Db.CurrentUser?.FullName);
            }
            else
                foreach (var l in released) await MemoStore.RemoveLineAsync(row.Memo.ClientRef, l.LineKey);
        }
        catch (Exception ex)
        {
            Refuse($"The carats went back to stock, but the memo could not be updated — {ex.Message}");
        }
        if (done > 0)
            Say($"{done} line(s) · {lines.Take(done).Sum(l => l.WeightCt):N4} ct returned to stock from {row.MemoNo}", ok: true);
        await LoadMemosAsync();
    }

    private void ExportMemo_Click(object sender, RoutedEventArgs e) =>
        Say((DeletedMemosTab.IsSelected ? Reports.ExportGrid(DeletedMemoGrid, "deleted-memos") : Reports.ExportGrid(MemoGrid, "memos")) ?? "", ok: true);
}

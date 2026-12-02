using System.Windows;
using DiamondDesktop.Data;

namespace DiamondDesktop;

/// <summary>
/// Memo entry page (Dec 2026). See Memo.cs for how the carats are held and given back.
/// </summary>
public partial class MainWindow
{
    private List<MemoRow> _memoRows = [];

    /// Reads the memos on this PC and the Stock page's figures for their buckets.
    private async Task LoadMemosAsync()
    {
        var memos = MemoStore.Load();
        List<VStockPosition>? stock = memos.Count == 0 ? [] : await Read(Repo.StockAsync);
        var byBucket = (stock ?? []).ToDictionary(s => (s.GradeId, s.SizeId));

        _memoRows = memos
            .OrderByDescending(m => m.Date).ThenByDescending(m => m.No)
            .SelectMany(m => m.Lines.Select(l => new MemoRow
            {
                Memo = m, Item = l, Bucket = byBucket.GetValueOrDefault((l.GradeId, l.SizeId)),
            }))
            .ToList();
        MemoGrid.ItemsSource = _memoRows;

        decimal held = _memoRows.Sum(r => r.MemoCt);
        MemoChip.Text = memos.Count == 0 ? "No memos" : Plural(memos.Count, "memo");
        MemoCount.Text = $"{Plural(_memoRows.Count, "line")} on {Plural(memos.Count, "memo")}";
        MemoHoldChipText.Text = $"{held:N4} ct held";
        MemoHoldChip.Visibility = held > 0 ? Visibility.Visible : Visibility.Collapsed;
        MemoSummary.Text = memos.Count == 0
            ? "Goods out on memo, held out of stock until the memo is deleted"
            : $"{held:N4} ct out on {Plural(memos.Count, "memo")} · value at cost {Money.Exact(_memoRows.Sum(r => r.StockValue))}";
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

    private async void EditMemoRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MemoRow row) return;
        var memo = MemoStore.Load().FirstOrDefault(m => m.ClientRef == row.Memo.ClientRef);
        if (memo is null) { Refuse($"{row.MemoNo} is no longer on this PC — it may have been deleted"); await LoadMemosAsync(); return; }

        var dialog = new MemoDialog(_invoice.Buyers, _invoice.Brokers, memo, mode: MemoMode.Edit,
                                    onlyLine: row.Item.LineKey) { Owner = this };
        // Next saves the edit and moves on to its print adjustment; Cancel there keeps the edit.
        dialog.ShowDialog();
        if (dialog.Result is not { } saved) return;
        Say(dialog.Outcome ?? $"{saved.MemoNo} updated · {saved.Lines.Sum(l => l.WeightCt):N4} ct held out of stock", ok: true);
        await LoadMemosAsync();
    }

    private async void DeleteMemoRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MemoRow row) return;
        string bucket = $"{row.GradeShort} × {row.SizeShort}";
        if (!AppDialog.Confirm(this, "Delete memo line",
                $"Delete {bucket} · {row.MemoCt:N4} ct from {row.MemoNo}?",
                $"{row.MemoCt:N4} ct go back to stock.",
                [("Memo", row.MemoNo), ("Buyer", row.BuyerName), ("Bucket", bucket), ("Carats", $"{row.MemoCt:N4}")],
                row.Memo.Lines.Count == 1 ? "This is the memo's only line, so the memo goes too." : null,
                null, null, "Delete", "Keep"))
            return;

        if (await Repo.ReleaseLineAsync(row.Memo.ClientRef, row.Item.LineKey) is { } refused)
        {
            AppDialog.Refused(this, "Memo line not deleted", "The carats could not be given back to stock.",
                              refused, [], null, null, "Nothing was changed. Try again.");
            return;
        }

        try { MemoStore.RemoveLine(row.Memo.ClientRef, row.Item.LineKey); }
        catch (Exception ex)
        {
            Refuse($"The carats went back to stock, but the memo list on this PC could not be updated — {ex.Message}");
        }
        Say($"{bucket} · {row.MemoCt:N4} ct returned to stock from {row.MemoNo}", ok: true);
        await LoadMemosAsync();
    }

    private void ExportMemo_Click(object sender, RoutedEventArgs e) =>
        Say(Reports.ExportGrid(MemoGrid, "memos") ?? "", ok: true);
}

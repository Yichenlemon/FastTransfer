using System;
using System.Collections.ObjectModel;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FastTransfer.Views;

public sealed partial class HomePage : Page
{
    private sealed class RecentRow
    {
        public string Title { get; set; } = string.Empty;
        public string Sub { get; set; } = string.Empty;
    }

    public HomePage()
    {
        InitializeComponent();
        try { Refresh(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void Refresh()
    {
        var db = DatabaseService.Current;

        var transfers = db.QueryTransferHistory(limit: 50);
        StatTransfers.Text = transfers.Count.ToString();

        try { StatIndex.Text = db.CountIndex().ToString(); }
        catch { StatIndex.Text = "0"; }

        var workflows = db.LoadWorkflows();
        StatWorkflows.Text = workflows.Count.ToString();

        var bookmarks = db.GetBookmarks();
        StatBookmarks.Text = bookmarks.Count.ToString();

        var recentList = new ObservableCollection<RecentRow>();
        foreach (var t in transfers)
        {
            recentList.Add(new RecentRow
            {
                Title = $"{t.Source}  →  {t.Target}",
                Sub = $"{t.Status} · {FileEntryHuman(t.Bytes)} · {t.Count} 项 · {t.StartedAt:yyyy-MM-dd HH:mm}"
            });
        }
        RecentList.ItemsSource = recentList;

        var pathList = new ObservableCollection<RecentRow>();
        foreach (var p in db.GetRecent(limit: 10))
        {
            pathList.Add(new RecentRow { Title = p.Path, Sub = p.OpenedAt.ToString("yyyy-MM-dd HH:mm") });
        }
        RecentPaths.ItemsSource = pathList;
    }

    private static string FileEntryHuman(long bytes) => Models.FileEntry.HumanizeBytes(bytes);

    private void ShowError(string msg)
    {
        AppLog.Error("HomePage", "首页加载失败: " + msg);
        HomeInfo.Message = msg;
        HomeInfo.IsOpen = true;
    }
}
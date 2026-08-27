using System;
using System.Collections.ObjectModel;
using System.Linq;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI;

namespace FastTransfer.Views;

public sealed partial class LogsPage : Page
{
    private sealed class LogRow
    {
        public string Time { get; set; } = string.Empty;
        public string Level { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public Brush LevelBrush { get; set; } = new SolidColorBrush(Colors.Gray);
    }

    private readonly ObservableCollection<LogRow> _rows = new();
    private bool _autoRefresh = true;
    private string _filter = string.Empty;

    public LogsPage()
    {
        InitializeComponent();
        LogList.ItemsSource = _rows;
        Loaded += (_, _) =>
        {
            AppLog.Recorded += OnRecorded;
            Refresh();
        };
        Unloaded += (_, _) => AppLog.Recorded -= OnRecorded;
    }

    private void OnRecorded(LogRecord rec)
    {
        if (!_autoRefresh) return;
        // marshal to UI thread
        var dispatcher = DispatcherQueue;
        dispatcher.TryEnqueue(() =>
        {
            AddRow(rec);
            Prune();
        });
    }

    private void AddRow(LogRecord rec)
    {
        if (!string.IsNullOrEmpty(_filter) && !(rec.Message + rec.Source).Contains(_filter, StringComparison.OrdinalIgnoreCase))
            return;
        _rows.Insert(0, new LogRow
        {
            Time = rec.CreatedAt.ToString("HH:mm:ss.fff"),
            Level = rec.Level,
            Source = rec.Source,
            Message = rec.Message,
            LevelBrush = BrushFor(rec.Level)
        });
    }

    private static Brush BrushFor(string level) => level switch
    {
        "Error" => new SolidColorBrush(Colors.Crimson),
        "Warning" => new SolidColorBrush(Colors.Orange),
        "Debug" => new SolidColorBrush(Colors.DimGray),
        "Verbose" => new SolidColorBrush(Colors.Gray),
        _ => new SolidColorBrush(Colors.SteelBlue)
    };

    private void Prune()
    {
        while (_rows.Count > 3000) _rows.RemoveAt(_rows.Count - 1);
        CountText.Text = $"{_rows.Count} 条";
    }

    private void Refresh()
    {
        try
        {
            var fromDb = DatabaseService.Current.QueryLogs(limit: 400);
            _rows.Clear();
            foreach (var (created, level, source, msg) in fromDb)
            {
                _rows.Add(new LogRow
                {
                    Time = created.ToString("HH:mm:ss.fff"),
                    Level = level,
                    Source = source,
                    Message = msg,
                    LevelBrush = BrushFor(level)
                });
            }
            Prune();
        }
        catch (Exception ex)
        {
            AppLog.Error("LogsPage", ex, "读取日志失败");
        }
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        _filter = FilterBox.Text.Trim();
        Refresh();
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => Refresh();

    private void OnAutoRefresh(object sender, RoutedEventArgs e)
    {
        _autoRefresh = !_autoRefresh;
        if (sender is Button b) b.Content = _autoRefresh ? "暂停实时" : "恢复实时";
    }
}
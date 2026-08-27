using System.ComponentModel;
using System.Runtime.CompilerServices;
using FastTransfer.Models;
using Microsoft.UI.Xaml.Media;

namespace FastTransfer.Views;

/// <summary>
/// 传输列表中的一行：把 TransferItem 的运行时状态同步为可绑定的 UI 快照。
/// Sync() 必须只在 UI 线程调用（由页面定时器驱动）。
/// </summary>
public sealed class FileRow : INotifyPropertyChanged
{
    private static readonly SolidColorBrush PendingBrush = new(Windows.UI.Color.FromArgb(255, 130, 140, 160));
    private static readonly SolidColorBrush CopyingBrush = new(Windows.UI.Color.FromArgb(255, 0x7C, 0x6C, 0xFF));
    private static readonly SolidColorBrush DoneBrush = new(Windows.UI.Color.FromArgb(255, 0x2F, 0xA9, 0x6B));
    private static readonly SolidColorBrush SkippedBrush = new(Windows.UI.Color.FromArgb(255, 0x9A, 0xA3, 0xB2));
    private static readonly SolidColorBrush FailedBrush = new(Windows.UI.Color.FromArgb(255, 0xE5, 0x48, 0x4D));

    private readonly TransferItem _item;

    private string _statusText = "等待中";
    private Brush _statusBrush = PendingBrush;
    private double _percent;
    private string _speedText = "";

    public FileRow(TransferItem item)
    {
        _item = item;
    }

    public string Name => _item.FileName;
    public string SizeText => DeviceInfo.FormatBytes(_item.Size);

    public string StatusText
    {
        get => _statusText;
        private set { if (_statusText != value) { _statusText = value; OnPropertyChanged(); } }
    }

    public Brush StatusBrush
    {
        get => _statusBrush;
        private set { if (!ReferenceEquals(_statusBrush, value)) { _statusBrush = value; OnPropertyChanged(); } }
    }

    public double Percent
    {
        get => _percent;
        private set { if (Math.Abs(_percent - value) > 0.1) { _percent = value; OnPropertyChanged(); } }
    }

    public string SpeedText
    {
        get => _speedText;
        private set { if (_speedText != value) { _speedText = value; OnPropertyChanged(); } }
    }

    /// <summary>把底层项的最新状态同步到本行（仅 UI 线程调用）。</summary>
    public void Sync()
    {
        switch (_item.Status)
        {
            case CopyStatus.Pending:
                StatusText = "等待中"; StatusBrush = PendingBrush; break;
            case CopyStatus.Copying:
                StatusText = "复制中"; StatusBrush = CopyingBrush; break;
            case CopyStatus.Done:
                StatusText = "已完成"; StatusBrush = DoneBrush; break;
            case CopyStatus.Skipped:
                StatusText = "已跳过"; StatusBrush = SkippedBrush; break;
            case CopyStatus.Failed:
                StatusText = "失败"; StatusBrush = FailedBrush; break;
        }

        Percent = _item.Size > 0 ? Math.Min(100.0, _item.Copied * 100.0 / _item.Size) : 0;
        SpeedText = _item.Speed > 0 ? DeviceInfo.FormatBytes((long)_item.Speed) + "/s" : "";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

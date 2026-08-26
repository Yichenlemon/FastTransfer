using System;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FastTransfer.Views;

/// <summary>设置页：传输参数 / 校验策略 / 界面主题，保存到 AppSettings（JSON）。</summary>
public sealed partial class SettingsPage : Page
{
    private static readonly int[] BufferKbs = { 256, 512, 1024, 2048, 4096 };

    public SettingsPage()
    {
        InitializeComponent();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        var s = AppSettings.Current;
        ParallelismBox.Value = s.Parallelism;
        BufferBox.SelectedIndex = Math.Clamp(Array.IndexOf(BufferKbs, s.BufferSizeKb), 0, BufferKbs.Length - 1);
        OverwriteRadios.SelectedIndex = (int)s.OverwriteMode;
        VerifyRadios.SelectedIndex = (int)s.VerifyMode;
        RetriesBox.Value = s.MaxRetries;
        RetryDelayBox.Value = s.RetryDelayMs;
        PreserveTimestampsToggle.IsOn = s.PreserveTimestamps;
        ResumeBrokenToggle.IsOn = s.ResumeBroken;
        EnableMultiDeviceToggle.IsOn = s.EnableMultiDevice;
        PerDeviceParallelismBox.Value = s.PerDeviceParallelism;
        UiModeBox.SelectedIndex = s.UseFileManager ? 0 : 1;
        UseSystemThemeToggle.IsOn = s.UseSystemTheme;
        ThemeRadios.SelectedIndex = s.UseSystemTheme ? 0 : s.Theme == AppTheme.Dark ? 1 : 0;
        AdbPathBox.Text = s.AdbPath;
        EnableMtpToggle.IsOn = s.EnableMtp;
        UpdateThemeEnabled();
    }

    private void OnUseSystemThemeToggled(object sender, RoutedEventArgs e)
    {
        UpdateThemeEnabled();
        if (UseSystemThemeToggle.IsOn) ThemeRadios.SelectedIndex = 0;
    }

    private void UpdateThemeEnabled() => ThemeRadios.IsEnabled = !UseSystemThemeToggle.IsOn;

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var s = AppSettings.Current;
        s.Parallelism = Math.Clamp((int)Math.Round(ParallelismBox.Value), 1, 16);
        s.BufferSizeKb = BufferKbs[Math.Clamp(BufferBox.SelectedIndex, 0, BufferKbs.Length - 1)];
        s.OverwriteMode = (OverwriteMode)Math.Clamp(OverwriteRadios.SelectedIndex, 0, 2);
        s.VerifyMode = (VerifyMode)Math.Clamp(VerifyRadios.SelectedIndex, 0, 2);
        s.MaxRetries = Math.Clamp((int)Math.Round(RetriesBox.Value), 0, 10);
        s.RetryDelayMs = Math.Clamp((int)Math.Round(RetryDelayBox.Value), 100, 5000);
        s.PreserveTimestamps = PreserveTimestampsToggle.IsOn;
        s.ResumeBroken = ResumeBrokenToggle.IsOn;
        s.EnableMultiDevice = EnableMultiDeviceToggle.IsOn;
        s.PerDeviceParallelism = Math.Clamp((int)Math.Round(PerDeviceParallelismBox.Value), 1, 8);
        s.UseFileManager = UiModeBox.SelectedIndex == 0;
        s.UseSystemTheme = UseSystemThemeToggle.IsOn;
        s.Theme = UseSystemThemeToggle.IsOn ? AppTheme.Default
            : ThemeRadios.SelectedIndex == 1 ? AppTheme.Dark : AppTheme.Light;
        s.AdbPath = AdbPathBox.Text.Trim();
        s.EnableMtp = EnableMtpToggle.IsOn;
        s.Save();

        App.ApplyTheme();
        // UI 形态切换 → 立即导航回首页（文件管理器 / 队列式）
        if (App.MainWindowInstance is MainWindow mw) mw.ApplyUiMode();
        ShowDialog("设置已保存", "设置已保存并立即生效。");
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        var s = AppSettings.Current;
        s.Parallelism = 4;
        s.BufferSizeKb = 1024;
        s.OverwriteMode = OverwriteMode.Rename;
        s.VerifyMode = VerifyMode.Size;
        s.MaxRetries = 3;
        s.RetryDelayMs = 800;
        s.PreserveTimestamps = true;
        s.UseSystemTheme = true;
        s.Theme = AppTheme.Default;
        s.Save();

        OnPageLoaded(sender, e);
        App.ApplyTheme();
        ShowDialog("已恢复默认", "已恢复默认设置并生效。");
    }

    private void OnDetectAdb(object sender, RoutedEventArgs e)
    {
        try
        {
            var p = AdbSession.LocateAdb(AppSettings.Current.AdbPath);
            if (p == null)
            {
                AdbPathBox.Text = "";
                AdbDetectHint.Text = "未找到 adb.exe。请安装 Android Platform Tools，或手动填写 adb.exe 完整路径。";
            }
            else
            {
                AdbPathBox.Text = p;
                AdbDetectHint.Text = "已找到：" + p + "（已填入，保存后生效；重启应用后自动启用 ADB 设备）";
            }
        }
        catch (Exception ex)
        {
            AdbDetectHint.Text = "检测失败：" + ex.Message;
        }
    }

    private void ShowDialog(string title, string content)
    {
        if (XamlRoot == null) return;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            CloseButtonText = "确定",
            XamlRoot = XamlRoot
        };
        _ = dialog.ShowAsync();
    }
}

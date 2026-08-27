using System;
using System.Collections.Generic;
using System.Linq;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FastTransfer.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => { LoadSettings(); LoadMenuConfig(); };
    }

    private void LoadSettings()
    {
        try
        {
            var s = AppSettings.Current;
            ThemeBox.SelectedIndex = s.UseSystemTheme ? 0 : (int)Math.Clamp((int)s.Theme, 1, 2);
            ReduceMotionSwitch.IsOn = s.ReduceMotion;
            DefaultOpBox.SelectedIndex = s.DefaultOperation == "Move" ? 1 : 0;
            ConflictBox.SelectedIndex = ConflictIndex(s.ConflictPolicy);
            ResumeSwitch.IsOn = s.EnableResume;
            VerifySwitch.IsOn = s.EnableVerify;
            WatchdogBox.Value = Math.Clamp(s.WatchdogTimeoutSec, 5, 3600);
            AdbPathBox.Text = s.AdbPath;
            TarStreamSwitch.IsOn = s.AdbUseTarStream;
            MtpSwitch.IsOn = s.EnableMtp;
            FileManagerHomeSwitch.IsOn = s.UseFileManagerHome;
        }
        catch (Exception ex)
        {
            AppLog.Error("SettingsPage", ex, "加载设置失败");
        }
    }

    private static int ConflictIndex(string policy)
    {
        return policy switch
        {
            "Overwrite" => 1,
            "Skip" => 2,
            "Rename" => 3,
            _ => 0
        };
    }

    private string ConflictPolicy()
    {
        return ConflictBox.SelectedIndex switch
        {
            1 => "Overwrite",
            2 => "Skip",
            3 => "Rename",
            _ => "Ask"
        };
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = AppSettings.Current;
            s.UseSystemTheme = ThemeBox.SelectedIndex == 0;
            s.Theme = ThemeBox.SelectedIndex switch { 1 => AppTheme.Light, 2 => AppTheme.Dark, _ => AppTheme.System };
            s.ReduceMotion = ReduceMotionSwitch.IsOn;
            s.DefaultOperation = DefaultOpBox.SelectedIndex == 1 ? "Move" : "Copy";
            s.ConflictPolicy = ConflictPolicy();
            s.EnableResume = ResumeSwitch.IsOn;
            s.EnableVerify = VerifySwitch.IsOn;
            if (!double.IsNaN(WatchdogBox.Value))
                s.WatchdogTimeoutSec = (int)Math.Clamp((int)WatchdogBox.Value, 5, 3600);
            s.AdbPath = AdbPathBox.Text.Trim();
            s.AdbUseTarStream = TarStreamSwitch.IsOn;
            s.EnableMtp = MtpSwitch.IsOn;
            s.UseFileManagerHome = FileManagerHomeSwitch.IsOn;

            App.ApplyTheme();
            SettingsInfo.Title = "设置已保存";
            SettingsInfo.Message = "将应用到应用各处。";
            SettingsInfo.IsOpen = true;
            AppLog.Info("Settings", "设置已保存");
        }
        catch (Exception ex)
        {
            AppLog.Error("SettingsPage", ex, "保存设置失败");
            SettingsInfo.Severity = InfoBarSeverity.Error;
            SettingsInfo.Title = "保存失败";
            SettingsInfo.Message = ex.Message;
            SettingsInfo.IsOpen = true;
        }
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        try
        {
            var db = DatabaseService.Current;
            foreach (var (key, _) in db.AllSettings())
                db.SetSetting(key, null);
            AppSettings.Current.ClearCache();
            LoadSettings();
            App.ApplyTheme();
            SettingsInfo.Severity = InfoBarSeverity.Success;
            SettingsInfo.Title = "已还原默认";
            SettingsInfo.Message = "应用启动后生效的默认值已还原，请点击保存确认。";
            SettingsInfo.IsOpen = true;
        }
        catch (Exception ex)
        {
            AppLog.Error("SettingsPage", ex, "还原设置失败");
        }
    }

    // ============================ 右键菜单配置（存 SQLite） ============================

    private void LoadMenuConfig()
    {
        try
        {
            _menuItems = new System.Collections.ObjectModel.ObservableCollection<MenuCommandConfig>(
                MenuConfigService.Current.Load("pane"));
            MenuList.ItemsSource = _menuItems;
        }
        catch (Exception ex)
        {
            AppLog.Error("SettingsPage", ex, "加载右键菜单配置失败");
        }
    }

    private System.Collections.ObjectModel.ObservableCollection<MenuCommandConfig>? _menuItems;

    /// <summary>开关某项：立即写库，无需重启。</summary>
    private void OnMenuToggle(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is ToggleSwitch { DataContext: MenuCommandConfig cfg })
                MenuConfigService.Current.SetEnabled(cfg.Id, cfg.Enabled);
        }
        catch (Exception ex) { AppLog.Error("SettingsPage", ex, "开关右键菜单项失败"); }
    }

    /// <summary>拖动排序完成后：把列表当前顺序整组写库。</summary>
    private void OnMenuDragCompleted(UIElement sender, DragItemsCompletedEventArgs e)
    {
        try
        {
            if (_menuItems != null)
                MenuConfigService.Current.SaveGroup("pane", _menuItems.ToList());
        }
        catch (Exception ex) { AppLog.Error("SettingsPage", ex, "保存右键菜单顺序失败"); }
    }

    /// <summary>还原默认菜单：清空该组并触发重新播种，再刷新列表。</summary>
    private void OnMenuResetDefault(object sender, RoutedEventArgs e)
    {
        try
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = AppPaths.DbFile,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM context_menu WHERE [Group]='pane';";
            cmd.ExecuteNonQuery();

            LoadMenuConfig(); // 首次读取时自动重新播种
            SettingsInfo.Severity = InfoBarSeverity.Success;
            SettingsInfo.Title = "已还原默认菜单";
            SettingsInfo.Message = "需要时请点击保存确认。";
            SettingsInfo.IsOpen = true;
        }
        catch (Exception ex)
        {
            AppLog.Error("SettingsPage", ex, "还原默认菜单失败");
            SettingsInfo.Severity = InfoBarSeverity.Error;
            SettingsInfo.Title = "还原失败";
            SettingsInfo.Message = ex.Message;
            SettingsInfo.IsOpen = true;
        }
    }
}
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FastTransfer.Models;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Microsoft.UI.Text;
using Windows.UI.Text;

namespace FastTransfer.Views;

/// <summary>批量重命名页：左侧 目录 + 规则栈 + 规则配置编辑器 + Unicode 符号面板；
/// 右侧实时预览（原名→新名，冲突高亮），应用后真正落盘并统计成功/失败，支持撤销。
/// UI 用 WinUI3 标准控件与 ThemeResource；所有事件 try-catch + InfoBar。</summary>
public sealed partial class RenameToolPage : Page
{
    private readonly RenameEngine _engine = new();
    private readonly ObservableCollection<RuleVm> _rules = new();
    private readonly ObservableCollection<PreviewRowVm> _preview = new();

    private readonly List<(string Full, string Parent, string Name, bool IsDir)> _entries = new();
    private string _dir = string.Empty;
    private RuleVm? _selected;

    public RenameToolPage()
    {
        InitializeComponent();
        RulesList.ItemsSource = _rules;
        PreviewList.ItemsSource = _preview;

        TypeCombo.Items.Add(new ComboBoxItem { Content = "查找替换", Tag = RenameRuleType.FindReplace });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "清理空白 / 符号", Tag = RenameRuleType.TrimWhitespace });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "添加前后缀", Tag = RenameRuleType.AddPrefixSuffix });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "定位插入", Tag = RenameRuleType.InsertAtPosition });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "自动编号", Tag = RenameRuleType.AutoNumber });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "修改扩展名", Tag = RenameRuleType.ChangeExtension });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "大小写转换", Tag = RenameRuleType.ChangeCase });
        TypeCombo.Items.Add(new ComboBoxItem { Content = "插入 Unicode", Tag = RenameRuleType.InsertUnicode });

        CaseCombo.Items.Add(new ComboBoxItem { Content = "小写", Tag = CaseMode.Lower });
        CaseCombo.Items.Add(new ComboBoxItem { Content = "大写", Tag = CaseMode.Upper });
        CaseCombo.Items.Add(new ComboBoxItem { Content = "首字母大写", Tag = CaseMode.Title });

        RulesList.SelectionChanged += OnRulesSelectionChanged;
        // 拖动排序/增删规则都会触发集合变更 → 实时刷新预览与应用可用性。
        _rules.CollectionChanged += (_, _) => { try { RefreshPreviews(); } catch { } };
        BuildUnicodePanel();

        Loaded += (_, _) =>
        {
            try
            {
                if (_rules.Count == 0) AddRule();
            }
            catch (Exception ex) { ShowError(ex.Message); }
        };
    }

    #region 目录加载

    private static void InitPicker(object picker)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance!);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
    }

    private void OnDirKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        try
        {
            if (e.Key != VirtualKey.Enter) return;
            _ = LoadDirAsync(DirBox.Text.Trim());
            e.Handled = true;
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void OnBrowse(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitPicker(picker);
            var f = await picker.PickSingleFolderAsync();
            if (f != null) await LoadDirAsync(f.Path);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task LoadDirAsync(string dir)
    {
        dir = dir.Trim();
        if (string.IsNullOrEmpty(dir)) { ShowError("请输入目录路径。"); return; }
        if (!Directory.Exists(RenameEngine.Pre(dir))) { ShowError($"目录不存在: {dir}"); return; }
        _dir = dir;
        DirBox.Text = dir;
        bool recurse = RecurseSwitch.IsOn;
        var exts = ParseExts(ExtFilterBox.Text);
        try
        {
            var list = await Task.Run(() =>
            {
                var r = new List<(string Full, string Parent, string Name, bool IsDir)>();
                var root = new DirectoryInfo(RenameEngine.Pre(dir));
                var opt = recurse ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (var fsi in root.EnumerateFileSystemInfos("*", opt))
                {
                    bool isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
                    // 扩展名过滤只对文件生效；目录始终纳入。
                    if (!isDir && exts.Count > 0 && !ExtMatches(fsi.Name, exts)) continue;
                    string full = RenameEngine.Unpre(fsi.FullName);
                    var parent = Path.GetDirectoryName(full) ?? dir;
                    r.Add((full, parent, fsi.Name, isDir));
                }
                return r.OrderBy(x => x.Full, StringComparer.OrdinalIgnoreCase).ToList();
            });
            _entries.Clear();
            _entries.AddRange(list);
            RefreshPreviews();
            LoadedCount.Text = $"共 {_entries.Count} 项";
            DatabaseService.Current.TouchRecent(dir, null);
        }
        catch (Exception ex)
        {
            AppLog.Error("Rename", ex, $"加载目录失败: {dir}");
            ShowError($"无法读取 {dir}: {ex.Message}");
        }
    }

    /// <summary>把 “.jpg;.png” / “jpg,png” 解析为不带点的扩展名集合。</summary>
    private static HashSet<string> ParseExts(string s)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(s)) return set;
        foreach (var part in s.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = part.Trim().TrimStart('.');
            if (p.Length > 0) set.Add(p);
        }
        return set;
    }

    private static bool ExtMatches(string name, IReadOnlyCollection<string> exts)
        => exts.Contains(Path.GetExtension(name).TrimStart('.') , StringComparer.OrdinalIgnoreCase);

    /// <summary>递归开关 / 扩展名过滤变化 → 重新扫描目录（_dir 未设置时静默忽略，避免启动期误触发）。</summary>
    private void OnReloadToggle(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_dir)) _ = LoadDirAsync(_dir);
    }

    private void OnExtFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_dir)) _ = LoadDirAsync(_dir);
    }

    #endregion

    #region 规则栈管理

    private void OnRulesSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try { SelectRule(RulesList.SelectedItem as RuleVm); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void SelectRule(RuleVm? vm)
    {
        _selected = vm;
        if (vm == null)
        {
            EditorPanel.Visibility = Visibility.Collapsed;
            NoSelectionHint.Visibility = Visibility.Visible;
            return;
        }
        NoSelectionHint.Visibility = Visibility.Collapsed;
        _loadingEditor = true;
        try
        {
            var t = vm.Rule.Type;
            TypeCombo.SelectedIndex = TypeIndex(t);
            CaseCombo.SelectedIndex = t == RenameRuleType.ChangeCase ? CaseIndex(vm.Rule.Case) : 0;
        }
        finally { _loadingEditor = false; }
        ApplyEditorVisibility(vm.Rule.Type);
        LoadEditor(vm.Rule);
    }

    private void OnAddRule(object sender, RoutedEventArgs e)
    {
        try { AddRule(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void AddRule()
    {
        var vm = new RuleVm(new RenameRule { Type = RenameRuleType.FindReplace });
        _rules.Add(vm);
        RulesList.SelectedItem = vm;
    }

    private void OnDeleteRule(object sender, RoutedEventArgs e)
    {
        try
        {
            int i = RulesList.SelectedIndex;
            if (i < 0) return;
            _rules.RemoveAt(i);
            if (i >= _rules.Count) SelectRule(_rules.Count > 0 ? _rules[^1] : null);
            else SelectRule(i < _rules.Count ? _rules[i] : null);
            RefreshPreviews();
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    #endregion

    #region 编辑器绑定（写回规则）

    private bool _loadingEditor;

    private void OnTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (_loadingEditor || _selected == null) return;
            if (TypeCombo.SelectedItem is not ComboBoxItem it || it.Tag is not RenameRuleType t) return;
            _selected.Rule.Type = t;
            ApplyEditorVisibility(t);
            LoadEditor(_selected.Rule);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnFindText(object sender, TextChangedEventArgs e)
    {
        if (_loadingEditor || _selected == null) return;
        _selected.Rule.Find = FindBox.Text;
        AfterParamChange();
    }
    private void OnReplaceText(object sender, TextChangedEventArgs e)
    {
        if (_loadingEditor || _selected == null) return;
        _selected.Rule.Replace = ReplaceBox.Text;
        AfterParamChange();
    }
    private void OnPrefixText(object sender, TextChangedEventArgs e)
    {
        if (_loadingEditor || _selected == null) return;
        _selected.Rule.Prefix = PrefixBox.Text;
        AfterParamChange();
    }
    private void OnSuffixText(object sender, TextChangedEventArgs e)
    {
        if (_loadingEditor || _selected == null) return;
        _selected.Rule.Suffix = SuffixBox.Text;
        AfterParamChange();
    }
    private void OnInsertText(object sender, TextChangedEventArgs e)
    {
        if (_loadingEditor || _selected == null) return;
        _selected.Rule.InsertText = InsertTextBox.Text;
        AfterParamChange();
    }
    private void OnInsertIndexChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loadingEditor || _selected == null || double.IsNaN(args.NewValue)) return;
        _selected.Rule.InsertIndex = (int)args.NewValue;
        AfterParamChange();
    }
    private void OnNumStartChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loadingEditor || _selected == null || double.IsNaN(args.NewValue)) return;
        _selected.Rule.NumberStart = (int)args.NewValue;
        AfterParamChange();
    }
    private void OnNumStepChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loadingEditor || _selected == null || double.IsNaN(args.NewValue)) return;
        _selected.Rule.NumberStep = Math.Max(1, (int)args.NewValue);
        AfterParamChange();
    }
    private void OnNumDigitsChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loadingEditor || _selected == null || double.IsNaN(args.NewValue)) return;
        _selected.Rule.NumberDigits = Math.Max(1, (int)args.NewValue);
        AfterParamChange();
    }
    private void OnExtText(object sender, TextChangedEventArgs e)
    {
        if (_loadingEditor || _selected == null) return;
        _selected.Rule.Extension = ExtBox.Text.Trim();
        AfterParamChange();
    }
    private void OnCaseChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (_loadingEditor || _selected == null) return;
            if (CaseCombo.SelectedItem is ComboBoxItem it && it.Tag is CaseMode m)
            {
                _selected.Rule.Case = m;
                AfterParamChange();
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }
    private void OnUnicodeText(object sender, TextChangedEventArgs e)
    {
        if (_loadingEditor || _selected == null) return;
        _selected.Rule.UnicodeChars = UnicodeBox.Text;
        AfterParamChange();
    }
    private void OnAnyRuleParam(object sender, RoutedEventArgs e)
    {
        if (_loadingEditor || _selected == null) return;
        _selected.Rule.TrimSpaces = TrimSpacesCheck.IsChecked == true;
        _selected.Rule.TrimRepeatedSymbols = TrimSymbolCheck.IsChecked == true;
        _selected.Rule.NumberBeforeExt = NumBeforeExt.IsChecked == true;
        _selected.Rule.UseRegex = RegexBox.IsChecked == true;
        AfterParamChange();
    }

    /// <summary>参数写回后：刷新摘要与预览，并检查是否可应用。</summary>
    private void AfterParamChange()
    {
        _selected?.RaiseSummary();
        RefreshPreviews();
    }

    /// <summary>把规则字段同步到编辑器控件（供选中/改类型时调用）。</summary>
    private void LoadEditor(RenameRule r)
    {
        _loadingEditor = true;
        try
        {
            FindBox.Text = r.Find;
            ReplaceBox.Text = r.Replace;
            RegexBox.IsChecked = r.UseRegex;
            TrimSpacesCheck.IsChecked = r.TrimSpaces;
            TrimSymbolCheck.IsChecked = r.TrimRepeatedSymbols;
            PrefixBox.Text = r.Prefix;
            SuffixBox.Text = r.Suffix;
            InsertIndexNum.Value = r.InsertIndex;
            InsertTextBox.Text = r.InsertText;
            NumStart.Value = r.NumberStart;
            NumStep.Value = r.NumberStep;
            NumDigits.Value = r.NumberDigits;
            NumBeforeExt.IsChecked = r.NumberBeforeExt;
            ExtBox.Text = r.Extension;
            CaseCombo.SelectedIndex = r.Type == RenameRuleType.ChangeCase ? CaseIndex(r.Case) : 0;
            UnicodeBox.Text = r.UnicodeChars;
        }
        finally { _loadingEditor = false; }
        RefreshPreviews();
    }

    /// <summary>按规则类型显示/隐藏对应参数分组与 Unicode 面板。</summary>
    private void ApplyEditorVisibility(RenameRuleType t)
    {
        FindGroup.Visibility = Vis(t == RenameRuleType.FindReplace);
        TrimGroup.Visibility = Vis(t == RenameRuleType.TrimWhitespace);
        PrefGroup.Visibility = Vis(t == RenameRuleType.AddPrefixSuffix);
        InsertGroup.Visibility = Vis(t == RenameRuleType.InsertAtPosition);
        NumGroup.Visibility = Vis(t == RenameRuleType.AutoNumber);
        ExtGroup.Visibility = Vis(t == RenameRuleType.ChangeExtension);
        CaseGroup.Visibility = Vis(t == RenameRuleType.ChangeCase);
        UniGroup.Visibility = Vis(t == RenameRuleType.InsertUnicode);
    }

    private static Visibility Vis(bool b) => b ? Visibility.Visible : Visibility.Collapsed;

    private static int TypeIndex(RenameRuleType t) => (int)(uint)t < 8 ? (int)t : 0;
    private static int CaseIndex(CaseMode c) => c switch { CaseMode.Upper => 1, CaseMode.Title => 2, _ => 0 };

    #endregion

    #region 预览 / 应用 / 撤销

    private void RefreshPreviews()
    {
        try
        {
            _preview.Clear();
            bool any = false;
            if (!string.IsNullOrEmpty(_dir) && _entries.Count > 0 && _rules.Count > 0)
            {
                var entries = _entries.Select(x => (x.Parent, x.Name, x.IsDir)).ToList();
                var built = _engine.BuildPreviewsFromEntries(entries, _rules.Select(r => r.Rule).ToList());
                foreach (var p in built)
                {
                    _preview.Add(new PreviewRowVm(p));
                    if (p.Changed) any = true;
                }
            }
            ApplyBtn.IsEnabled = any && !string.IsNullOrEmpty(_dir);
        }
        catch (Exception ex)
        {
            AppLog.Error("Rename", ex, "预览刷新失败");
            ShowError($"预览刷新失败: {ex.Message}");
        }
    }

    private async void OnApply(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrEmpty(_dir) || _entries.Count == 0 || _preview.Count == 0) return;
            var batch = new List<(string Old, string New)>();
            for (int i = 0; i < _entries.Count; i++)
            {
                var p = _preview[i];
                if (!p.Data.Changed) continue;
                var newFull = Path.Combine(_entries[i].Parent, p.Data.Candidate);
                batch.Add((_entries[i].Full, newFull));
            }
            if (batch.Count == 0) { SetBanner(InfoBarSeverity.Informational, "无需重命名", "没有产生任何新名字。"); return; }

            var res = await Task.Run(() => _engine.ApplyBatch(batch));
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"成功 {res.Success} 项，失败 {res.Fail} 项。");
            if (res.Errors.Count > 0)
            {
                sb.AppendLine("失败原因：");
                foreach (var x in res.Errors) sb.AppendLine("· " + x);
            }
            ResultText.Text = sb.ToString();
            AppLog.Info("Rename", $"批量重命名成功 {res.Success} 失败 {res.Fail} @ {_dir}");
            SetBanner(res.Fail == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                "重命名完成", $"成功 {res.Success}，失败 {res.Fail}。");

            await LoadDirAsync(_dir);   // 重新枚举以反映磁盘状态
        }
        catch (Exception ex)
        {
            AppLog.Error("Rename", ex, "应用重命名失败");
            ShowError($"应用失败: {ex.Message}");
        }
    }

    private async void OnUndo(object sender, RoutedEventArgs e)
    {
        try
        {
            var msgs = await Task.Run(() => _engine.Undo());
            if (msgs.Count == 0) { SetBanner(InfoBarSeverity.Informational, "撤销", "没有可撤销的记录。"); return; }
            ResultText.Text = string.Join("\n", msgs.Take(8));
            SetBanner(InfoBarSeverity.Success, "已撤销", $"撤销 {msgs.Count} 项。");
            await LoadDirAsync(_dir);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    #endregion

    #region Unicode 符号面板

    private sealed record UnicodeCategory(string Name, string Chars);

    private void BuildUnicodePanel()
    {
        var rows = new List<UnicodeCategory>
        {
            new("箭头", "→←↑↓↔⇒⇐↕↵"),
            new("标点", "—–…«»°•·×÷±¶§"),
            new("图形", "■□▲△●○◆◇★☆♥♦"),
            new("货币 / 版权", "￥€£¥©®™¢$№"),
            new("数字 / 分数", "¹²³¼½¾‰％°†‡"),
            new("拉丁字母", "áàâäéèêëíìîïóòôöúùûüç")
        };

        var panel = new StackPanel { Spacing = 6 };
        foreach (var cat in rows)
        {
            var grp = new StackPanel { Spacing = 2 };
            grp.Children.Add(new TextBlock
            {
                Text = cat.Name,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
            });
            var wrap = new Microsoft.UI.Xaml.Controls.VariableSizedWrapGrid { Orientation = Orientation.Horizontal };
            foreach (var ch in cat.Chars)
            {
                var b = new Button
                {
                    Content = ch.ToString(),
                    FontFamily = new FontFamily("Segoe UI Symbol"),
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(10, 2, 10, 2),
                    Margin = new Thickness(0, 0, 6, 6)
                };
                b.Click += (_, _) =>
                {
                    try { UnicodeBox.Text += ch; }
                    catch (Exception ex) { ShowError(ex.Message); }
                };
                wrap.Children.Add(b);
            }
            grp.Children.Add(wrap);
            panel.Children.Add(grp);
        }
        UnicodePanel.Items.Add(panel);
    }

    #endregion

    #region 提示

    private void ShowError(string msg)
    {
        AppLog.Error("Rename", "操作失败: " + msg);
        PageInfo.Severity = InfoBarSeverity.Error;
        PageInfo.Title = "操作失败";
        PageInfo.Message = msg;
        PageInfo.IsOpen = true;
    }

    private void SetBanner(InfoBarSeverity sev, string title, string msg)
    {
        PageInfo.Severity = sev;
        PageInfo.Title = title;
        PageInfo.Message = msg;
        PageInfo.IsOpen = true;
    }

    #endregion
}

/// <summary>规则列表行 VM：持有 RenameRule 并暴露摘要文本。</summary>
public sealed class RuleVm : INotifyPropertyChanged
{
    public RuleVm(RenameRule rule) { Rule = rule; }

    public RenameRule Rule { get; }

    public string Summary
    {
        get
        {
            var r = Rule;
            return r.Type switch
            {
                RenameRuleType.FindReplace => $"查找替换: {Q(r.Find)}→{Q(r.Replace)}",
                RenameRuleType.TrimWhitespace => "清理空白 / 重复符号",
                RenameRuleType.AddPrefixSuffix => $"前后缀: {Q(r.Prefix)}…{Q(r.Suffix)}",
                RenameRuleType.InsertAtPosition => $"定位插入 @ {r.InsertIndex}: {Q(r.InsertText)}",
                RenameRuleType.AutoNumber => $"自动编号: 起始 {r.NumberStart} 步进 {r.NumberStep} 位 {r.NumberDigits}",
                RenameRuleType.ChangeExtension => $"扩展名: {Q(r.Extension)}",
                RenameRuleType.ChangeCase => $"大小写: {r.Case}",
                RenameRuleType.InsertUnicode => $"插入 Unicode: {Q(r.UnicodeChars)}",
                _ => r.Type.ToString()
            };
        }
    }

    private static string Q(string s) => string.IsNullOrEmpty(s) ? "（空）" : $"\"{s}\"";

    public void RaiseSummary() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>预览行 VM：为 XAML 提供原/新名 + 冲突高亮画刷与字重。</summary>
public sealed class PreviewRowVm
{
    public PreviewRowVm(RenamePreviewItem data) { Data = data; }

    public RenamePreviewItem Data { get; }
    public string Original => Data.Original;
    public string Candidate => Data.Candidate;

    public Brush ConflictBrush
        => Data.Conflict != null
            ? (Brush)Application.Current.Resources["SystemFillColorCautionBrush"]
            : (Data.Changed ? (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
                            : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]);

    public FontWeight CandidateWeight => Data.Changed ? FontWeights.SemiBold : FontWeights.Normal;
}
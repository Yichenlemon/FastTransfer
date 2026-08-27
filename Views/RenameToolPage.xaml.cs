using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using FastTransfer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Msp = Microsoft.Windows.Storage.Pickers;

namespace FastTransfer.Views;

/// <summary>批量重命名预览行（含冲突标记）。</summary>
public sealed class RenameEntry
{
    public required string IndexText { get; init; }
    public required string OldName { get; init; }
    public required string NewName { get; init; }
    public bool HasCollision { get; init; }
    public bool IsUnchanged { get; init; }
    public Brush NameBrush { get; init; } = null!;
}

/// <summary>
/// 高级批量超级重命名（多规则栈）：查找替换 / 清理 / 前后缀 / 定位插入 / 自动编号 / 扩展名 / 大小写，
/// 支持插入跨平台通用的 Unicode 字符，规则可多条按顺序叠加，带实时预览与冲突去重。
/// </summary>
public sealed partial class RenameToolPage : Page
{
    private readonly ObservableCollection<RenameRule> _rules = new();
    private readonly ObservableCollection<string> _files = new();
    private RenameRule? _selected;
    private bool _loadingRule;
    private bool _syncingList;
    private List<string>? _preApplySnapshot; // 撤销用

    // 跨平台通用 Unicode 字符集（精选实用，排除 emoji 与高级数学符号）
    private static readonly string[] UnicodeCommon =  // 常用符号
    {
        "★","☆","✦","✧","•","◦","▪","▫","□","■","○","●","◆","◇","▲","△",
        "✓","✔","✕","✖","✗","✘","※","❖","❀","✿","❁","❃","❋","❆",
        "✪","✫","✬","✭","✮","✯","✰","✹","✺","◈","◎","◉",
        "♥","♡","♦","♢","♣","♧","♠","♤",
        "♩","♪","♫","♬","♭","♮","♯",
        "☘","❄","❅","❆","✉","☎","☏"
    };

    private static readonly string[] UnicodeDecor =  // 装饰符号
    {
        "❀","✿","❁","❃","❋","❆","✪","✫","✬","✭","✮","✯","✰",
        "✹","✺","◈","◆","◇","◉","◎","●","○","◦","•",
        "❖","✦","✧","⋇","✳","✴","✵","✶","✷","✸",
        "☀","☁","☂","☃","☄","♨","✾","✽",
        "✿","❀","❁","❃","❋","❆","✹","✺"
    };

    private static readonly string[] UnicodeArrow =  // 箭头/线型
    {
        "↑","↓","→","←","↔","↕","↖","↗","↘","↙",
        "⇐","⇒","⇔","⇑","⇓","⇖","⇗","⇘","⇙",
        "▶","◀","▲","▼","►","◄","⬆","⬇","⬅","➡","➤",
        "↦","↠","⇢","⇠","⇡","⇣","⇤","⇥","⇦",
        "—","–","…","─","│","┃","━","┄","┅","┆","┇",
        "▁","▂","▃","▄","▅","▆","▇","█","▉","▊","▋","▌"
    };

    private static readonly string[] UnicodeNumber =  // 带圈数字/编号
    {
        "①","②","③","④","⑤","⑥","⑦","⑧","⑨","⑩",
        "⑪","⑫","⑬","⑭","⑮","⑯","⑰","⑱","⑲","⑳",
        "❶","❷","❸","❹","❺","❻","❼","❽","❾","❿",
        "⓪","⓵","⓶","⓷","⓸","⓹","⓺","⓻","⓼","⓽",
        "⑴","⑵","⑶","⑷","⑸","⑹","⑺","⑻","⑼","⑽",
        "ⅰ","ⅱ","ⅲ","ⅳ","ⅴ","ⅵ","ⅶ","ⅷ","ⅸ","ⅹ"
    };

    private static readonly string[] UnicodeBracket =  // 括号/框
    {
        "【","】","〔","〕","〖","〗","《","》","「","」","『","』",
        "（","）","〘","〙","〚","〛","༺","༻","༼","༽",
        "⟦","⟧","⟨","⟩","⌈","⌉","⌊","⌋","⌜","⌝","⌞","⌟",
        "▣","▢","□","■","▪","▫","◻","◼","⬚","⬛","⬜",
        "⎡","⎤","⎣","⎦","⎧","⎫","⎨","⎬"
    };

    private static readonly string[] UnicodeSpecial =  // 特殊符号
    {
        "™","©","®","℗","℠","℡","ℹ","ℱ","ℳ","ℴ","ℂ","ℊ","ℋ","ℌ","ℍ",
        "°","℃","℉","㎏","㎎","㎜","㎝","㎞","㎡","㎥",
        "☝","☞","☜","☟","✌","🤞","🤟","🤝","🙏",
        "♠","♣","♥","♦","♤","♧","♡","♢",
        "☘","❄","❅","❆","✉","☎","☏","✆","✂","✏","✒","🖋","🖊","🖌","📌","📍","📎",
        "⚝","✺","✹","◈","❖","✦","✧","⋇","✳","✴","✵","✶","✷","✸"
    };

    private static readonly string[] KindNames =
        { "查找替换", "去除 / 清理", "加前缀", "加后缀", "定位插入", "自动编号", "修改扩展名", "大小写转换" };

    private static readonly SolidColorBrush CollisionBrush =
        new(Windows.UI.Color.FromArgb(255, 0xC4, 0x2B, 0x1C));
    private static readonly SolidColorBrush NormalBrush =
        new(Windows.UI.Color.FromArgb(255, 0x00, 0x78, 0xD4));

    public RenameToolPage()
    {
        try
        {
            InitializeComponent();
            UnicodeCommonPanel.ItemsSource = UnicodeCommon;
            UnicodeDecorPanel.ItemsSource = UnicodeDecor;
            UnicodeArrowPanel.ItemsSource = UnicodeArrow;
            UnicodeNumberPanel.ItemsSource = UnicodeNumber;
            UnicodeBracketPanel.ItemsSource = UnicodeBracket;
            UnicodeSpecialPanel.ItemsSource = UnicodeSpecial;
            FileListView.ItemsSource = _files;
            RuleList.ItemsSource = _rules;

            InsertIndexBox.Value = 0;
            NumberStartBox.Value = 1;
            NumberDigitsBox.Value = 2;
        }
        catch (Exception ex)
        {
            AppLog.Error("RenameTool", ex, "页面初始化异常");
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            KindBox.SelectedIndex = 0;
            HideRuleEditor();
            UpdateSourceSummary();
            RefreshPreview();
        }
        catch (Exception ex)
        {
            AppLog.Error("RenameTool", ex, "页面加载异常");
            Show(InfoBarSeverity.Error, "加载失败", ex.Message);
        }
    }

    private void Show(InfoBarSeverity sev, string title, string msg)
    {
        NoticeBar.Severity = sev;
        NoticeBar.Title = title;
        NoticeBar.Message = msg;
        NoticeBar.IsOpen = true;
    }

    // ======================================================================
    // 规则栈：添加 / 选择 / 排序 / 删除
    // ======================================================================
    private RenameRule NewRule(RenameRuleKind kind)
    {
        var r = new RenameRule { Kind = kind };
        if (kind == RenameRuleKind.Clean) { r.CleanSpaces = true; }
        return r;
    }

    private void OnAddRule(object sender, RoutedEventArgs e)
    {
        int idx = Math.Clamp(KindBox.SelectedIndex, 0, KindNames.Length - 1);
        var rule = NewRule((RenameRuleKind)idx);
        _rules.Add(rule);
        _selected = rule;
        RefreshRuleList();
        LoadRuleEditor();
        RefreshPreview();
    }

    private void OnRuleSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingList) return;
        _selected = RuleList.SelectedItem as RenameRule;
        if (_selected == null) HideRuleEditor();
        else LoadRuleEditor();
    }

    private void OnRuleEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingList || sender is not CheckBox cb || cb.Tag is not RenameRule r) return;
        r.Enabled = cb.IsChecked == true;
        RefreshRuleList();
        RefreshPreview();
    }

    private void OnMoveUp(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _rules.IndexOf(_selected) <= 0) return;
        int i = _rules.IndexOf(_selected);
        (_rules[i], _rules[i - 1]) = (_rules[i - 1], _rules[i]);
        RefreshRuleList();
        RefreshPreview();
    }

    private void OnMoveDown(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        int i = _rules.IndexOf(_selected);
        if (i >= _rules.Count - 1) return;
        (_rules[i], _rules[i + 1]) = (_rules[i + 1], _rules[i]);
        RefreshRuleList();
        RefreshPreview();
    }

    private void OnDeleteRule(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        _rules.Remove(_selected);
        _selected = _rules.Count > 0 ? _rules[0] : null;
        RefreshRuleList();
        if (_selected == null) HideRuleEditor(); else LoadRuleEditor();
        RefreshPreview();
    }

    private void OnClearRules(object sender, RoutedEventArgs e)
    {
        _rules.Clear();
        _selected = null;
        RefreshRuleList();
        HideRuleEditor();
        RefreshPreview();
    }

    private void RefreshRuleList()
    {
        _syncingList = true;
        var sel = _selected;
        RuleList.ItemsSource = null;
        RuleList.ItemsSource = _rules;
        if (sel != null) RuleList.SelectedItem = sel;
        _syncingList = false;
    }

    // ======================================================================
    // 规则编辑器
    // ======================================================================
    private void HideRuleEditor()
    {
        _loadingRule = true;
        RuleKindTitle.Text = "未选择规则";
        SetPanelsVisible(false);
        _loadingRule = false;
    }

    private void LoadRuleEditor()
    {
        if (_selected is null) { HideRuleEditor(); return; }
        var r = _selected;
        _loadingRule = true;
        RuleKindTitle.Text = KindNames[(int)r.Kind];
        SetPanelsVisible(true);

        ReplaceGroup.Visibility = r.Kind == RenameRuleKind.Replace ? Visibility.Visible : Visibility.Collapsed;
        CleanGroup.Visibility = r.Kind == RenameRuleKind.Clean ? Visibility.Visible : Visibility.Collapsed;
        AffixGroup.Visibility = (r.Kind == RenameRuleKind.Prefix || r.Kind == RenameRuleKind.Suffix) ? Visibility.Visible : Visibility.Collapsed;
        InsertGroup.Visibility = r.Kind == RenameRuleKind.Insert ? Visibility.Visible : Visibility.Collapsed;
        NumberGroup.Visibility = r.Kind == RenameRuleKind.Number ? Visibility.Visible : Visibility.Collapsed;
        ExtGroup.Visibility = r.Kind == RenameRuleKind.Ext ? Visibility.Visible : Visibility.Collapsed;
        CaseGroup.Visibility = r.Kind == RenameRuleKind.Case ? Visibility.Visible : Visibility.Collapsed;

        if (r.Kind == RenameRuleKind.Prefix) AffixText.Header = "前缀";
        else if (r.Kind == RenameRuleKind.Suffix) AffixText.Header = "后缀";

        if (r.Kind == RenameRuleKind.Replace) { FindRuleBox.Text = r.Find; ReplaceValBox.Text = r.Replace; }
        if (r.Kind == RenameRuleKind.Clean) { CleanSpaces.IsChecked = r.CleanSpaces; CleanBrackets.IsChecked = r.CleanBrackets; CleanParens.IsChecked = r.CleanParens; CleanChars.IsChecked = r.CleanChars; }
        if (r.Kind == RenameRuleKind.Prefix || r.Kind == RenameRuleKind.Suffix) { AffixText.Text = r.Text; }
        if (r.Kind == RenameRuleKind.Insert) { InsertTextBox.Text = r.Text; InsertIndexBox.Value = r.InsertIndex; }
        if (r.Kind == RenameRuleKind.Number) { NumberStartBox.Value = r.Start; NumberDigitsBox.Value = r.Digits; NumberSepBox.Text = r.Separator; NumberBefore.IsChecked = r.Before; }
        if (r.Kind == RenameRuleKind.Ext) { ExtRuleBox.Text = r.ExtText; RemoveExt.IsChecked = r.RemoveExt; }
        if (r.Kind == RenameRuleKind.Case) { CaseBox.SelectedIndex = (int)r.CaseType; }

        _loadingRule = false;
    }

    private void SetPanelsVisible(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        ReplaceGroup.Visibility = vis;
        CleanGroup.Visibility = vis;
        AffixGroup.Visibility = vis;
        InsertGroup.Visibility = vis;
        NumberGroup.Visibility = vis;
        ExtGroup.Visibility = vis;
        CaseGroup.Visibility = vis;
    }

    private void CommitRule()
    {
        if (_loadingRule || _selected is null) return;
        var r = _selected;
        switch (r.Kind)
        {
            case RenameRuleKind.Replace:
                r.Find = FindRuleBox.Text; r.Replace = ReplaceValBox.Text; break;
            case RenameRuleKind.Clean:
                r.CleanSpaces = CleanSpaces.IsChecked == true;
                r.CleanBrackets = CleanBrackets.IsChecked == true;
                r.CleanParens = CleanParens.IsChecked == true;
                r.CleanChars = CleanChars.IsChecked == true;
                break;
            case RenameRuleKind.Prefix:
            case RenameRuleKind.Suffix:
                r.Text = AffixText.Text; break;
            case RenameRuleKind.Insert:
                r.Text = InsertTextBox.Text;
                r.InsertIndex = (int)Math.Round(InsertIndexBox.Value);
                break;
            case RenameRuleKind.Number:
                r.Start = (int)Math.Round(NumberStartBox.Value);
                r.Digits = (int)Math.Round(NumberDigitsBox.Value);
                r.Separator = NumberSepBox.Text;
                r.Before = NumberBefore.IsChecked == true;
                break;
            case RenameRuleKind.Ext:
                r.ExtText = ExtRuleBox.Text;
                r.RemoveExt = RemoveExt.IsChecked == true;
                break;
            case RenameRuleKind.Case:
                r.CaseType = (RenCaseType)Math.Clamp(CaseBox.SelectedIndex, 0, 3);
                break;
        }
    }

    private void ParamTextChanged(object sender, TextChangedEventArgs e) => CommitAndRefresh();
    private void ParamNumChanged(NumberBox s, NumberBoxValueChangedEventArgs e) => CommitAndRefresh();
    private void ParamBoxChanged(object sender, RoutedEventArgs e) => CommitAndRefresh();
    private void ParamSelectionChanged(object sender, SelectionChangedEventArgs e) => CommitAndRefresh();

    private void CommitAndRefresh()
    {
        if (_loadingRule) return;
        CommitRule();
        RefreshRuleList();
        RefreshPreview();
    }

    // ======================================================================
    // Unicode 字符面板：追加到当前规则的对应文本框（覆盖全部 8 种规则）
    // ======================================================================
    private void OnCharClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Content is not string ch) return;
        if (_selected is null) { Show(InfoBarSeverity.Warning, "请先选择或添加一条规则", "点击规则列表中的规则后再插入 Unicode 字符。"); return; }

        var kind = _selected.Kind;
        switch (kind)
        {
            case RenameRuleKind.Replace:
                ReplaceValBox.Text += ch; break;
            case RenameRuleKind.Prefix:
            case RenameRuleKind.Suffix:
                AffixText.Text += ch; break;
            case RenameRuleKind.Insert:
                InsertTextBox.Text += ch; break;
            case RenameRuleKind.Number:
                NumberSepBox.Text += ch; break;
            case RenameRuleKind.Ext:
                ExtRuleBox.Text += ch; break;
            default:
                Show(InfoBarSeverity.Informational, "该规则无待插入文本",
                    "Unicode 字符可用于：查找替换(替换为) / 前缀 / 后缀 / 定位插入 / 自动编号(连接符) / 改扩展名。");
                return;
        }
        CommitRule();
        RefreshRuleList();
        RefreshPreview();
    }

    // ======================================================================
    // 文件源：选择 / 拖拽 / 清空 / 移除单个
    // ======================================================================
    private static Microsoft.UI.WindowId GetWindowId()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
        return Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
    }

    private async void OnPickFiles(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Msp.FileOpenPicker(GetWindowId())
            {
                SuggestedStartLocation = Msp.PickerLocationId.Downloads,
                ViewMode = Msp.PickerViewMode.List
            };
            picker.FileTypeFilter.Add("*");
            var files = await picker.PickMultipleFilesAsync();
            if (files == null) return;
            foreach (var f in files) AddPath(f.Path);
            UpdateSourceSummary();
            RefreshPreview();
        }
        catch (Exception ex) { Show(InfoBarSeverity.Error, "选择文件失败", ex.Message); }
    }

    private async void OnPickFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Msp.FolderPicker(GetWindowId()) { SuggestedStartLocation = Msp.PickerLocationId.Downloads };
            var folder = await picker.PickSingleFolderAsync();
            if (folder?.Path is not { Length: > 0 } root) return;
            AddTree(root);
            UpdateSourceSummary();
            RefreshPreview();
        }
        catch (Exception ex) { Show(InfoBarSeverity.Error, "读取文件夹失败", ex.Message); }
    }

    private void OnFileListDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "添加到重命名列表";
        e.Handled = true;
    }

    private void OnFileListDrop(object sender, DragEventArgs e)
    {
        try
        {
            var view = e.Data.GetView();
            if (!view.AvailableFormats.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
                return;
            var items = view.GetStorageItemsAsync().AsTask().Result;
            foreach (var item in items)
            {
                try
                {
                    if (item.IsOfType(Windows.Storage.StorageItemTypes.Folder))
                        AddTree(item.Path);
                    else
                        AddPath(item.Path);
                }
                catch { }
            }
            UpdateSourceSummary();
            RefreshPreview();
        }
        catch { }
    }

    private void OnRemoveFile(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string path) return;
        _files.Remove(path);
        UpdateSourceSummary();
        RefreshPreview();
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _files.Clear();
        RefreshPreview();
        UpdateSourceSummary();
    }

    private void AddTree(string root)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true
            }))
                AddPath(f);
        }
        catch (Exception ex) { Show(InfoBarSeverity.Warning, "部分文件无法访问", ex.Message); }
    }

    private void AddPath(string path)
    {
        try
        {
            if (File.Exists(path) && !_files.Contains(path, StringComparer.OrdinalIgnoreCase))
                _files.Add(path);
        }
        catch { }
    }

    private void UpdateSourceSummary()
        => SourceSummaryText.Text = $"已选择 {_files.Count} 个文件";

    // ======================================================================
    // 预览 & 应用 & 撤销
    // ======================================================================
    private string Resolve(string full, ref int counter, HashSet<string> used)
    {
        string dir = Path.GetDirectoryName(full)!;
        string oldName = Path.GetFileName(full);
        string stem = Path.GetFileNameWithoutExtension(full);
        string ext = Path.GetExtension(full);

        string newName = RenameEngine.Apply(stem, ext, _rules, counter);
        if (newName.Length == 0) newName = oldName;

        // 只有存在启用的 Number 规则时才递增计数器
        bool hasNumber = _rules.Any(r => r.Enabled && r.Kind == RenameRuleKind.Number);
        if (hasNumber) counter++;

        string candidate = newName;
        int dup = 1;
        while (used.Contains(dir + "\\" + candidate) ||
               (File.Exists(Path.Combine(dir, candidate)) && candidate != oldName))
        {
            candidate = InsertCounter(newName, ++dup);
        }
        used.Add(dir + "\\" + candidate);
        return candidate;
    }

    private static string InsertCounter(string name, int n)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        return $"{stem} ({n}){ext}";
    }

    private void RefreshPreview()
    {
        CommitRule();
        if (_files.Count == 0)
        {
            PreviewList.ItemsSource = null;
            ApplyBtn.IsEnabled = false;
            UndoBtn.IsEnabled = _preApplySnapshot != null && _preApplySnapshot.Count > 0;
            return;
        }

        var rows = new List<RenameEntry>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var numRule = _rules.FirstOrDefault(r => r.Enabled && r.Kind == RenameRuleKind.Number);
        int counter = numRule?.Start ?? 0;

        for (int i = 0; i < _files.Count; i++)
        {
            string oldName = Path.GetFileName(_files[i]);
            string candidate = Resolve(_files[i], ref counter, used);
            bool unchanged = oldName == candidate;
            bool collision = !unchanged && File.Exists(Path.Combine(Path.GetDirectoryName(_files[i])!, candidate));
            Brush brush = collision ? CollisionBrush
                : unchanged ? NormalBrush
                : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
            rows.Add(new RenameEntry
            {
                IndexText = (i + 1).ToString(),
                OldName = oldName,
                NewName = unchanged ? oldName + "（不变）" : candidate,
                HasCollision = collision,
                IsUnchanged = unchanged,
                NameBrush = brush
            });
        }

        PreviewList.ItemsSource = rows;
        ApplyBtn.IsEnabled = rows.Any(r => !r.IsUnchanged);
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (_files.Count == 0) return;
        CommitRule();

        // 保存快照用于撤销
        _preApplySnapshot = new List<string>(_files);

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var numRule = _rules.FirstOrDefault(r => r.Enabled && r.Kind == RenameRuleKind.Number);
        int counter = numRule?.Start ?? 0;
        var (ok, failed) = (0, 0);
        var newList = new List<string>();

        for (int i = 0; i < _files.Count; i++)
        {
            string full = _files[i];
            string dir = Path.GetDirectoryName(full)!;
            string oldName = Path.GetFileName(full);
            string candidate = Resolve(full, ref counter, used);

            if (candidate == oldName) { newList.Add(full); continue; }
            try
            {
                File.Move(full, Path.Combine(dir, candidate));
                newList.Add(Path.Combine(dir, candidate));
                ok++;
            }
            catch (Exception ex)
            {
                failed++;
                newList.Add(full);
                AppLog.Error("Rename", ex, $"重命名失败：{full}");
            }
        }

        _files.Clear();
        foreach (var p in newList) _files.Add(p);

        if (failed == 0) Show(InfoBarSeverity.Success, "重命名完成", $"成功 {ok} 个文件。");
        else Show(InfoBarSeverity.Warning, "重命名完成（有失败）", $"成功 {ok} 个，失败 {failed} 个。");
        RefreshPreview();
        UndoBtn.IsEnabled = _preApplySnapshot != null && _preApplySnapshot.Count > 0;
        UpdateSourceSummary();
    }

    private void OnUndo(object sender, RoutedEventArgs e)
    {
        if (_preApplySnapshot == null || _preApplySnapshot.Count == 0) return;
        var curFiles = new List<string>(_files);
        var pairs = curFiles.Zip(_preApplySnapshot, (cur, orig) => (cur, orig));
        var failed = 0;
        foreach (var (cur, orig) in pairs)
        {
            if (cur == orig) continue;
            try
            {
                if (File.Exists(cur)) File.Move(cur, orig);
            }
            catch { failed++; }
        }
        _files.Clear();
        foreach (var p in _preApplySnapshot) _files.Add(p);
        _preApplySnapshot = null;
        RefreshPreview();
        UpdateSourceSummary();
        if (failed == 0) Show(InfoBarSeverity.Success, "已撤销", "所有重命名已还原。");
        else Show(InfoBarSeverity.Warning, "部分撤销", $"成功还原 {curFiles.Count - failed} 个，{failed} 个无法还原。");
    }
}
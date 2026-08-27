using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FastTransfer.Services;

/// <summary>重命名规则类型（对齐旧的单模式枚举）。</summary>
public enum RenameRuleKind
{
    Replace, Clean, Prefix, Suffix, Insert, Number, Ext, Case
}

/// <summary>大小写转换类型。</summary>
public enum RenCaseType
{
    Lower, Upper, Capitalize, Title
}

/// <summary>
/// 一条可叠加的重命名规则。可被启用/禁用，并按在栈中的顺序依次作用于文件名。
/// 字段按模式复用：不同 Kind 只使用其中对应的成员。
/// </summary>
public sealed class RenameRule
{
    public RenameRuleKind Kind { get; set; }
    public bool Enabled { get; set; } = true;

    // 通用文本（Prefix / Suffix / Insert 的待插入文本）
    public string Text { get; set; } = "";

    // Replace
    public string Find { get; set; } = "";
    public string Replace { get; set; } = "";

    // Clean
    public bool CleanSpaces { get; set; }
    public bool CleanBrackets { get; set; }
    public bool CleanParens { get; set; }
    public bool CleanChars { get; set; }

    // Insert
    public int InsertIndex { get; set; }

    // Number
    public int Start { get; set; } = 1;
    public int Digits { get; set; } = 2;
    public string Separator { get; set; } = "_";
    public bool Before { get; set; }

    // Ext
    public string ExtText { get; set; } = "";
    public bool RemoveExt { get; set; }

    // Case
    public RenCaseType CaseType { get; set; } = RenCaseType.Lower;

    /// <summary>列表展示用的人类可读描述。</summary>
    public string Description => BuildDescription();

    private string BuildDescription()
    {
        string body = Kind switch
        {
            RenameRuleKind.Replace => $"查找替换：找「{Find}」→「{Replace}」",
            RenameRuleKind.Clean => "清理：" + string.Join(" / ",
                new[]
                {
                    CleanSpaces ? "空格" : null,
                    CleanBrackets ? "方括号" : null,
                    CleanParens ? "圆括号" : null,
                    CleanChars ? "非法字符" : null
                }.Where(s => s is not null)) + "…",
            RenameRuleKind.Prefix => $"加前缀「{Text}」",
            RenameRuleKind.Suffix => $"加后缀「{Text}」",
            RenameRuleKind.Insert => $"定位插入「{Text}」@ {InsertIndex}",
            RenameRuleKind.Number => $"自动编号（{(Before ? "前" : "后")}，从 {Start} 起 {Digits} 位）",
            RenameRuleKind.Ext => RemoveExt ? "移除扩展名" : $"改扩展名「{ExtText}」",
            RenameRuleKind.Case => $"大小写：{CaseType}",
            _ => Kind.ToString()
        };
        return (Enabled ? "● " : "○ ") + body;
    }
}

/// <summary>
/// 批量超级重命名引擎：把一组«启用的规则»按顺序叠加应用到文件名上。
/// 调用方负责把文件名拆成 stem + ext 传入，返回最终文件名。
/// 每步均用 <see cref="PathCompat.Sanitize"/> 兜底防非法字符。
/// </summary>
public static class RenameEngine
{
    /// <summary>
    /// 依序应用每条启用的规则，返回最终文件名（stem + ext）。
    /// </summary>
    /// <param name="stem">不含扩展名的文件名主干（可由 Path.GetFileNameWithoutExtension 得到）。</param>
    /// <param name="ext">含开头点的扩展名（可为空串，可由 Path.GetExtension 得到）。</param>
    /// <param name="rules">规则栈。</param>
    /// <param name="counter">自动编号用计数器——每处理一个文件应 +1。</param>
    public static string Apply(string stem, string ext, IReadOnlyList<RenameRule> rules, int counter)
    {
        foreach (var rule in rules)
        {
            if (!rule.Enabled) continue;
            (stem, ext) = ApplyOne(rule, stem, ext, counter);
        }
        // 最终兜底：清理主干（含保留设备名/长度等）。
        return Sanitize(stem) + ext;
    }

    private static (string stem, string ext) ApplyOne(RenameRule rule, string stem, string ext, int counter)
    {
        return rule.Kind switch
        {
            RenameRuleKind.Replace => (Sanitize(ReplaceText(stem, rule.Find, rule.Replace)), ext),
            RenameRuleKind.Clean => (Sanitize(CleanStem(stem, rule)), ext),
            RenameRuleKind.Prefix => (Sanitize(rule.Text + stem), ext),
            RenameRuleKind.Suffix => (Sanitize(stem + rule.Text), ext),
            RenameRuleKind.Insert => (Sanitize(InsertAt(stem, rule.Text, rule.InsertIndex)), ext),
            RenameRuleKind.Number => ApplyNumber(stem, ext, rule, counter),
            RenameRuleKind.Ext => ApplyExt(stem, ext, rule),
            RenameRuleKind.Case => (Sanitize(CaseStem(stem, rule.CaseType)), ext),
            _ => (stem, ext)
        };
    }

    // ------------------------------------------------------------------
    // 各模式实现（迁移自旧 RenameToolPage.ComputeName / Replace / CleanStem /
    // InsertAt / Number / ApplyExt / CaseStem，保留原有行为）
    // ------------------------------------------------------------------

    private static string ReplaceText(string stem, string find, string rep) =>
        string.IsNullOrEmpty(find) ? stem : stem.Replace(find, rep);

    private static string CleanStem(string stem, RenameRule rule)
    {
        string result = stem;
        if (rule.CleanSpaces) result = result.Replace(" ", "");
        if (rule.CleanBrackets) result = Regex.Replace(result, @"\s*\[[^\]]*\]", "");
        if (rule.CleanParens) result = Regex.Replace(result, @"\s*\([^)]*\)", "");
        if (rule.CleanChars)
        {
            var sb = new StringBuilder(result);
            foreach (var ch in PathCompat.InvalidFileNameChars)
                sb.Replace(ch.ToString(), "_");
            result = sb.ToString();
        }
        return result;
    }

    private static string InsertAt(string stem, string ins, int index)
    {
        if (string.IsNullOrEmpty(ins)) return stem;
        index = Math.Clamp(index, 0, stem.Length);
        return stem.Insert(index, ins);
    }

    private static (string stem, string ext) ApplyNumber(string stem, string ext, RenameRule rule, int counter)
    {
        int digits = rule.Digits;
        if (digits < 1) digits = 2;
        string num = counter.ToString("D" + digits);
        string sep = rule.Separator;
        return rule.Before
            ? (Sanitize(num + sep + stem), ext)
            : (Sanitize(stem + sep + num), ext);
    }

    private static (string stem, string ext) ApplyExt(string stem, string ext, RenameRule rule)
    {
        if (rule.RemoveExt) return (Sanitize(stem), "");
        string newExt = PathCompat.Sanitize((rule.ExtText ?? "").Trim().TrimStart('.').Replace('.', '_'));
        if (string.IsNullOrWhiteSpace(newExt)) return (Sanitize(stem), ext);
        return (Sanitize(stem), "." + newExt.TrimStart('.'));
    }

    private static string CaseStem(string stem, RenCaseType type) => type switch
    {
        RenCaseType.Upper => stem.ToUpperInvariant(),
        RenCaseType.Capitalize => stem.Length == 0 ? stem : char.ToUpperInvariant(stem[0]) + stem[1..].ToLowerInvariant(),
        RenCaseType.Title => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(stem),
        _ => stem.ToLowerInvariant()
    };

    private static string Sanitize(string name) => PathCompat.Sanitize(name, "未命名");
}
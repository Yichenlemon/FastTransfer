using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FastTransfer.Models;

/// <summary>批量重命名规则的种类。</summary>
public enum RenameRuleType
{
    FindReplace,        // 查找替换
    TrimWhitespace,     // 清理（空白、多余符号）
    AddPrefixSuffix,    // 前后缀
    InsertAtPosition,   // 定位插入
    AutoNumber,         // 自动编号（起始/步进/位数）
    ChangeExtension,    // 扩展名
    ChangeCase,         // 大小写
    InsertUnicode       // 插入 Unicode 字符
}

/// <summary>大小写规则的模式。</summary>
public enum CaseMode { Upper, Lower, Title }

/// <summary>
/// 一条重命名规则。多规则构成有序栈，RenameEngine 按序作用于每个文件名。
/// 全部字段为可配置参数（真实算法，无占位）。
/// </summary>
public sealed class RenameRule
{
    public RenameRuleType Type { get; set; } = RenameRuleType.FindReplace;
    public bool Enabled { get; set; } = true;

    // 查找替换
    public string Find { get; set; } = string.Empty;
    public string Replace { get; set; } = string.Empty;
    public bool UseRegex { get; set; }   // 按正则替换（PowerRename 同款）；非法表达式回退原样

    // 清理
    public bool TrimSpaces { get; set; } = true;
    public bool TrimRepeatedSymbols { get; set; } = true;

    // 前后缀
    public string Prefix { get; set; } = string.Empty;
    public string Suffix { get; set; } = string.Empty;

    // 定位插入
    public int InsertIndex { get; set; } = 0;
    public string InsertText { get; set; } = string.Empty;

    // 自动编号
    public int NumberStart { get; set; } = 1;
    public int NumberStep { get; set; } = 1;
    public int NumberDigits { get; set; } = 2;
    public bool NumberBeforeExt { get; set; } = true;

    // 扩展名（不带点）
    public string Extension { get; set; } = string.Empty;

    // 大小写
    public CaseMode Case { get; set; } = CaseMode.Lower;

    // 插入 Unicode 字符
    public string UnicodeChars { get; set; } = string.Empty;

    /// <summary>对单个文件名应用本规则，返回新的文件名。orderIndex 为条目序号（0 起，供自动编号）。</summary>
    public string Apply(string name, int orderIndex)
    {
        if (!Enabled) return name;
        if (string.IsNullOrEmpty(name)) return name;
        return Type switch
        {
            RenameRuleType.FindReplace => DoFindReplace(name),
            RenameRuleType.TrimWhitespace => DoTrim(name),
            RenameRuleType.AddPrefixSuffix => DoPrefixSuffix(name),
            RenameRuleType.InsertAtPosition => DoInsertAt(name),
            RenameRuleType.AutoNumber => DoAutoNumber(name, orderIndex),
            RenameRuleType.ChangeExtension => DoChangeExtension(name),
            RenameRuleType.ChangeCase => DoChangeCase(name),
            RenameRuleType.InsertUnicode => DoInsertUnicode(name),
            _ => name
        };
    }

    /// <summary>按序应用整组规则（仅 Enabled），返回最终文件名。</summary>
    public static string ApplyStack(string name, int orderIndex, IEnumerable<RenameRule> rules)
    {
        foreach (var r in rules)
        {
            if (r is { Enabled: true })
                name = r.Apply(name, orderIndex);
        }
        return name;
    }

    /// <summary>拆分 主干名 / 扩展名（含点）。</summary>
    public static (string Stem, string Ext) SplitExt(string name)
    {
        int i = name.LastIndexOf('.');
        return i > 0 ? (name[..i], name[i..]) : (name, string.Empty);
    }

    private string DoFindReplace(string name)
    {
        if (string.IsNullOrEmpty(Find)) return name;
        if (UseRegex)
        {
            try { return Regex.Replace(name, Find, Replace); }
            catch { return name; }   // 非法表达式：保持原名，避免误删
        }
        return name.Replace(Find, Replace, StringComparison.Ordinal);
    }

    private string DoTrim(string name)
    {
        var s = name;
        if (TrimSpaces)
        {
            s = Regex.Replace(s, @"\s+", " ").Trim();
        }
        if (TrimRepeatedSymbols)
        {
            s = Regex.Replace(s, @"_{2,}", "_");
            s = Regex.Replace(s, @"-{2,}", "-");
            s = Regex.Replace(s, @" {2,}", " ");
        }
        return string.IsNullOrWhiteSpace(s) ? name : s;
    }

    private string DoPrefixSuffix(string name)
    {
        var (stem, ext) = SplitExt(name);
        string body = Prefix + stem;
        if (!string.IsNullOrEmpty(Suffix)) body += Suffix;
        return body + ext;
    }

    private string DoInsertAt(string name)
    {
        if (string.IsNullOrEmpty(InsertText)) return name;
        int idx = Math.Clamp(InsertIndex, 0, name.Length);
        return name.Insert(idx, InsertText);
    }

    private string DoAutoNumber(string name, int orderIndex)
    {
        int digits = Math.Max(1, NumberDigits);
        string num = (NumberStart + orderIndex * NumberStep).ToString("D" + digits);
        var (stem, ext) = SplitExt(name);
        return NumberBeforeExt ? stem + num + ext : name + num;
    }

    private string DoChangeExtension(string name)
    {
        var (stem, _) = SplitExt(name);
        if (string.IsNullOrEmpty(Extension)) return stem;
        return stem + (Extension.StartsWith('.') ? Extension : "." + Extension);
    }

    private string DoChangeCase(string name)
    {
        var (stem, ext) = SplitExt(name);
        string ns = Case switch
        {
            CaseMode.Upper => stem.ToUpperInvariant(),
            CaseMode.Lower => stem.ToLowerInvariant(),
            CaseMode.Title => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(stem.ToLowerInvariant()),
            _ => stem
        };
        return ns + ext;
    }

    private string DoInsertUnicode(string name)
    {
        if (string.IsNullOrEmpty(UnicodeChars)) return name;
        var (stem, ext) = SplitExt(name);
        return stem + UnicodeChars + ext;
    }
}
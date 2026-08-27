using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FastTransfer.Models;

namespace FastTransfer.Services;

/// <summary>单条文件的实时预览结果（原名 / 候选新名 / 是否变更 / 冲突提示）。</summary>
public sealed class RenamePreviewItem
{
    public int Index { get; init; }
    public string Original { get; init; } = string.Empty;
    public string Candidate { get; set; } = string.Empty;
    public bool Changed { get; set; }
    public string? Conflict { get; set; }
}

/// <summary>一次真实重命名批次的结果统计。</summary>
public sealed class RenameBatchResult
{
    public int Success { get; set; }
    public int Fail { get; set; }
    public List<string> Renamed { get; } = new();
    public List<string> Errors { get; } = new();
}

/// <summary>
/// 批量重命名引擎：多规则栈按序应用 → 净化（非法字符替换）→ 冲突去重（追加 " (n)"）→ 实时预览；
/// 真实落盘（长路径 \\?\ 前缀，File/Directory.Move），并记录“原→新”以便撤销。
/// </summary>
public sealed class RenameEngine
{
    /// <summary>统一长路径前缀。</summary>
    public static string Pre(string path)
        => path.StartsWith(@"\\?\") ? path : @"\\?\" + path.Replace('/', '\\');

    /// <summary>去掉长路径前缀，还原为普通可显示路径。</summary>
    public static string Unpre(string path)
        => path.StartsWith(@"\\?\") ? path[4..] : path;

    /// <summary>净化：把非法文件名字符替换为下划线，并去掉结尾的 . 与空格；空名回退原值。</summary>
    public static string Sanitize(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.ToCharArray();
        bool changed = false;
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0) { chars[i] = '_'; changed = true; }
        }
        var s = changed ? new string(chars) : name;
        s = s.TrimEnd('.', ' ');
        return s.Length == 0 ? name : s;
    }

    private readonly Stack<List<(string Old, string New)>> _undo = new();
    public bool HasUndo => _undo.Count > 0;

    /// <summary>构造预览：对每个目标名按序应用规则栈，做净化与去重，并标记与现有未重命名项冲突。</summary>
    public List<RenamePreviewItem> BuildPreviews(
        IReadOnlyList<string> dirNames, IReadOnlyList<string> targetNames, IReadOnlyList<RenameRule> rules)
    {
        var enabled = rules.Where(r => r.Enabled).ToList();
        var targetSet = new HashSet<string>(targetNames, StringComparer.OrdinalIgnoreCase);
        var dirSet = new HashSet<string>(dirNames, StringComparer.OrdinalIgnoreCase);
        var results = new List<RenamePreviewItem>(targetNames.Count);
        bool[] conflict = new bool[targetNames.Count];

        for (int i = 0; i < targetNames.Count; i++)
        {
            var cand = Sanitize(RenameRule.ApplyStack(targetNames[i], i, enabled));
            bool changed = !string.Equals(cand, targetNames[i], StringComparison.Ordinal);
            results.Add(new RenamePreviewItem { Index = i, Original = targetNames[i], Candidate = cand, Changed = changed });
        }

        // 冲突：候选名与“不在本批次重命名、但已存在于磁盘”的项目重名（会覆盖）。
        for (int i = 0; i < results.Count; i++)
        {
            var p = results[i];
            if (!p.Changed) continue;
            if (dirSet.Contains(p.Candidate) && !targetSet.Contains(p.Candidate))
                conflict[i] = true;
        }

        // 去重：保证最终候选名唯一（既针对批次间碰撞，也避免覆盖未重命名的磁盘项）。
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in dirNames)
            if (!targetSet.Contains(d)) used.Add(d);

        for (int i = 0; i < results.Count; i++)
        {
            var p = results[i];
            var cand = p.Candidate;
            if (used.Contains(cand))
            {
                p.Candidate = MakeUnique(cand, used);
                conflict[i] = true;
            }
            used.Add(p.Candidate);
            p.Conflict = conflict[i] ? "与现有/其它目标重名，已自动去重" : null;
        }
        return results;
    }

    /// <summary>
    /// 按“所在目录”分组构造预览（支持递归：同一目录内的重名才会冲突/去重，跨目录同名互不影响）。
    /// entries 携带完整路径所需信息；返回按原索引排序。
    /// </summary>
    public List<RenamePreviewItem> BuildPreviewsFromEntries(
        IReadOnlyList<(string Parent, string Name, bool IsDir)> entries,
        IReadOnlyList<RenameRule> rules)
    {
        var enabled = rules.Where(r => r.Enabled).ToList();
        var results = new List<RenamePreviewItem>(entries.Count);

        // 按父目录分组，保证去重/冲突只在同目录内生效。
        var groups = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Count; i++)
        {
            if (!groups.TryGetValue(entries[i].Parent, out var list))
                groups[entries[i].Parent] = list = new List<int>();
            list.Add(i);
        }

        foreach (var kv in groups)
        {
            var idxs = kv.Value;
            // 同目录所有原名（含本批）作为“占用集合”，防止覆盖/重名。
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var i in idxs) used.Add(entries[i].Name);

            var newName = new string[idxs.Count];
            for (int j = 0; j < idxs.Count; j++)
                newName[j] = Sanitize(RenameRule.ApplyStack(entries[idxs[j]].Name, j, enabled));

            for (int j = 0; j < idxs.Count; j++)
            {
                int i = idxs[j];
                var name = entries[i].Name;
                string cand = newName[j];
                bool changed = !string.Equals(cand, name, StringComparison.Ordinal);
                string? conflict = null;
                if (changed && used.Contains(cand))
                {
                    cand = MakeUnique(cand, used);
                    conflict = "与同目录其它项重名，已自动去重";
                }
                used.Add(cand);
                results.Add(new RenamePreviewItem
                {
                    Index = i,
                    Original = name,
                    Candidate = cand,
                    Changed = changed,
                    Conflict = conflict
                });
            }
        }
        return results.OrderBy(r => r.Index).ToList();
    }

    private static string MakeUnique(string name, HashSet<string> used)
    {
        var (stem, ext) = RenameRule.SplitExt(name);
        string cand = name;
        int k = 2;
        while (used.Contains(cand))
        {
            cand = $"{stem} ({k}){ext}";
            k++;
        }
        return cand;
    }

    /// <summary>真实落盘：批量搬移（目录/文件）。返回统计并把本次（原→新）压入撤销栈。</summary>
    public RenameBatchResult ApplyBatch(IReadOnlyList<(string FullOld, string FullNew)> batch)
    {
        var result = new RenameBatchResult();
        var applied = new List<(string, string)>();
        foreach (var (oldF, newF) in batch)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(oldF) || string.IsNullOrWhiteSpace(newF)) throw new ArgumentException("空路径");
                bool isDir = Directory.Exists(Pre(oldF));
                if (!isDir && !File.Exists(Pre(oldF))) throw new FileNotFoundException("源不存在");
                var newDir = Path.GetDirectoryName(newF);
                if (!string.IsNullOrEmpty(newDir)) Directory.CreateDirectory(Pre(newDir));

                if (isDir)
                {
                    if (Directory.Exists(Pre(newF)) && !string.Equals(oldF, newF, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("目标文件夹已存在");
                    Directory.Move(Pre(oldF), Pre(newF));
                }
                else
                {
                    File.Move(Pre(oldF), Pre(newF), overwrite: false);
                }
                result.Success++;
                result.Renamed.Add($"{Path.GetFileName(oldF)} → {Path.GetFileName(newF)}");
                applied.Add((oldF, newF));
            }
            catch (Exception ex)
            {
                result.Fail++;
                result.Errors.Add($"{Path.GetFileName(oldF)}: {ex.Message}");
            }
        }
        if (applied.Count > 0) _undo.Push(applied);
        return result;
    }

    /// <summary>撤销最近一次成功批次，返回每条结果消息。</summary>
    public IReadOnlyList<string> Undo()
    {
        var msgs = new List<string>();
        if (_undo.Count == 0) return msgs;
        var batch = _undo.Pop();
        for (int i = batch.Count - 1; i >= 0; i--)
        {
            var (oldF, newF) = batch[i];
            try
            {
                bool isDir = Directory.Exists(Pre(newF));
                if (isDir) Directory.Move(Pre(newF), Pre(oldF));
                else File.Move(Pre(newF), Pre(oldF));
                msgs.Add($"已撤销: {Path.GetFileName(newF)} → {Path.GetFileName(oldF)}");
            }
            catch (Exception ex)
            {
                msgs.Add($"撤销失败 {Path.GetFileName(newF)}: {ex.Message}");
            }
        }
        return msgs;
    }
}
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastTransfer.Services;

/// <summary>
/// RPA 节点式工作流引擎：输入 <see cref="WfSop"/> + 输入目录，沿有向无环图遍历执行。
/// 支持两种数据流：
///   a) 文件夹级流程：Start →（作用于整个目录的动作节点）→ End；
///   b) 逐文件遍历：Loop 节点枚举目录，对每个文件执行后续节点直至对应 End。
/// 支持 dryRun（不写盘，仅统计）与逐步事件回调。
/// </summary>
public sealed class RpaEngine
{
    // ======================================================================
    // 动作类型标识（WfNode.Params["action"]）
    // ======================================================================
    public const string ACopy = "copy";
    public const string AMove = "move";
    public const string ADelete = "delete";
    public const string AMakeDir = "makeDir";
    public const string ACleanEmpty = "cleanEmptyDirs";
    public const string ARename = "rename";
    public const string AArchiveExt = "archiveByExt";
    public const string AArchiveDate = "archiveByDate";
    public const string AManifest = "manifest";

    // 文件级动作（作用于单文件） vs 文件夹级动作（作用于整个目录）
    private static readonly HashSet<string> FileScoped = new(StringComparer.OrdinalIgnoreCase)
    {
        ACopy, AMove, ADelete, ARename, AArchiveExt, AArchiveDate
    };
    private static readonly HashSet<string> FolderScoped = new(StringComparer.OrdinalIgnoreCase)
    {
        AMakeDir, ACleanEmpty, AManifest
    };

    // ======================================================================
    // 持久化：%LocalAppData%\FastTransfer\rpa_sops.json
    // ======================================================================
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastTransfer");
    private static readonly string StorePath = Path.Combine(Dir, "rpa_sops.json");
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static List<WfSop> LoadSops()
    {
        try
        {
            if (File.Exists(StorePath))
            {
                var loaded = JsonSerializer.Deserialize<List<WfSop>>(File.ReadAllText(StorePath), JsonOpts);
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new List<WfSop>();
    }

    public static void SaveSops(List<WfSop> sops)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(sops, JsonOpts));
        }
        catch { }
    }

    /// <summary>把节点显示成人类可读摘要（编辑器 / 报告用）。</summary>
    public static string DescribeNode(WfNode node)
    {
        string body = node.Kind switch
        {
            WfNodeKind.Start => "发起流程",
            WfNodeKind.End => "流程结束",
            WfNodeKind.Loop => "遍历文件",
            WfNodeKind.Condition => DescribeCondition(node),
            WfNodeKind.Action => DescribeAction(node),
            _ => node.Kind.ToString()
        };
        return string.IsNullOrEmpty(node.Title) ? body : $"{node.Title}（{body}）";
    }

    private static string DescribeCondition(WfNode n)
    {
        string type = n.Params.GetValueOrDefault("type", "contains");
        string value = n.Params.GetValueOrDefault("value", "");
        return type switch
        {
            "ext_equal" => $"扩展名等于 {value}",
            "matchext" => $"扩展名匹配 {value}",
            "size_gt" => $"文件大于 {value} KB",
            "date_before" => $"修改日期早于 {value}",
            "date_after" => $"修改日期晚于 {value}",
            "name_equal" => string.IsNullOrEmpty(value) ? "文件名等于…" : $"文件名等于 {value}",
            _ => string.IsNullOrEmpty(value) ? "文件名包含…" : $"文件名包含 {value}"
        };
    }

    private static string DescribeAction(WfNode n)
    {
        string action = n.Params.GetValueOrDefault("action", "");
        string dest = n.Params.GetValueOrDefault("dest", "");
        switch (action)
        {
            case ACopy: return $"复制到 {OrInput(dest)}";
            case AMove: return $"移动到 {OrInput(dest)}";
            case ADelete: return "删除文件";
            case AMakeDir: return $"新建文件夹 {dest}";
            case ACleanEmpty: return "清理空目录";
            case ARename:
                string find = n.Params.GetValueOrDefault("find", "");
                string replace = n.Params.GetValueOrDefault("replace", "");
                string prefix = n.Params.GetValueOrDefault("prefix", "");
                string suffix = n.Params.GetValueOrDefault("suffix", "");
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(find)) parts.Add($"找「{find}」→「{replace}」");
                if (!string.IsNullOrEmpty(prefix)) parts.Add($"前缀「{prefix}」");
                if (!string.IsNullOrEmpty(suffix)) parts.Add($"后缀「{suffix}」");
                return parts.Count == 0 ? "重命名" : "重命名 " + string.Join("，", parts);
            case AArchiveExt: return $"按扩展名归档到 {OrInput(dest)}";
            case AArchiveDate: return "按日期(yyyy-MM)归档";
            case AManifest: return $"生成清单 {n.Params.GetValueOrDefault("manifestName", "manifest.csv")}";
            default: return "动作";
        }
    }

    private static string OrInput(string dest) => string.IsNullOrWhiteSpace(dest) ? "（输入目录）" : dest;

    // ======================================================================
    // 执行
    // ======================================================================

    /// <summary>执行一套 SOP。dryRun=true 时不写盘，仅统计受影响文件与动作。</summary>
    public RpaReport Run(WfSop sop, string inputDir, bool dryRun = false, Action<WfStepEvent>? onStep = null)
    {
        var rep = new RpaReport
        {
            SopName = sop.Name,
            Input = inputDir,
            DryRun = dryRun,
            StartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
        };
        try
        {
            var startNodes = sop.Nodes.Where(n => n.Kind == WfNodeKind.Start).ToList();
            if (startNodes.Count != 1)
                throw new InvalidOperationException("流程必须恰好有一个 Start 节点。");
            var start = startNodes[0];

            var edgesByFrom = sop.Edges
                .GroupBy(e => e.From)
                .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Label.Length).ToList());

            var ctx = new ExecCtx(sop, rep, inputDir, dryRun, onStep, edgesByFrom);
            ctx.BuildReachable(start);

            // 数据流选择：含 Loop 走文件夹级种子；否则若含文件级节点则逐文件种子
            IEnumerable<WfItem> seeds;
            if (ctx.HasReachableLoop)
            {
                seeds = new[] { WfItem.ForFolder(inputDir) };
            }
            else if (ctx.HasFileScopedOrCondition)
            {
                seeds = ctx.Enumerate(inputDir, recursive: true).Select(WfItem.ForFile);
            }
            else
            {
                seeds = new[] { WfItem.ForFolder(inputDir) };
            }

            foreach (var seed in seeds)
                Execute(start, seed, ctx);

            rep.Nodes = ctx.NodeReports.Values
                .OrderBy(n => n.Kind == WfNodeKind.Start ? 0 : 1)
                .ToList();
        }
        catch (Exception ex)
        {
            rep.Error = ex.Message;
            AppLog.Error("Rpa", ex, $"流程执行失败 {sop.Name}");
        }
        rep.FinishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

        // 自动记录自动化运行结果到数据库
        try
        {
            DatabaseService.Current.RecordAutomationRun(
                sopName: sop.Name,
                input: inputDir,
                startedAt: rep.StartedAt,
                finishedAt: rep.FinishedAt,
                error: rep.Error);
        }
        catch (Exception dbEx)
        {
            AppLog.Warn("Rpa", $"记录自动化运行历史失败：{dbEx.Message}");
        }

        return rep;
    }

    private sealed class ExecCtx
    {
        public readonly WfSop Sop;
        public readonly RpaReport Rep;
        public readonly string Input;
        public readonly bool DryRun;
        public readonly Action<WfStepEvent>? OnStep;
        public readonly Dictionary<Guid, List<WfEdge>> EdgesByFrom;
        public readonly HashSet<string> CyclePath = new();      // "$nodeId::$itemKey"（DFS 防环）
        public readonly HashSet<Guid> FolderScopedRan = new();  // 文件夹级动作只跑一次
        public readonly Dictionary<Guid, NodeReport> NodeReports = new();
        public readonly HashSet<string> UsedNames = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<WfNode> Reachable = new();
        public int Counter;
        public bool HasReachableLoop;
        public bool HasFileScopedOrCondition;

        public ExecCtx(WfSop sop, RpaReport rep, string input, bool dryRun,
            Action<WfStepEvent>? onStep, Dictionary<Guid, List<WfEdge>> edges)
        {
            Sop = sop; Rep = rep; Input = input; DryRun = dryRun; OnStep = onStep; EdgesByFrom = edges;
        }

        public void BuildReachable(WfNode start)
        {
            var stack = new Stack<WfNode>();
            stack.Push(start);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (!Reachable.Add(n)) continue;
                switch (n.Kind)
                {
                    case WfNodeKind.Loop: HasReachableLoop = true; break;
                    case WfNodeKind.Condition: HasFileScopedOrCondition = true; break;
                    case WfNodeKind.Action:
                        if (FileScoped.Contains(n.Params.GetValueOrDefault("action", "")))
                            HasFileScopedOrCondition = true;
                        break;
                }
                if (EdgesByFrom.TryGetValue(n.Id, out var es))
                    foreach (var e in es)
                    {
                        var to = Sop.Nodes.FirstOrDefault(t => t.Id == e.To);
                        if (to != null) stack.Push(to);
                    }
            }
        }

        public List<WfFileContext> Enumerate(string folder, bool recursive)
        {
            var list = new List<WfFileContext>();
            if (!Directory.Exists(folder)) return list;
            var dirs = new Stack<string>();
            dirs.Push(folder);
            while (dirs.Count > 0)
            {
                string dir = dirs.Pop();
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir); }
                catch { continue; }
                foreach (var f in files) list.Add(MakeContext(f));
                if (!recursive) continue;
                string[] subs;
                try { subs = Directory.GetDirectories(dir); }
                catch { continue; }
                foreach (var d in subs) dirs.Push(d);
            }
            return list;
        }

        public WfFileContext MakeContext(string path)
        {
            var name = Path.GetFileName(path);
            return new WfFileContext
            {
                Path = path,
                Name = name,
                Stem = Path.GetFileNameWithoutExtension(name),
                Ext = Path.GetExtension(name),
                Date = File.Exists(path) ? File.GetLastWriteTime(path).ToString("yyyy-MM-dd") : "",
                Counter = ++Counter
            };
        }
    }

    /// <summary>执行当前项（文件或文件夹）下的一个节点。</summary>
    private static void Execute(WfNode node, WfItem item, ExecCtx ctx)
    {
        string itemKey = item.IsFolder ? item.Folder : (item.File ?? "");
        string pathKey = $"{node.Id}::{itemKey}";
        if (!ctx.CyclePath.Add(pathKey)) return;   // 防环（预期无环）
        try
        {
            NodeReport? nr = node.Kind == WfNodeKind.Start ? null : GetOrCreateReport(node, ctx);
            ctx.OnStep?.Invoke(new WfStepEvent { NodeName = node.Title, Kind = node.Kind, Action = node.Params.GetValueOrDefault("action", "") });

            switch (node.Kind)
            {
                case WfNodeKind.Start:
                    foreach (var (to, _) in Successors(node, ctx)) Execute(to, item, ctx);
                    break;

                case WfNodeKind.End:
                    break;

                case WfNodeKind.Loop:
                {
                    bool recursive = ParseBool(node.Params.GetValueOrDefault("recursive", "true"));
                    string subFolder = node.Params.GetValueOrDefault("dest", "");
                    string folder = ResolveFolder(subFolder, ctx.Input);
                    var files = ctx.Enumerate(folder, recursive);
                    if (nr != null)
                    {
                        nr.Affected.AddRange(files.Select(f => f.Path));
                        foreach (var f in nr.Affected)
                            if (!ctx.Rep.AffectedFiles.Contains(f)) ctx.Rep.AffectedFiles.Add(f);
                        nr.Result = $"枚举 {files.Count} 个文件";
                        ctx.OnStep?.Invoke(new WfStepEvent
                        {
                            NodeName = node.Title, Kind = WfNodeKind.Loop,
                            Action = "loop", File = folder, Summary = $"枚举 {files.Count} 个文件"
                        });
                    }
                    foreach (var (to, _) in Successors(node, ctx))
                        foreach (var f in files) Execute(to, WfItem.ForFile(f), ctx);
                    break;
                }

                case WfNodeKind.Condition:
                {
                    bool ok = EvaluateCondition(node, item, ctx);
                    string branch = ok ? "True" : "False";
                    ctx.OnStep?.Invoke(new WfStepEvent
                    {
                        NodeName = node.Title, Kind = WfNodeKind.Condition, File = item.File ?? "", Branch = branch
                    });
                    if (nr != null) nr.Result = $"{DescribeCondition(node)} → {(ok ? "真" : "假")}";
                    foreach (var (to, e) in Successors(node, ctx))
                    {
                        bool match = (e.Label ?? "").Equals(branch, StringComparison.OrdinalIgnoreCase);
                        if (match) Execute(to, item, ctx);
                    }
                    break;
                }

                case WfNodeKind.Action:
                    ExecuteAction(node, item, ctx, nr!);
                    foreach (var (to, _) in Successors(node, ctx)) Execute(to, item, ctx);
                    break;
            }
        }
        finally
        {
            ctx.CyclePath.Remove(pathKey);
        }
    }

    private static NodeReport GetOrCreateReport(WfNode node, ExecCtx ctx)
    {
        if (!ctx.NodeReports.TryGetValue(node.Id, out var nr))
        {
            nr = new NodeReport { Id = node.Id, NodeName = node.Title, Kind = node.Kind };
            ctx.NodeReports[node.Id] = nr;
        }
        return nr;
    }

    private static IEnumerable<(WfNode To, WfEdge Edge)> Successors(WfNode node, ExecCtx ctx)
    {
        if (!ctx.EdgesByFrom.TryGetValue(node.Id, out var es)) yield break;
        foreach (var e in es)
        {
            var to = ctx.Sop.Nodes.FirstOrDefault(t => t.Id == e.To);
            if (to != null) yield return (to, e);
        }
    }

    private static void ExecuteAction(WfNode node, WfItem item, ExecCtx ctx, NodeReport nr)
    {
        string action = node.Params.GetValueOrDefault("action", "");
        if (FolderScoped.Contains(action))
        {
            if (!ctx.FolderScopedRan.Add(node.Id)) return;   // 只跑一次
            string folder = ResolveFolder(node.Params.GetValueOrDefault("dest", ""), ctx.Input);
            TryRun(node, ctx, nr, () => ApplyFolderScoped(node, action, folder, ctx, nr));
        }
        else if (FileScoped.Contains(action))
        {
            var targets = item.IsFolder
                ? ctx.Enumerate(item.Folder, RecursiveOf(node)).Select(WfItem.ForFile)
                : new[] { item };
            foreach (var t in targets)
                TryRun(node, ctx, nr, () => ApplyFileScoped(node, action, t, ctx, nr));
        }
        else
        {
            nr.Error = $"未知动作「{action}」";
            nr.Result = "未知动作";
        }
    }

    private static bool RecursiveOf(WfNode node)
        => ParseBool(node.Params.GetValueOrDefault("recursive", "true"));

    /// <summary>按 ErrorPolicy 执行：Stop=抛中止；Skip=记录继续；Retry=重试后按 Skip。</summary>
    private static void TryRun(WfNode node, ExecCtx ctx, NodeReport nr, Action work)
    {
        int attempts = node.ErrorPolicy == ErrorPolicy.Retry ? Math.Max(1, node.Retries + 1) : 1;
        for (int i = 0; i < attempts; i++)
        {
            try { work(); nr.Error = ""; return; }
            catch (Exception ex)
            {
                if (node.ErrorPolicy == ErrorPolicy.Stop) throw;
                if (i < attempts - 1) { continue; }   // Retry：再试
                RecordError(node, ctx, nr, ex);
            }
        }
    }

    private static void RecordError(WfNode node, ExecCtx ctx, NodeReport nr, Exception ex)
    {
        nr.Error = ex.Message;
        ctx.Rep.Errors.Add(new RpaError
        {
            NodeName = node.Title,
            Action = node.Params.GetValueOrDefault("action", ""),
            Message = ex.Message
        });
        AppLog.Error("Rpa", ex, $"节点失败 {DescribeNode(node)}");
    }

    // ======================================================================
    // 动作实现
    // ======================================================================

    private static string ResolveFolder(string rel, string input)
    {
        if (string.IsNullOrWhiteSpace(rel)) return input;
        string full = Path.IsPathRooted(rel) ? rel : Path.Combine(input, rel);
        if (Directory.Exists(full)) return full;
        return full;
    }

    private static void ApplyFolderScoped(WfNode node, string action, string folder, ExecCtx ctx, NodeReport nr)
    {
        switch (action)
        {
            case AMakeDir:
                if (!ctx.DryRun) Directory.CreateDirectory(folder);
                nr.Result = $"准备新建文件夹 {folder}";
                AddAffected(ctx, nr, folder);
                break;

            case ACleanEmpty:
            {
                if (!Directory.Exists(folder)) { nr.Result = "目录不存在"; break; }
                int removed = 0;
                var dirs = Directory.GetDirectories(folder, "*", SearchOption.AllDirectories)
                               .OrderByDescending(d => d.Length).ToList();
                foreach (var d in dirs)
                {
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(d).Any())
                        {
                            if (!ctx.DryRun) Directory.Delete(d);
                            removed++; AddAffected(ctx, nr, d);
                        }
                    }
                    catch (Exception ex) { RecordError(node, ctx, nr, ex); }
                }
                nr.Result = ctx.DryRun ? $"将删除 {removed} 个空文件夹" : $"删除 {removed} 个空文件夹";
                break;
            }

            case AManifest:
            {
                var files = ctx.Enumerate(folder, recursive: true);
                string name = ResolveVariables(node.Params.GetValueOrDefault("manifestName", "manifest.csv"), null);
                string path = Path.Combine(folder, name);
                string format = node.Params.GetValueOrDefault("format", "csv");
                var sb = new StringBuilder();
                if (format == "txt")
                {
                    sb.AppendLine("# FastTransfer 自动清单");
                    sb.AppendLine($"# 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                    sb.AppendLine($"# 共 {files.Count} 个文件");
                    sb.AppendLine();
                    foreach (var f in files) sb.AppendLine($"{LengthOf(f.Path)}\t{f.Path}");
                }
                else
                {
                    sb.AppendLine("路径,大小,修改日期");
                    foreach (var f in files)
                        sb.AppendLine($"{f.Path},{LengthOf(f.Path)},{f.Date}");
                }
                if (!ctx.DryRun)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
                }
                nr.Result = ctx.DryRun ? $"将生成清单 {path}（{files.Count} 项）" : $"已生成清单 {path}（{files.Count} 项）";
                AddAffected(ctx, nr, path);
                break;
            }

            default:
                nr.Error = $"未知文件夹动作「{action}」";
                break;
        }
    }

    private static long LengthOf(string path) { try { return new FileInfo(path).Length; } catch { return 0; } }

    private static void ApplyFileScoped(WfNode node, string action, WfItem item, ExecCtx ctx, NodeReport nr)
    {
        var f = item.RequireFile();
        switch (action)
        {
            case ACopy:
            {
                string srcFolder = Path.GetDirectoryName(f.Path)!;
                string destRel = ResolveVariables(node.Params.GetValueOrDefault("dest", ""), f);
                string destDir = ResolveFolder(destRel, srcFolder);
                string dest = Path.Combine(destDir, f.Name);
                dest = UniqueDest(destDir, f.Name, ctx, dest);
                if (!ctx.DryRun) { Directory.CreateDirectory(destDir); File.Copy(f.Path, dest, overwrite: false); }
                nr.Result = ctx.DryRun ? $"将复制 {f.Name}" : $"复制 {f.Name}";
                AddAffected(ctx, nr, dest);
                break;
            }
            case AMove:
            {
                string srcFolder = Path.GetDirectoryName(f.Path)!;
                string destRel = ResolveVariables(node.Params.GetValueOrDefault("dest", ""), f);
                string destDir = ResolveFolder(destRel, srcFolder);
                string dest = UniqueDest(destDir, f.Name, ctx, Path.Combine(destDir, f.Name));
                if (!ctx.DryRun) { Directory.CreateDirectory(destDir); File.Move(f.Path, dest); }
                nr.Result = ctx.DryRun ? $"将移动 {f.Name}" : $"移动 {f.Name}";
                AddAffected(ctx, nr, dest);
                break;
            }
            case ADelete:
                if (!ctx.DryRun && File.Exists(f.Path)) File.Delete(f.Path);
                nr.Result = ctx.DryRun ? $"将删除 {f.Name}" : $"删除 {f.Name}";
                AddAffected(ctx, nr, f.Path);
                break;
            case ARename:
            {
                string dir = Path.GetDirectoryName(f.Path)!;
                var rules = BuildRenameRules(node);
                string newName = PathCompat.Sanitize(RenameEngine.Apply(f.Stem, f.Ext, rules, f.Counter));
                if (string.Equals(newName, f.Name, StringComparison.Ordinal)) { nr.Result = $"重命名：{f.Name}（未变化）"; break; }
                string dest = UniqueDest(dir, newName, ctx, Path.Combine(dir, newName));
                if (!ctx.DryRun) File.Move(f.Path, dest);
                nr.Result = ctx.DryRun ? $"将重命名 {f.Name} → {newName}" : $"重命名 {f.Name} → {newName}";
                AddAffected(ctx, nr, dest);
                break;
            }
            case AArchiveExt:
            {
                string srcFolder = Path.GetDirectoryName(f.Path)!;
                string destRel = ResolveVariables(node.Params.GetValueOrDefault("dest", ""), f);
                string destDir = ResolveFolder(destRel, srcFolder);
                string ext = string.IsNullOrEmpty(f.Ext) ? "noext" : f.Ext.TrimStart('.').ToLowerInvariant();
                string sub = Path.Combine(destDir, ext);
                string dest = UniqueDest(sub, f.Name, ctx, Path.Combine(sub, f.Name));
                if (!ctx.DryRun) { Directory.CreateDirectory(sub); File.Move(f.Path, dest); }
                nr.Result = ctx.DryRun ? $"将归档 {f.Name} → {ext}\\ " : $"归档 {f.Name} → {ext}\\ ";
                AddAffected(ctx, nr, dest);
                break;
            }
            case AArchiveDate:
            {
                string srcFolder = Path.GetDirectoryName(f.Path)!;
                string yy = string.IsNullOrEmpty(f.Date) ? DateTime.Now.ToString("yyyy-MM") : f.Date[..7];
                string sub = Path.Combine(srcFolder, yy);
                string dest = UniqueDest(sub, f.Name, ctx, Path.Combine(sub, f.Name));
                if (!ctx.DryRun) { Directory.CreateDirectory(sub); File.Move(f.Path, dest); }
                nr.Result = ctx.DryRun ? $"将按日期归档 {f.Name}" : $"按日期归档 {f.Name}";
                AddAffected(ctx, nr, dest);
                break;
            }
            default:
                nr.Error = $"未知文件动作「{action}」";
                break;
        }
    }

    private static string ResolveVariables(string template, WfFileContext? f)
        => WfExpression.Resolve(template, f);

    /// <summary>从节点参数构造 RenameEngine 规则栈（规则可按需叠加）。</summary>
    private static List<RenameRule> BuildRenameRules(WfNode node)
    {
        var rules = new List<RenameRule>();
        string find = node.Params.GetValueOrDefault("find", "");
        string replace = node.Params.GetValueOrDefault("replace", "");
        if (!string.IsNullOrEmpty(find))
            rules.Add(new RenameRule { Kind = RenameRuleKind.Replace, Find = find, Replace = replace });

        string prefix = node.Params.GetValueOrDefault("prefix", "");
        if (!string.IsNullOrEmpty(prefix))
            rules.Add(new RenameRule { Kind = RenameRuleKind.Prefix, Text = prefix });

        string suffix = node.Params.GetValueOrDefault("suffix", "");
        if (!string.IsNullOrEmpty(suffix))
            rules.Add(new RenameRule { Kind = RenameRuleKind.Suffix, Text = suffix });

        string caseVal = node.Params.GetValueOrDefault("case", "");
        if (caseVal == "lower") rules.Add(new RenameRule { Kind = RenameRuleKind.Case, CaseType = RenCaseType.Lower });
        else if (caseVal == "upper") rules.Add(new RenameRule { Kind = RenameRuleKind.Case, CaseType = RenCaseType.Upper });

        return rules;
    }

    private static string UniqueDest(string dir, string name, ExecCtx ctx, string full)
    {
        string candidate = name;
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        int i = 1;
        while (File.Exists(Path.Combine(dir, candidate)) || !ctx.UsedNames.Add(Path.Combine(dir, candidate).ToLowerInvariant()))
            candidate = $"{stem} ({i++}){ext}";
        return Path.Combine(dir, candidate);
    }

    private static void AddAffected(ExecCtx ctx, NodeReport nr, string path)
    {
        nr.Affected.Add(path);
        if (!ctx.Rep.AffectedFiles.Contains(path)) ctx.Rep.AffectedFiles.Add(path);
    }

    // ======================================================================
    // 条件求值
    // ======================================================================

    private static bool EvaluateCondition(WfNode node, WfItem item, ExecCtx ctx)
    {
        string type = node.Params.GetValueOrDefault("type", "contains");
        string value = node.Params.GetValueOrDefault("value", "");
        string name = item.File != null ? Path.GetFileName(item.File) : Path.GetFileName(item.Folder);
        string ext = item.File != null ? Path.GetExtension(item.File) : "";

        switch (type)
        {
            case "contains":
                return value.Length == 0 ? false : name.Contains(value, StringComparison.OrdinalIgnoreCase);
            case "name_equal":
                return string.Equals(name, value, StringComparison.OrdinalIgnoreCase);
            case "ext_equal":
            case "matchext":
                return string.Equals(ext.TrimStart('.'), value.Trim().TrimStart('.'), StringComparison.OrdinalIgnoreCase);
            case "size_gt":
            {
                if (item.File == null) return false;
                double kb;
                if (!double.TryParse(value, out kb)) return false;
                try { return new FileInfo(item.File).Length / 1024.0 > kb; }
                catch { return false; }
            }
            case "date_before":
            case "date_after":
            {
                if (item.File == null) return false;
                DateTime dt;
                try { dt = File.GetLastWriteTime(item.File); }
                catch { return false; }
                DateTime bound;
                if (DateTime.TryParse(value, out bound))
                {
                    bool beforeBound = dt < bound;
                    return type == "date_before" ? beforeBound : !beforeBound;
                }
                if (int.TryParse(value, out int yr))
                {
                    bool beforeYear = dt.Year < yr;
                    return type == "date_before" ? beforeYear : !beforeYear;
                }
                return false;
            }
            default:
                return false;
        }
    }

    private static bool ParseBool(string s)
        => s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";
}

/// <summary>内部：当前执行项（文件或文件夹）。</summary>
internal sealed class WfItem
{
    public bool IsFolder { get; private set; }
    public string Folder { get; private set; } = "";
    public string? File { get; private set; }
    public WfFileContext? Ctx { get; private set; }

    public static WfItem ForFolder(string path) => new() { IsFolder = true, Folder = path };
    public static WfItem ForFile(WfFileContext f) => new() { IsFolder = false, File = f.Path, Ctx = f };

    public WfFileContext RequireFile()
    {
        if (Ctx == null) { Ctx = new WfFileContext { Path = File ?? "", Name = Path.GetFileName(File ?? ""), Stem = Path.GetFileNameWithoutExtension(File ?? ""), Ext = Path.GetExtension(File ?? "") }; }
        return Ctx;
    }
}
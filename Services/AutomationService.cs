using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastTransfer.Services;

/// <summary>自动化动作类型（每个动作是可复用的原子操作）。</summary>
public enum AutomationOp
{
    ArchiveByExt,     // 按扩展名归档
    RenameReplace,    // 查找替换重命名
    MovePattern,      // 移动匹配文件
    CopyPattern,      // 复制匹配文件
    DeleteEmptyDirs,  // 删除空文件夹
    Dedupe,           // 删除重复文件（大小 + SHA256）
    WriteManifest,    // 生成清单
    OrganizeByDate    // 按日期归档
}

/// <summary>一条自动化步骤（动作 + 参数）。</summary>
public sealed class AutomationStep
{
    public AutomationOp Op { get; set; }
    public string Find { get; set; } = "";
    public string Replace { get; set; } = "";
    public string Pattern { get; set; } = "";
    public string TargetFolder { get; set; } = "";
    public bool Subfolders { get; set; } = true;
    public string ManifestName { get; set; } = "manifest.txt";

    [JsonIgnore] public string Display { get; set; } = "";

    public string Describe(string input)
    {
        string t = string.IsNullOrEmpty(TargetFolder) ? "(与输入相同)" : TargetFolder;
        return Op switch
        {
            AutomationOp.ArchiveByExt => $"按扩展名归档到 {t}",
            AutomationOp.RenameReplace => $"重命名：把“{Find}”替换为“{Replace}”",
            AutomationOp.MovePattern => $"移动包含“{Pattern}”的文件到 {t}",
            AutomationOp.CopyPattern => $"复制包含“{Pattern}”的文件到 {t}",
            AutomationOp.DeleteEmptyDirs => "删除空文件夹",
            AutomationOp.Dedupe => "删除重复文件（按内容）",
            AutomationOp.WriteManifest => $"生成清单 {ManifestName}",
            AutomationOp.OrganizeByDate => "按创建日期归档到 年-月 子目录",
            _ => ""
        } + (Subfolders ? "（含子目录）" : "");
    }
}

/// <summary>一套 SOP（标准作业流程）= 按顺序执行的步骤集合。</summary>
public sealed class AutomationSop
{
    public string Name { get; set; } = "未命名自动化";
    public List<AutomationStep> Steps { get; set; } = new();

    /// <summary>用作文本摘要（模板选择 / 列表提示）。</summary>
    [JsonIgnore] public string StepHint { get; set; } = "";
}

/// <summary>
/// AI 自动化引擎：SOP 的持久化 + 在输入目录上顺序执行每一步。
/// 自包含、可离线运行的规则式动作库，可任意组合成模板 / 自定义 SOP。
/// </summary>
public sealed class AutomationService
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastTransfer");
    private static readonly string FilePath = Path.Combine(Dir, "automations.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public List<AutomationSop> Sops { get; private set; } = new();

    private AutomationService() { }

    private static AutomationService? _instance;
    public static AutomationService Current => _instance ??= Load();

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            System.IO.File.WriteAllText(FilePath, JsonSerializer.Serialize(Sops, JsonOpts));
        }
        catch { }
    }

    private static AutomationService Load()
    {
        var svc = new AutomationService();
        try
        {
            if (System.IO.File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<List<AutomationSop>>(
                    System.IO.File.ReadAllText(FilePath), JsonOpts);
                if (loaded != null && loaded.Count > 0) { svc.Sops = loaded; return svc; }
            }
        }
        catch { }
        svc.Sops = CreateBuiltinTemplates();
        return svc;
    }

    /// <summary>向当前 SOP 集合新增一条（用于新建/从模板）。</summary>
    public void AddSop(AutomationSop sop)
    {
        Sops.Add(sop);
        Save();
    }

    /// <summary>移除指定 SOP 并保存。</summary>
    public void RemoveSop(AutomationSop sop)
    {
        Sops.Remove(sop);
        Save();
    }

    /// <summary>内置模板库（开箱即用的 SOP 示例），可反复创建。</summary>
    public static List<AutomationSop> CreateBuiltinTemplates()
    {
        var templates = new List<AutomationSop>
        {
            new AutomationSop
            {
                Name = "下载整理：按扩展名归档 + 清理",
                Steps = new()
                {
                    new AutomationStep { Op = AutomationOp.ArchiveByExt, Subfolders = false },
                    new AutomationStep { Op = AutomationOp.DeleteEmptyDirs, Subfolders = true },
                    new AutomationStep { Op = AutomationOp.WriteManifest, ManifestName = "整理清单.txt", Subfolders = true }
                }
            },
            new AutomationSop
            {
                Name = "照片归档：按日期归类",
                Steps = new()
                {
                    new AutomationStep { Op = AutomationOp.OrganizeByDate, Subfolders = true }
                }
            },
            new AutomationSop
            {
                Name = "去重 + 加前缀",
                Steps = new()
                {
                    new AutomationStep { Op = AutomationOp.Dedupe, Subfolders = true },
                    new AutomationStep { Op = AutomationOp.RenameReplace, Find = "副本", Replace = "", Subfolders = true }
                }
            },
            new AutomationSop
            {
                Name = "素材收集：移动匹配项到素材库",
                Steps = new()
                {
                    new AutomationStep { Op = AutomationOp.MovePattern, Pattern = "素材", TargetFolder = "素材库", Subfolders = true }
                }
            }
        };
        foreach (var t in templates)
            t.StepHint = string.Join(" → ", t.Steps.Select(s => s.Op.ToString()));
        return templates;
    }

    // ======================================================================
    // 执行
    // ======================================================================
    public ExecutionReport Execute(AutomationSop sop, string inputFolder)
    {
        var report = new ExecutionReport { SopName = sop.Name, Input = inputFolder };
        try
        {
            foreach (var step in sop.Steps)
            {
                var line = new StepReport { Op = step.Op };
                try { ApplyStep(step, inputFolder, line); }
                catch (Exception ex) { line.Error = ex.Message; AppLog.Error("Auto", ex, $"步骤失败 {step.Op}"); }
                report.Steps.Add(line);
            }
        }
        catch (Exception ex)
        {
            report.Error = ex.Message;
            AppLog.Error("Auto", ex, "自动化整体失败");
        }
        return report;
    }

    private static void ApplyStep(AutomationStep step, string input, StepReport line)
    {
        var files = EnumerateFiles(input, step.Subfolders).ToList();
        switch (step.Op)
        {
            case AutomationOp.ArchiveByExt: line.Summary = ArchiveByExt(files, ResolveFolder(input, step.TargetFolder)); break;
            case AutomationOp.RenameReplace: line.Summary = RenameReplace(files, step.Find, step.Replace); break;
            case AutomationOp.MovePattern: line.Summary = MoveMatch(files, step.Pattern, ResolveFolder(input, step.TargetFolder), copy: false); break;
            case AutomationOp.CopyPattern: line.Summary = CopyMatch(files, step.Pattern, ResolveFolder(input, step.TargetFolder)); break;
            case AutomationOp.DeleteEmptyDirs: line.Summary = DeleteEmptyDirs(input, step.Subfolders); break;
            case AutomationOp.Dedupe: line.Summary = Dedupe(files); break;
            case AutomationOp.WriteManifest: line.Summary = WriteManifest(files, Path.Combine(input, step.ManifestName)); break;
            case AutomationOp.OrganizeByDate: line.Summary = OrganizeByDate(files); break;
        }
    }

    private static IEnumerable<string> EnumerateFiles(string root, bool sub)
    {
        var dirs = new Stack<string>();
        dirs.Push(root);
        while (dirs.Count > 0)
        {
            string dir = dirs.Pop();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }
            foreach (var f in files) yield return f;
            if (!sub) continue;
            string[] subs;
            try { subs = Directory.GetDirectories(dir); }
            catch { continue; }
            foreach (var d in subs) dirs.Push(d);
        }
    }

    private static string ResolveFolder(string input, string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return input;
        string full = Path.IsPathRooted(target) ? target : Path.Combine(input, target);
        Directory.CreateDirectory(full);
        return full;
    }

    private static string ArchiveByExt(List<string> files, string dest)
    {
        int moved = 0;
        Directory.CreateDirectory(dest);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            try
            {
                string ext = Path.GetExtension(f);
                ext = string.IsNullOrEmpty(ext) ? "noext" : ext.TrimStart('.').ToLowerInvariant();
                string sub = Path.Combine(dest, ext);
                Directory.CreateDirectory(sub);
                string dname = UniqueName(sub, Path.GetFileName(f), usedNames);
                File.Move(f, dname);
                moved++;
            }
            catch { }
        }
        return $"归档 {moved} 个文件到 {dest}";
    }

    private static string RenameReplace(List<string> files, string find, string replace)
    {
        if (string.IsNullOrEmpty(find)) return "未执行（查找内容为空）";
        int done = 0;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            try
            {
                string dir = Path.GetDirectoryName(f)!;
                string name = Path.GetFileName(f);
                string newName = PathCompat.Sanitize(name.Replace(find, replace));
                if (newName == name) continue;
                string dest = UniqueName(dir, newName, used);
                File.Move(f, dest);
                done++;
            }
            catch { }
        }
        return $"重命名 {done} 个文件";
    }

    private static string MoveMatch(List<string> files, string pattern, string dest, bool copy)
    {
        if (string.IsNullOrEmpty(pattern)) return "未执行（匹配关键词为空）";
        int done = 0;
        Directory.CreateDirectory(dest);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            try
            {
                if (!Path.GetFileName(f).Contains(pattern, StringComparison.OrdinalIgnoreCase)) continue;
                string dname = UniqueName(dest, Path.GetFileName(f), used);
                if (copy) File.Copy(f, dname, overwrite: false);
                else File.Move(f, dname);
                done++;
            }
            catch { }
        }
        return $"{(copy ? "复制" : "移动")} {done} 个匹配文件到 {dest}";
    }

    private static string CopyMatch(List<string> files, string pattern, string dest)
        => MoveMatch(files, pattern, dest, copy: true);

    private static string DeleteEmptyDirs(string root, bool recursive)
    {
        int removed = 0;
        var dirs = Directory.GetDirectories(root, "*", SearchOption.AllDirectories)
                       .OrderByDescending(d => d.Length).ToList();
        foreach (var d in dirs)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(d).Any()) { Directory.Delete(d); removed++; }
            }
            catch { }
        }
        return $"删除 {removed} 个空文件夹";
    }

    private static string Dedupe(List<string> files)
    {
        var sizes = new Dictionary<long, List<string>>();
        foreach (var f in files)
            try { sizes.TryGetValue(new FileInfo(f).Length, out var l); (l ??= new List<string>()).Add(f); if (!sizes.ContainsKey(new FileInfo(f).Length)) sizes[new FileInfo(f).Length] = l; } catch { }

        int removed = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var grp in sizes.Where(g => g.Value.Count > 1))
        {
            foreach (var f in grp.Value)
            {
                try
                {
                    string hash = HashSha256(f);
                    if (!seen.Add(hash)) { File.Delete(f); removed++; }
                }
                catch { }
            }
        }
        return $"删除 {removed} 个重复文件";
    }

    private static string HashSha256(string file)
    {
        using var sha = SHA256.Create();
        using var s = File.OpenRead(file);
        return Convert.ToHexString(sha.ComputeHash(s));
    }

    private static string WriteManifest(List<string> files, string destFile)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# FastTransfer 自动清单");
        sb.AppendLine($"# 生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"# 共 {files.Count} 个文件");
        sb.AppendLine();
        foreach (var f in files)
        {
            try { sb.AppendLine($"{new FileInfo(f).Length}\t{f}"); }
            catch { }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
        File.WriteAllText(destFile, sb.ToString(), Encoding.UTF8);
        return $"已生成清单：{destFile}（{files.Count} 个文件）";
    }

    private static string OrganizeByDate(List<string> files)
    {
        int moved = 0;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            try
            {
                DateTime dt = File.GetLastWriteTime(f);
                string sub = Path.Combine(Path.GetDirectoryName(f)!, $"{dt:yyyy-MM}");
                Directory.CreateDirectory(sub);
                string dname = UniqueName(sub, Path.GetFileName(f), used);
                File.Move(f, dname);
                moved++;
            }
            catch { }
        }
        return $"按日期归档 {moved} 个文件";
    }

    private static string UniqueName(string dir, string name, HashSet<string> used)
    {
        string candidate = name;
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        int i = 1;
        while (File.Exists(Path.Combine(dir, candidate)) || !used.Add(Path.Combine(dir, candidate).ToLowerInvariant()))
        {
            candidate = $"{stem} ({i++}){ext}";
        }
        return Path.Combine(dir, candidate);
    }
}

/// <summary>单步执行简报。</summary>
public sealed class StepReport
{
    public AutomationOp Op { get; set; }
    public string Summary { get; set; } = "";
    public string Error { get; set; } = "";
}

/// <summary>一整套 SOP 的执行报告。</summary>
public sealed class ExecutionReport
{
    public string SopName { get; set; } = "";
    public string Input { get; set; } = "";
    public string Error { get; set; } = "";
    public List<StepReport> Steps { get; set; } = new();
}
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;

namespace CDriveCleanupManager;

public static class AppPaths
{
    public const string DefaultMirrorRoot = @"D:\C-Drive-Mirror";
    public static string ManagerRoot => System.IO.Path.Combine(DefaultMirrorRoot, ".cleanup-manager");
    public static string ConfigRoot => System.IO.Path.Combine(ManagerRoot, "config");
    public static string LedgerRoot => System.IO.Path.Combine(ManagerRoot, "ledger");
    public static string WhitelistPath => System.IO.Path.Combine(ConfigRoot, "whitelist.json");
    public static string LedgerPath => System.IO.Path.Combine(LedgerRoot, "operations.jsonl");
    public static string AiRejectLogPath => System.IO.Path.Combine(LedgerRoot, "ai-rejected-actions.jsonl");
}

public sealed class PauseController
{
    private volatile TaskCompletionSource _resumeSignal = NewSignal(completed: true);

    public bool IsPaused { get; private set; }

    public void Pause()
    {
        if (IsPaused)
        {
            return;
        }

        IsPaused = true;
        _resumeSignal = NewSignal(completed: false);
    }

    public void Resume()
    {
        if (!IsPaused)
        {
            return;
        }

        IsPaused = false;
        _resumeSignal.TrySetResult();
    }

    public Task WaitAsync(CancellationToken cancellationToken)
    {
        return _resumeSignal.Task.WaitAsync(cancellationToken);
    }

    private static TaskCompletionSource NewSignal(bool completed)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completed)
        {
            signal.TrySetResult();
        }

        return signal;
    }
}

public sealed class WhitelistService
{
    private static readonly string[] BuiltInProtectedPrefixes =
    [
        @"C:\Windows",
        @"C:\Program Files",
        @"C:\Program Files (x86)",
        @"C:\ProgramData\Microsoft\Windows Defender",
        @"C:\System Volume Information",
        @"C:\Recovery",
        @"C:\$Recycle.Bin",
        @"C:\Boot"
    ];

    private static readonly string[] BuiltInProtectedFiles =
    [
        @"C:\pagefile.sys",
        @"C:\hiberfil.sys",
        @"C:\swapfile.sys",
        @"C:\bootmgr"
    ];

    private readonly List<WhitelistRule> _userRules = [];

    public IReadOnlyList<WhitelistRule> UserRules => _userRules;

    public async Task LoadOrCreateAsync()
    {
        Directory.CreateDirectory(AppPaths.ConfigRoot);
        if (!File.Exists(AppPaths.WhitelistPath))
        {
            await SaveAsync();
            return;
        }

        var json = await File.ReadAllTextAsync(AppPaths.WhitelistPath);
        var rules = JsonSerializer.Deserialize<List<WhitelistRule>>(json, JsonOptions.Default) ?? [];
        _userRules.Clear();
        _userRules.AddRange(rules);
    }

    public async Task SaveAsync()
    {
        Directory.CreateDirectory(AppPaths.ConfigRoot);
        var json = JsonSerializer.Serialize(_userRules, JsonOptions.Default);
        await File.WriteAllTextAsync(AppPaths.WhitelistPath, json);
    }

    public bool IsWhitelisted(string path)
    {
        var normalized = Normalize(path);
        if (BuiltInProtectedFiles.Any(file => string.Equals(Normalize(file), normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (BuiltInProtectedPrefixes.Any(prefix => normalized.StartsWith(Normalize(prefix), StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return _userRules.Where(rule => rule.Enabled).Any(rule => Matches(rule, normalized));
    }

    private static bool Matches(WhitelistRule rule, string normalizedPath)
    {
        var pattern = Normalize(rule.Pattern);
        return rule.RuleType switch
        {
            "PathPrefix" => normalizedPath.StartsWith(pattern, StringComparison.OrdinalIgnoreCase),
            "Extension" => normalizedPath.EndsWith(pattern.StartsWith('.') ? pattern : "." + pattern, StringComparison.OrdinalIgnoreCase),
            "Contains" => normalizedPath.Contains(pattern, StringComparison.OrdinalIgnoreCase),
            _ => normalizedPath.StartsWith(pattern, StringComparison.OrdinalIgnoreCase)
        };
    }

    private static string Normalize(string path)
    {
        return path.Trim().TrimEnd('\\');
    }
}

public sealed class DiskScanner
{
    private static readonly HashSet<string> LockedOrSensitiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".db", ".sqlite", ".sqlite3", ".vhd", ".vhdx", ".vmdk", ".avhdx", ".ldf", ".mdf", ".ost", ".pst"
    };

    private readonly WhitelistService _whitelist;

    public DiskScanner(WhitelistService whitelist)
    {
        _whitelist = whitelist;
    }

    public async IAsyncEnumerable<ScanItem> ScanAsync(
        string root,
        PauseController pause,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var priority = LowPriorityScope.Enter();
        var pending = new Stack<string>();
        pending.Push(root);
        var scanned = 0;

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await pause.WaitAsync(cancellationToken);

            var directory = pending.Pop();
            if (_whitelist.IsWhitelisted(directory) && !string.Equals(directory.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IEnumerable<string> directories = [];
            IEnumerable<string> files = [];
            try
            {
                directories = Directory.EnumerateDirectories(directory);
                files = Directory.EnumerateFiles(directory);
            }
            catch
            {
                continue;
            }

            foreach (var child in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsReparsePoint(child))
                {
                    pending.Push(child);
                }
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await pause.WaitAsync(cancellationToken);

                ScanItem? item = null;
                try
                {
                    item = CreateItem(file);
                }
                catch
                {
                    item = new ScanItem
                    {
                        Path = file,
                        Category = "无法访问",
                        RiskLevel = RiskLevel.High,
                        RecommendedAction = RecommendedAction.Review,
                        Reason = "扫描时无法读取文件信息，已跳过写入动作。",
                        IsLocked = true
                    };
                }

                scanned++;
                if (scanned % 75 == 0)
                {
                    await Task.Delay(12, cancellationToken);
                }

                yield return item;
            }
        }
    }

    private ScanItem CreateItem(string path)
    {
        var info = new FileInfo(path);
        var attributes = info.Attributes;
        var whitelisted = _whitelist.IsWhitelisted(path);
        var isSymlink = attributes.HasFlag(FileAttributes.ReparsePoint);
        var isEncrypted = attributes.HasFlag(FileAttributes.Encrypted);
        var isOneDrive = IsOneDrivePath(path) || attributes.HasFlag(FileAttributes.Offline);
        var isLongPath = path.Length >= 240;
        var isLocked = ShouldTreatAsLocked(info) || !CanOpenForRead(path);
        var category = Categorize(path, info);
        var risk = ClassifyRisk(path, category, whitelisted, attributes, isSymlink, isEncrypted, isOneDrive, isLocked);
        var action = RecommendAction(path, info, category, risk, isLocked);

        return new ScanItem
        {
            Path = path,
            SizeBytes = SafeLength(info),
            Category = category,
            RiskLevel = risk,
            LastModified = info.LastWriteTimeUtc,
            LastAccessed = info.LastAccessTimeUtc,
            RecommendedAction = action,
            Reason = BuildReason(category, risk, action, isOneDrive, isLongPath, isSymlink, isEncrypted, isLocked, whitelisted),
            IsLocked = isLocked,
            IsWhitelisted = whitelisted,
            IsOneDrive = isOneDrive,
            IsLongPath = isLongPath,
            IsSymbolicLink = isSymlink,
            IsEncrypted = isEncrypted
        };
    }

    private static string Categorize(string path, FileInfo info)
    {
        var lower = path.ToLowerInvariant();
        if (lower.Contains(@"\windows\softwaredistribution\download\"))
        {
            return "Windows 更新缓存";
        }

        if (lower.Contains(@"\temp\") || lower.EndsWith(".tmp") || lower.EndsWith(".temp"))
        {
            return "临时文件";
        }

        if (lower.Contains(@"\cache\") || lower.Contains(@"\caches\") || lower.Contains(@"\code cache\"))
        {
            return "应用缓存";
        }

        if (lower.Contains(@"\downloads\") && info.Length >= 50L * 1024 * 1024)
        {
            return "下载目录大文件";
        }

        if (info.Length >= 500L * 1024 * 1024)
        {
            return "大文件";
        }

        if (LockedOrSensitiveExtensions.Contains(info.Extension))
        {
            return "数据库或镜像文件";
        }

        return "普通文件";
    }

    private static RiskLevel ClassifyRisk(
        string path,
        string category,
        bool whitelisted,
        FileAttributes attributes,
        bool isSymlink,
        bool isEncrypted,
        bool isOneDrive,
        bool isLocked)
    {
        if (whitelisted || attributes.HasFlag(FileAttributes.System))
        {
            return RiskLevel.Protected;
        }

        if (isSymlink || isEncrypted || isLocked || category == "数据库或镜像文件")
        {
            return RiskLevel.High;
        }

        if (isOneDrive || category is "下载目录大文件" or "大文件")
        {
            return RiskLevel.Medium;
        }

        if (category is "临时文件" or "应用缓存")
        {
            return RiskLevel.Low;
        }

        return RiskLevel.Medium;
    }

    private static RecommendedAction RecommendAction(string path, FileInfo info, string category, RiskLevel risk, bool isLocked)
    {
        if (risk is RiskLevel.Protected or RiskLevel.High || isLocked)
        {
            return RecommendedAction.Review;
        }

        if (category is "临时文件" or "应用缓存" && risk == RiskLevel.Low)
        {
            return RecommendedAction.Cleanup;
        }

        if (path.StartsWith(@"C:\Users\", StringComparison.OrdinalIgnoreCase) && info.Length >= 100L * 1024 * 1024)
        {
            return RecommendedAction.Migrate;
        }

        return RecommendedAction.Review;
    }

    private static string BuildReason(
        string category,
        RiskLevel risk,
        RecommendedAction action,
        bool isOneDrive,
        bool isLongPath,
        bool isSymlink,
        bool isEncrypted,
        bool isLocked,
        bool whitelisted)
    {
        var flags = new List<string>();
        if (whitelisted) flags.Add("命中默认或用户白名单");
        if (isOneDrive) flags.Add("OneDrive 文件");
        if (isLongPath) flags.Add("长路径");
        if (isSymlink) flags.Add("符号链接");
        if (isEncrypted) flags.Add("加密文件");
        if (isLocked) flags.Add("正在占用或不可读");

        var flagText = flags.Count == 0 ? "" : $" 标记：{string.Join("、", flags)}。";
        return $"{category}，风险等级 {risk}，建议 {action}。{flagText}";
    }

    private static bool IsOneDrivePath(string path)
    {
        return path.Contains(@"\OneDrive\", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\OneDrive -", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return true;
        }
    }

    private static bool ShouldTreatAsLocked(FileInfo info)
    {
        return LockedOrSensitiveExtensions.Contains(info.Extension);
    }

    private static bool CanOpenForRead(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static long SafeLength(FileInfo info)
    {
        try
        {
            return info.Length;
        }
        catch
        {
            return 0;
        }
    }
}

public sealed class AiPlanner
{
    private readonly string? _openCodePath;

    public AiPlanner()
    {
        _openCodePath = FindOnPath("opencode.cmd") ?? FindOnPath("opencode.exe") ?? FindOnPath("opencode");
    }

    public string GetOpenCodeStatus()
    {
        return _openCodePath is null
            ? "未检测到 opencode。可用官方命令安装：npm i -g opencode-ai。AI 计划会降级为规则计划。"
            : $"已检测到：{_openCodePath}。设置 ENABLE_OPENCODE_PLAN=1 后可启用 AI JSON 计划解释。";
    }

    public async Task<List<PlanGroup>> BuildPlanAsync(IEnumerable<ScanItem> items, PlanPhase phase, CancellationToken cancellationToken)
    {
        var relevant = phase == PlanPhase.Cleanup
            ? items.Where(item => item.RecommendedAction == RecommendedAction.Cleanup)
            : items.Where(item => item.RecommendedAction == RecommendedAction.Migrate);

        var groups = relevant
            .Where(item => item.RiskLevel is RiskLevel.Low or RiskLevel.Medium && !item.IsLocked && !item.IsWhitelisted)
            .GroupBy(item => new { item.Category, item.RiskLevel })
            .Select(group => new PlanGroup
            {
                Phase = phase,
                Category = group.Key.Category,
                RiskLevel = group.Key.RiskLevel,
                Count = group.Count(),
                SizeBytes = group.Sum(item => item.SizeBytes),
                Reason = BuildGroupReason(phase, group.Key.Category, group.Key.RiskLevel),
                Items = group.OrderByDescending(item => item.SizeBytes).ToList()
            })
            .OrderBy(group => group.RiskLevel)
            .ThenByDescending(group => group.SizeBytes)
            .ToList();

        await EnrichWithOpenCodeAsync(groups, phase, cancellationToken);
        return groups;
    }

    public async Task EnrichGovernanceActionsAsync(IList<ActionPlanV2> actions, IReadOnlyList<string> allowedActionIds, CancellationToken cancellationToken)
    {
        if (_openCodePath is null || Environment.GetEnvironmentVariable("ENABLE_OPENCODE_PLAN") != "1" || actions.Count == 0)
        {
            return;
        }

        var allowed = allowedActionIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actionSummary = actions.Select(action => new
        {
            action_id = action.ActionId,
            title = action.Title,
            category = action.Category.ToString(),
            risk_level = action.RiskLevel.ToString(),
            action_kind = action.ActionKind.ToString(),
            official_tool = action.OfficialTool.ToString(),
            executable = action.IsExecutable,
            explanation = action.Explanation
        });

        var prompt = """
        You are ranking a Windows C drive governance plan. Return only valid JSON.
        You must not invent actions, commands, or file operations.
        Every returned action_id must be one of the allowed_action_ids.
        Schema:
        {
          "plan_id": "string",
          "actions": [
            {
              "action_id": "string from allowed_action_ids only",
              "rank": 1,
              "explanation": "short Chinese explanation for the user"
            }
          ],
          "warnings": ["string"],
          "user_confirmation_required": true
        }
        allowed_action_ids:
        """ + JsonSerializer.Serialize(allowedActionIds, JsonOptions.Default) + """

        action_cards:
        """ + JsonSerializer.Serialize(actionSummary, JsonOptions.Default);

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = _openCodePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        process.StartInfo.ArgumentList.Add("run");
        process.StartInfo.ArgumentList.Add(prompt);

        try
        {
            process.Start();
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var completed = await Task.WhenAny(process.WaitForExitAsync(cancellationToken), Task.Delay(TimeSpan.FromSeconds(25), cancellationToken));
            if (completed is not Task waitTask || waitTask.IsCanceled || !process.HasExited || process.ExitCode != 0)
            {
                TryKill(process);
                return;
            }

            var output = await outputTask;
            _ = await errorTask;
            var json = ExtractJsonObject(output);
            if (json is null)
            {
                await LogRejectedAiOutputAsync("missing_json", output);
                return;
            }

            var aiPlan = JsonSerializer.Deserialize<AiGovernancePlan>(json, JsonOptions.Default);
            if (aiPlan is null || !aiPlan.UserConfirmationRequired)
            {
                await LogRejectedAiOutputAsync("invalid_schema_or_confirmation", json);
                return;
            }

            var illegal = aiPlan.Actions
                .Where(action => !allowed.Contains(action.ActionId))
                .Select(action => action.ActionId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (illegal.Count > 0)
            {
                await LogRejectedAiOutputAsync("illegal_action_id", JsonSerializer.Serialize(new { illegal, raw = json }, JsonOptions.Default));
                return;
            }

            var rankById = aiPlan.Actions
                .GroupBy(action => action.ActionId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var action in actions)
            {
                if (rankById.TryGetValue(action.ActionId, out var aiAction) && !string.IsNullOrWhiteSpace(aiAction.Explanation))
                {
                    action.Explanation = aiAction.Explanation;
                }
            }
        }
        catch (Exception ex)
        {
            await LogRejectedAiOutputAsync("exception", ex.Message);
        }
    }

    private async Task EnrichWithOpenCodeAsync(List<PlanGroup> groups, PlanPhase phase, CancellationToken cancellationToken)
    {
        if (_openCodePath is null || Environment.GetEnvironmentVariable("ENABLE_OPENCODE_PLAN") != "1" || groups.Count == 0)
        {
            return;
        }

        var summary = groups.Select(group => new
        {
            group.Category,
            risk_level = group.RiskLevel.ToString(),
            group.Count,
            group.SizeBytes,
            phase = group.Phase.ToString()
        });

        var prompt = """
        You are planning a Windows C drive cleanup tool. Return only valid JSON.
        The AI must not execute file operations. It only explains grouped scan results.
        Schema:
        {
          "plan_id": "string",
          "phase": "cleanup|migration",
          "groups": [
            {
              "category": "string",
              "risk_level": "Low|Medium|High|Protected",
              "recommended_action": "Cleanup|Migrate|Review|Ignore",
              "reason": "short Chinese explanation for the user"
            }
          ],
          "warnings": ["string"],
          "user_confirmation_required": true
        }
        Scan groups:
        """ + JsonSerializer.Serialize(summary, JsonOptions.Default);

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = _openCodePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        process.StartInfo.ArgumentList.Add("run");
        process.StartInfo.ArgumentList.Add(prompt);

        try
        {
            process.Start();
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var completed = await Task.WhenAny(process.WaitForExitAsync(cancellationToken), Task.Delay(TimeSpan.FromSeconds(25), cancellationToken));
            if (completed is not Task waitTask || waitTask.IsCanceled || !process.HasExited || process.ExitCode != 0)
            {
                TryKill(process);
                return;
            }

            var output = await outputTask;
            _ = await errorTask;
            var json = ExtractJsonObject(output);
            if (json is null)
            {
                return;
            }

            var aiPlan = JsonSerializer.Deserialize<AiPlan>(json, JsonOptions.Default);
            if (aiPlan is null || !aiPlan.UserConfirmationRequired)
            {
                return;
            }

            foreach (var group in groups)
            {
                var aiGroup = aiPlan.Groups.FirstOrDefault(candidate =>
                    string.Equals(candidate.Category, group.Category, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.RiskLevel, group.RiskLevel.ToString(), StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(aiGroup?.Reason))
                {
                    group.Reason = aiGroup.Reason;
                }
            }
        }
        catch
        {
            // AI is optional. Invalid JSON, missing provider, or timeout falls back to deterministic groups.
        }
    }

    private static string? ExtractJsonObject(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : null;
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort timeout cleanup.
        }
    }

    private static async Task LogRejectedAiOutputAsync(string reason, string output)
    {
        Directory.CreateDirectory(AppPaths.LedgerRoot);
        var record = JsonSerializer.Serialize(new
        {
            timestamp = DateTimeOffset.Now,
            reason,
            output
        }, JsonOptions.Default);
        await File.AppendAllTextAsync(AppPaths.AiRejectLogPath, record + Environment.NewLine, Encoding.UTF8);
    }

    private static string BuildGroupReason(PlanPhase phase, string category, RiskLevel risk)
    {
        return phase == PlanPhase.Cleanup
            ? $"{category} 可再生成或价值较低，{risk} 风险；确认后进入回收站或删除。"
            : $"{category} 可按原 C 盘结构迁移到 D 盘，迁移前会检查剩余空间。";
    }

    private static string? FindOnPath(string executable)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = System.IO.Path.Combine(directory.Trim(), executable);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        return null;
    }
}

public sealed class OperationLedger
{
    public async Task WriteBatchStartAsync(string batchId, string action, int expectedCount, long expectedBytes)
    {
        await AppendAsync(new
        {
            record_type = "batch_start",
            batch_id = batchId,
            timestamp = DateTimeOffset.Now,
            action,
            expected_count = expectedCount,
            expected_bytes = expectedBytes
        });
    }

    public async Task WriteOperationAsync(string batchId, string action, string sourcePath, string? targetPath, string status, bool rollbackAvailable, string? error)
    {
        await AppendAsync(new
        {
            record_type = "operation",
            operation_id = Guid.NewGuid().ToString("N"),
            batch_id = batchId,
            timestamp = DateTimeOffset.Now,
            action,
            source_path = sourcePath,
            target_path = targetPath,
            status,
            rollback_available = rollbackAvailable,
            error
        });
    }

    public async Task WriteBatchEndAsync(string batchId, string action, int completedCount, int failedCount, long completedBytes, string status)
    {
        await AppendAsync(new
        {
            record_type = "batch_end",
            batch_id = batchId,
            timestamp = DateTimeOffset.Now,
            action,
            completed_count = completedCount,
            failed_count = failedCount,
            completed_bytes = completedBytes,
            status
        });
    }

    public List<BatchStatus> FindOpenBatches()
    {
        if (!File.Exists(AppPaths.LedgerPath))
        {
            return [];
        }

        var batches = new ConcurrentDictionary<string, BatchStatus>();
        foreach (var line in File.ReadLines(AppPaths.LedgerPath))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("record_type", out var recordType) || !root.TryGetProperty("batch_id", out var batchIdValue))
            {
                continue;
            }

            var batchId = batchIdValue.GetString() ?? "";
            if (string.IsNullOrWhiteSpace(batchId))
            {
                continue;
            }

            var status = batches.GetOrAdd(batchId, _ => new BatchStatus { BatchId = batchId });
            if (root.TryGetProperty("action", out var action))
            {
                status.Action = action.GetString() ?? status.Action;
            }

            switch (recordType.GetString())
            {
                case "operation":
                    status.SeenOperations++;
                    break;
                case "batch_end":
                    status.HasEnd = true;
                    break;
            }
        }

        return batches.Values.Where(batch => !batch.HasEnd).ToList();
    }

    private static async Task AppendAsync<T>(T record)
    {
        Directory.CreateDirectory(AppPaths.LedgerRoot);
        var json = JsonSerializer.Serialize(record, JsonOptions.Default);
        await File.AppendAllTextAsync(AppPaths.LedgerPath, json + Environment.NewLine, Encoding.UTF8);
    }
}

public sealed class CleanupExecutor
{
    private readonly OperationLedger _ledger;

    public CleanupExecutor(OperationLedger ledger)
    {
        _ledger = ledger;
    }

    public async Task<(int completed, int failed, long bytes)> CleanupAsync(IEnumerable<ScanItem> items, CancellationToken cancellationToken)
    {
        var candidates = items.Where(item => item.RecommendedAction == RecommendedAction.Cleanup && item.RiskLevel == RiskLevel.Low && !item.IsLocked && !item.IsWhitelisted).ToList();
        var batchId = Guid.NewGuid().ToString("N");
        await _ledger.WriteBatchStartAsync(batchId, "cleanup", candidates.Count, candidates.Sum(item => item.SizeBytes));

        var completed = 0;
        var failed = 0;
        long bytes = 0;
        foreach (var item in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(item.Path))
                {
                    FileSystem.DeleteFile(item.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                }

                completed++;
                bytes += item.SizeBytes;
                await _ledger.WriteOperationAsync(batchId, "cleanup", item.Path, null, "completed", false, null);
            }
            catch (Exception ex)
            {
                failed++;
                await _ledger.WriteOperationAsync(batchId, "cleanup", item.Path, null, "failed", false, ex.Message);
            }
        }

        await _ledger.WriteBatchEndAsync(batchId, "cleanup", completed, failed, bytes, failed == 0 ? "completed" : "completed_with_errors");
        return (completed, failed, bytes);
    }
}

public sealed class MigrationExecutor
{
    private const long SafetyReserveBytes = 2L * 1024 * 1024 * 1024;
    private readonly OperationLedger _ledger;

    public MigrationExecutor(OperationLedger ledger)
    {
        _ledger = ledger;
    }

    public (bool ok, string message) CheckSpace(IEnumerable<ScanItem> items)
    {
        var required = items.Sum(item => item.SizeBytes) + SafetyReserveBytes;
        var drive = new DriveInfo("D");
        if (!drive.IsReady)
        {
            return (false, "D 盘不可用，不能迁移。");
        }

        return drive.AvailableFreeSpace >= required
            ? (true, $"D 盘空间足够。待迁移 {ScanItem.FormatBytes(required - SafetyReserveBytes)}，预留 {ScanItem.FormatBytes(SafetyReserveBytes)}。")
            : (false, $"D 盘空间不足。需要 {ScanItem.FormatBytes(required)}，当前可用 {ScanItem.FormatBytes(drive.AvailableFreeSpace)}。");
    }

    public async Task<(int completed, int failed, long bytes)> MigrateAsync(IEnumerable<ScanItem> items, CancellationToken cancellationToken)
    {
        var candidates = items.Where(item => item.RecommendedAction == RecommendedAction.Migrate && item.RiskLevel == RiskLevel.Medium && !item.IsLocked && !item.IsWhitelisted).ToList();
        var space = CheckSpace(candidates);
        if (!space.ok)
        {
            throw new InvalidOperationException(space.message);
        }

        var batchId = Guid.NewGuid().ToString("N");
        await _ledger.WriteBatchStartAsync(batchId, "migration", candidates.Count, candidates.Sum(item => item.SizeBytes));

        var completed = 0;
        var failed = 0;
        long bytes = 0;
        foreach (var item in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ToMirrorPath(item.Path);
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                if (File.Exists(target))
                {
                    throw new IOException("目标文件已存在，已跳过，避免覆盖用户数据。");
                }

                File.Move(item.Path, target);
                completed++;
                bytes += item.SizeBytes;
                await _ledger.WriteOperationAsync(batchId, "migration", item.Path, target, "completed", true, null);
            }
            catch (Exception ex)
            {
                failed++;
                await _ledger.WriteOperationAsync(batchId, "migration", item.Path, target, "failed", false, ex.Message);
            }
        }

        await _ledger.WriteBatchEndAsync(batchId, "migration", completed, failed, bytes, failed == 0 ? "completed" : "completed_with_errors");
        return (completed, failed, bytes);
    }

    public static string ToMirrorPath(string sourcePath)
    {
        var relative = sourcePath;
        if (sourcePath.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase))
        {
            relative = sourcePath[3..];
        }

        return System.IO.Path.Combine(AppPaths.DefaultMirrorRoot, relative);
    }
}

public static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
}

public sealed class LowPriorityScope : IDisposable
{
    private const int ThreadModeBackgroundBegin = 0x00010000;
    private const int ThreadModeBackgroundEnd = 0x00020000;
    private readonly ProcessPriorityClass _originalProcessPriority;
    private readonly bool _threadPriorityChanged;

    private LowPriorityScope()
    {
        using var process = Process.GetCurrentProcess();
        _originalProcessPriority = process.PriorityClass;
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
            // Best effort only; lack of permission should not stop scanning.
        }

        _threadPriorityChanged = SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundBegin);
    }

    public static LowPriorityScope Enter()
    {
        return new LowPriorityScope();
    }

    public void Dispose()
    {
        if (_threadPriorityChanged)
        {
            SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundEnd);
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = _originalProcessPriority;
        }
        catch
        {
            // Best effort restore.
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);
}

public sealed partial class MainViewModel : ObservableObject
{
    public ObservableCollection<ScanItem> Items { get; } = [];
    public ObservableCollection<PlanGroup> Groups { get; } = [];
}

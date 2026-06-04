using System.IO;
using System.Security.Cryptography;

namespace CDriveCleanupManager;

public sealed class CleanupWorkbenchBuilder
{
    public List<string> AdapterWarnings { get; } = [];

    public List<CleanupModule> BuildModules(IReadOnlyList<ActionPlanV2> governanceActions)
    {
        AdapterWarnings.Clear();
        var cDrive = BuildCDriveModule(governanceActions);
        var largeMove = BuildLargeFileMoveModule();
        ApplyDDriveFallback(largeMove);
        var wechat = BuildChatModule(CleanupModuleKind.WeChatCleanup, "微信专清", "WeChat Files");
        var qq = BuildChatModule(CleanupModuleKind.QQCleanup, "QQ专清", "Tencent Files");
        var duplicate = BuildDuplicateModule();
        var compression = BuildCompressionModule();

        return
        [
            BuildHomeModule(cDrive, largeMove, wechat, qq),
            cDrive,
            largeMove,
            wechat,
            qq,
            duplicate,
            BuildGuidedModule(CleanupModuleKind.SoftwareUninstall, "软件卸载", "打开 Windows 应用卸载入口，按大小检查不常用软件。", "apps_uninstall_settings"),
            BuildGuidedModule(CleanupModuleKind.PrivacyCleanup, "隐私清理", "清理浏览器缓存、回收站、临时记录等低风险项目。", "storage_sense_open"),
            compression,
            BuildGuidedModule(CleanupModuleKind.SoftwareMove, "软件搬家", "不移动已安装程序，只引导迁移软件数据目录。", ""),
            BuildGuidedModule(CleanupModuleKind.PopupBlock, "弹窗拦截", "第三版仅提供说明页，不实现系统级拦截。", "")
        ];
    }

    private static CleanupModule BuildHomeModule(params CleanupModule[] modules)
    {
        var module = NewModule(CleanupModuleKind.Home, "首页", "C盘清理专家", "选择左侧模块开始扫描或治理。");
        var category = NewCategory("home_summary", "空间概览", "汇总当前可执行模块的预计释放空间。", RiskLevel.Low);
        foreach (var item in modules.Where(item => item.Kind is not CleanupModuleKind.Home))
        {
            category.Entries.Add(new CleanupEntry
            {
                EntryId = "home_" + item.ModuleId,
                Title = item.Name,
                Detail = item.Subtitle,
                SizeBytes = item.TotalBytes,
                RiskLevel = RiskLevel.Low,
                IsExecutable = false,
                IsGuidedOnly = true,
                IsSelected = false
            });
        }

        module.Categories.Add(category);
        var totalBytes = modules.Sum(item => item.TotalBytes);
        module.BadgeText = totalBytes > 0 ? ScanItem.FormatBytes(totalBytes) : "";
        return module;
    }

    private CleanupModule BuildCDriveModule(IReadOnlyList<ActionPlanV2> actions)
    {
        var module = NewModule(CleanupModuleKind.CDriveCleanup, "C盘清理", "发现可释放文件", "官方工具优先处理系统缓存、临时文件和 Windows 更新残留。");
        AddActionCategory(module, "official_low_risk", "官方安全清理", actions.Where(action => action.Category is GovernanceCategory.FreeNow or GovernanceCategory.AppsAndComponents));
        AddActionCategory(module, "restart_release", "重启后释放", actions.Where(action => action.Category == GovernanceCategory.AfterRestart));
        AddActionCategory(module, "advanced_explain", "高风险说明", actions.Where(action => action.IsAdvanced || action.RiskLevel == RiskLevel.High));
        module.BadgeText = module.TotalBytes > 0 ? module.TotalText : "";
        return module;
    }

    private static CleanupModule BuildLargeFileMoveModule()
    {
        var module = NewModule(CleanupModuleKind.LargeFileMove, "大文件搬家", "大文件搬家", $"扫描 C 盘用户目录中的大文件，迁移到 {AppPaths.DefaultMirrorRoot} 前会检查 D 盘空间。");
        var category = NewCategory("large_file_move", "用户目录大文件", "复用深度扫描结果；只迁移用户确认的普通文件。", RiskLevel.Medium);
        category.Entries.Add(new CleanupEntry
        {
            EntryId = "large_file_move_scan",
            Title = @"扫描 C:\Users 中的大文件",
            Detail = "迁移时保留 C 盘目录结构，并写入 JSONL 回滚记录。",
            Path = @"C:\Users",
            RiskLevel = RiskLevel.Medium,
            IsGuidedOnly = true,
            IsSelected = false
        });
        module.Categories.Add(category);
        return module;
    }

    private static CleanupModule BuildChatModule(CleanupModuleKind kind, string name, string folderName)
    {
        var root = ChatPathDetector.FindCommonStoragePath(folderName);
        var module = NewModule(kind, name, name, "按目录级别清理缓存、图片、视频和文件；不解密 .dat，不解析聊天数据库。");
        if (string.IsNullOrWhiteSpace(root))
        {
            var missing = NewCategory("chat_missing", "未检测到目录", "可以手动在客户端设置中查看文件保存位置。", RiskLevel.Low);
            missing.Entries.Add(new CleanupEntry
            {
                EntryId = $"{kind}_manual",
                Title = "手动选择聊天文件目录",
                Detail = "当前未找到常见聊天文件夹。第三版不读取私有数据库。",
                RiskLevel = RiskLevel.Low,
                IsGuidedOnly = true,
                IsSelected = false
            });
            module.Categories.Add(missing);
            return module;
        }

        AddDirectoryCategory(module, root, "chat_images", "收发图片", ["image", "images", "pic", "pics", "imagefiles"]);
        AddDirectoryCategory(module, root, "chat_video_voice", "视频语音", ["video", "videos", "voice", "audio"]);
        AddDirectoryCategory(module, root, "chat_files", "收发文件", ["file", "files", "filestorage"]);
        AddDirectoryCategory(module, root, "chat_cache_backup", "缓存备份", ["cache", "backup", "temp"]);
        module.BadgeText = module.TotalBytes > 0 ? module.TotalText : "";
        return module;
    }

    private static CleanupModule BuildDuplicateModule()
    {
        var module = NewModule(CleanupModuleKind.DuplicateCleanup, "重复文件清理", "重复文件清理", "采用大小 -> 头部哈希 -> 全量哈希三轮检测，避免全盘读取。");
        var category = NewCategory("duplicate_strategy", "三轮检测策略", "只有大小和头部哈希相同的候选组才进入全量哈希。", RiskLevel.Medium);
        category.Entries.Add(new CleanupEntry
        {
            EntryId = "duplicate_stage_size",
            Title = "第一轮：按文件大小分组",
            Detail = "快速排除绝大多数不重复文件。",
            RiskLevel = RiskLevel.Low,
            IsGuidedOnly = true,
            IsSelected = false
        });
        category.Entries.Add(new CleanupEntry
        {
            EntryId = "duplicate_stage_header",
            Title = "第二轮：计算头部哈希",
            Detail = "默认读取文件开头 64KB，减少 IO 压力。",
            RiskLevel = RiskLevel.Low,
            IsGuidedOnly = true,
            IsSelected = false
        });
        category.Entries.Add(new CleanupEntry
        {
            EntryId = "duplicate_stage_full",
            Title = "第三轮：候选组全量哈希",
            Detail = "只对候选组读取完整文件，删除前仍需逐项确认。",
            RiskLevel = RiskLevel.Medium,
            IsGuidedOnly = true,
            IsSelected = false
        });
        module.Categories.Add(category);
        return module;
    }

    private static CleanupModule BuildCompressionModule()
    {
        var module = NewModule(CleanupModuleKind.SoftwareCompression, "软件压缩", "软件压缩", "只建议压缩用户可恢复的低风险目录，禁止压缩 Program Files 和 Windows。");
        var candidates = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + @"\Downloads",
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        var category = NewCategory("safe_compression", "可压缩用户文件", "旧归档、日志、安装包备份可考虑压缩；数据库、虚拟机镜像、OneDrive 在线文件跳过。", RiskLevel.Medium);
        foreach (var path in candidates.Where(Directory.Exists))
        {
            category.Entries.Add(new CleanupEntry
            {
                EntryId = "compress_" + Math.Abs(path.GetHashCode()),
                Title = Path.GetFileName(path.TrimEnd('\\')),
                Detail = "安全候选目录；执行前会再次过滤 Program Files、Windows、数据库和虚拟机镜像。",
                Path = path,
                SizeBytes = DirectorySizeEstimator.Estimate(path, 5000),
                RiskLevel = RiskLevel.Medium,
                IsGuidedOnly = true,
                IsSelected = false
            });
        }

        if (category.Entries.Count == 0)
        {
            category.Entries.Add(new CleanupEntry
            {
                EntryId = "compress_none",
                Title = "未找到可压缩用户目录",
                Detail = "不会扫描或压缩 Program Files、Windows、驱动、数据库、虚拟机镜像。",
                RiskLevel = RiskLevel.Low,
                IsGuidedOnly = true,
                IsSelected = false
            });
        }

        module.Categories.Add(category);
        module.BadgeText = category.SizeBytes > 0 ? category.SizeText : "";
        return module;
    }

    private static CleanupModule BuildGuidedModule(CleanupModuleKind kind, string name, string description, string sourceActionId)
    {
        var module = NewModule(kind, name, name, description);
        var category = NewCategory(kind + "_guide", name, description, RiskLevel.Low);
        category.Entries.Add(new CleanupEntry
        {
            EntryId = kind + "_entry",
            Title = name,
            Detail = description,
            SourceActionId = sourceActionId,
            RiskLevel = RiskLevel.Low,
            IsExecutable = !string.IsNullOrWhiteSpace(sourceActionId),
            IsGuidedOnly = true,
            IsSelected = false
        });
        module.Categories.Add(category);
        return module;
    }

    private void AddActionCategory(CleanupModule module, string id, string name, IEnumerable<ActionPlanV2> actions)
    {
        var category = NewCategory(id, name, "来自安全治理任务库。", RiskLevel.Low);
        foreach (var action in actions)
        {
            category.Entries.Add(new CleanupEntry
            {
                EntryId = action.ActionId,
                Title = action.Title,
                Detail = action.Explanation,
                SizeBytes = action.EstimatedFreeBytes,
                RiskLevel = action.RiskLevel,
                IsExecutable = action.IsExecutable && action.RiskLevel != RiskLevel.High,
                IsGuidedOnly = action.ActionKind is GovernanceActionKind.GuidedSettings or GovernanceActionKind.ExplainOnly,
                RequiresAdmin = action.RequiresAdmin,
                SourceActionId = action.ActionId,
                IsSelected = action.IsExecutable && action.RiskLevel != RiskLevel.High
            });

            var adapted = category.Entries.Last();
            if (adapted.IsExecutable && string.IsNullOrWhiteSpace(adapted.SourceActionId))
            {
                AdapterWarnings.Add($"Action {action.ActionId} lost SourceActionId during adaptation.");
            }
        }

        if (category.Entries.Count > 0)
        {
            module.Categories.Add(category);
        }
    }

    private static void AddDirectoryCategory(CleanupModule module, string root, string id, string name, string[] keywords)
    {
        var category = NewCategory(id, name, "目录级分类；不解析私有文件格式。", RiskLevel.Medium);
        foreach (var directory in SafeEnumerateDirectories(root))
        {
            var lower = directory.ToLowerInvariant();
            if (!keywords.Any(keyword => lower.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            category.Entries.Add(new CleanupEntry
            {
                EntryId = id + "_" + Math.Abs(directory.GetHashCode()),
                Title = Path.GetFileName(directory.TrimEnd('\\')),
                Detail = "检测到聊天软件目录级缓存或文件夹。",
                Path = directory,
                SizeBytes = DirectorySizeEstimator.Estimate(directory, 5000),
                RiskLevel = RiskLevel.Medium,
                IsGuidedOnly = false
            });
        }

        if (category.Entries.Count == 0)
        {
            category.Entries.Add(new CleanupEntry
            {
                EntryId = id + "_none",
                Title = name,
                Detail = $"在 {root} 下未找到明显的{name}目录。",
                Path = root,
                RiskLevel = RiskLevel.Low,
                IsGuidedOnly = true,
                IsSelected = false
            });
        }

        module.Categories.Add(category);
    }

    private static CleanupModule NewModule(CleanupModuleKind kind, string name, string header, string subtitle)
    {
        return new CleanupModule
        {
            Kind = kind,
            ModuleId = kind.ToString(),
            Name = name,
            HeaderTitle = header,
            Subtitle = subtitle,
            EmptyText = "当前模块没有可执行项目。"
        };
    }

    private static void ApplyDDriveFallback(CleanupModule module)
    {
        if (ScanHistoryService.DriveExists("D"))
        {
            return;
        }

        module.BadgeText = "";
        foreach (var entry in module.Categories.SelectMany(category => category.Entries))
        {
            entry.Title = "D盘不可用";
            entry.Detail = @"D:\C-Drive-Mirror 不可用。移动大文件前需要稍后选择目标盘。";
            entry.SizeBytes = 0;
            entry.IsExecutable = false;
            entry.IsGuidedOnly = true;
            entry.IsSelected = false;
        }
    }

    private static CleanupCategory NewCategory(string id, string name, string description, RiskLevel risk)
    {
        return new CleanupCategory
        {
            CategoryId = id,
            Name = name,
            Description = description,
            RiskLevel = risk
        };
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Take(300);
        }
        catch
        {
            return [];
        }
    }
}

public sealed class DuplicateFileDetector
{
    private const int HeaderBytes = 64 * 1024;

    public IEnumerable<DuplicateCandidate> FindCandidates(IEnumerable<string> files, CancellationToken cancellationToken)
    {
        var sizeGroups = files
            .Select(path => new { path, size = SafeSize(path) })
            .Where(item => item.size > 0)
            .GroupBy(item => item.size)
            .Where(group => group.Count() > 1);

        foreach (var sizeGroup in sizeGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var headerGroups = sizeGroup
                .Select(item => new { item.path, item.size, hash = HashPrefix(item.path) })
                .Where(item => item.hash.Length > 0)
                .GroupBy(item => item.hash)
                .Where(group => group.Count() > 1);

            foreach (var headerGroup in headerGroups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullGroups = headerGroup
                    .Select(item => new { item.path, item.size, hash = HashFull(item.path) })
                    .Where(item => item.hash.Length > 0)
                    .GroupBy(item => item.hash)
                    .Where(group => group.Count() > 1);

                foreach (var fullGroup in fullGroups)
                {
                    yield return new DuplicateCandidate
                    {
                        SizeBytes = fullGroup.First().size,
                        Stage = DuplicateScanStage.FullHash,
                        HeaderHash = headerGroup.Key,
                        FullHash = fullGroup.Key,
                        Paths = fullGroup.Select(item => item.path).ToList()
                    };
                }
            }
        }
    }

    private static long SafeSize(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }

    private static string HashPrefix(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var length = (int)Math.Min(HeaderBytes, stream.Length);
            var buffer = new byte[length];
            _ = stream.Read(buffer, 0, length);
            return Convert.ToHexString(SHA256.HashData(buffer));
        }
        catch
        {
            return "";
        }
    }

    private static string HashFull(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return "";
        }
    }
}

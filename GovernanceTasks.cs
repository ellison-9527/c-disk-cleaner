using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace CDriveCleanupManager;

public interface IGovernanceTask
{
    string ActionId { get; }
    Task<ActionPlanV2> InspectAsync(CancellationToken cancellationToken);
    Task<GovernanceExecutionResult> ExecuteAsync(CancellationToken cancellationToken);
}

public sealed class GovernanceTaskRegistry
{
    private readonly List<IGovernanceTask> _tasks;

    public GovernanceTaskRegistry()
    {
        _tasks =
        [
            new GuidedSettingsTask(
                "storage_sense_open",
                "Storage Sense guided cleanup",
                GovernanceCategory.FreeNow,
                RiskLevel.Low,
                GovernanceOfficialTool.StorageSense,
                "ms-settings:storagepolicies",
                "Opens Windows Storage Sense settings. Storage Sense can clean temporary files, Recycle Bin items, and OneDrive local cache according to Windows rules.",
                "Storage Sense is a guided settings page; this app does not silently change its policy."),

            new OfficialToolTask(
                "cleanmgr_preset_5130",
                "Disk Cleanup preset",
                GovernanceCategory.FreeNow,
                RiskLevel.Low,
                GovernanceOfficialTool.CleanmgrSageset,
                "cleanmgr.exe",
                "/sageset:5130",
                requiresAdmin: false,
                requiresRestart: false,
                rollbackAvailable: false,
                "Opens Disk Cleanup settings and stores the selected cleanup categories in the registry profile 5130. Run the execution card after saving the preset.",
                "cleanmgr /sageset:n creates a registry-backed preset before /sagerun:n can execute it."),

            new OfficialToolTask(
                "cleanmgr_run_5130",
                "Run Disk Cleanup preset",
                GovernanceCategory.FreeNow,
                RiskLevel.Low,
                GovernanceOfficialTool.CleanmgrSagerun,
                "cleanmgr.exe",
                "/sagerun:5130",
                requiresAdmin: false,
                requiresRestart: false,
                rollbackAvailable: false,
                "Runs the Disk Cleanup categories previously selected in preset 5130.",
                "If no preset exists, Windows has nothing selected for this profile."),

            new OfficialToolTask(
                "dism_component_cleanup",
                "WinSxS component cleanup",
                GovernanceCategory.AfterRestart,
                RiskLevel.Medium,
                GovernanceOfficialTool.DismStartComponentCleanup,
                "dism.exe",
                "/Online /Cleanup-Image /StartComponentCleanup",
                requiresAdmin: true,
                requiresRestart: false,
                rollbackAvailable: false,
                "Runs Microsoft DISM component cleanup. The app never deletes C:\\Windows\\WinSxS directly.",
                "This is the safer DISM cleanup path and does not use /ResetBase."),

            new ExplainOnlyTask(
                "dism_component_cleanup_resetbase",
                "DISM ResetBase warning",
                GovernanceCategory.Advanced,
                RiskLevel.High,
                GovernanceOfficialTool.DismStartComponentCleanupResetBase,
                "DISM /ResetBase can remove superseded component versions and prevents uninstalling those updates. It is shown as explanation only in v2.",
                "Command preview: dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase"),

            new OfficialToolTask(
                "hibernate_disable",
                "Disable hibernation file",
                GovernanceCategory.AfterRestart,
                RiskLevel.Medium,
                GovernanceOfficialTool.None,
                "powercfg.exe",
                "/hibernate off",
                requiresAdmin: true,
                requiresRestart: false,
                rollbackAvailable: true,
                "Removes hiberfil.sys by disabling hibernation. Sleep remains separate, but Fast Startup and Hibernate can be affected.",
                "Rollback command: powercfg.exe /hibernate on."),

            new PagefileGuidanceTask(),

            new GuidedSettingsTask(
                "windows_old_storage_settings",
                "Previous Windows installation cleanup",
                GovernanceCategory.FreeNow,
                RiskLevel.Medium,
                GovernanceOfficialTool.StorageSense,
                "ms-settings:storagesense",
                "Open Temporary files in Windows Storage settings and remove Previous Windows Installation(s) if present.",
                "Deleting Windows.old can remove the ability to roll back to the previous Windows version."),

            new GuidedSettingsTask(
                "apps_uninstall_settings",
                "Large apps and games review",
                GovernanceCategory.AppsAndComponents,
                RiskLevel.Low,
                GovernanceOfficialTool.None,
                "ms-settings:appsfeatures",
                "Opens installed apps sorted by size. The app does not silently uninstall software.",
                "Uninstall only apps you recognize and no longer use."),

            new GuidedSettingsTask(
                "optional_features_settings",
                "Optional features, languages, and maps",
                GovernanceCategory.AppsAndComponents,
                RiskLevel.Medium,
                GovernanceOfficialTool.None,
                "ms-settings:optionalfeatures",
                "Opens Windows optional features. Review unused language packs, maps, and optional components manually.",
                "Removing language or optional components can affect input methods, development tools, or offline use."),

            new KnownFolderMoveTask("known_folder_desktop", "Desktop known folder", "Desktop"),
            new KnownFolderMoveTask("known_folder_downloads", "Downloads known folder", "{374DE290-123F-4565-9164-39C4925E467B}"),
            new KnownFolderMoveTask("known_folder_documents", "Documents known folder", "Personal"),
            new BrowserDownloadPathTask("browser_chrome_downloads", "Chrome download directory", "Google\\Chrome\\User Data\\Default\\Preferences"),
            new BrowserDownloadPathTask("browser_edge_downloads", "Edge download directory", "Microsoft\\Edge\\User Data\\Default\\Preferences"),
            new ChatStoragePathTask("wechat_storage_path", "WeChat storage path", "WeChat Files"),
            new ChatStoragePathTask("qq_storage_path", "QQ storage path", "Tencent Files"),

            new GuidedSettingsTask(
                "default_save_locations",
                "Default save locations",
                GovernanceCategory.PreventRecurrence,
                RiskLevel.Low,
                GovernanceOfficialTool.None,
                "ms-settings:savelocations",
                "Opens Windows default save locations. Move new apps, documents, music, photos, and videos to D: where appropriate.",
                "This prevents C: from filling again without moving existing files automatically."),

            new ExplainOnlyTask(
                "ntfs_compression_warning",
                "NTFS compression warning",
                GovernanceCategory.Advanced,
                RiskLevel.High,
                GovernanceOfficialTool.None,
                "NTFS compression can save space but may slow heavy IO workloads and should not be applied broadly to system folders.",
                "Shown as advanced advice only; v2 does not batch compress files."),

            new ExplainOnlyTask(
                "compact_os_warning",
                "Compact OS warning",
                GovernanceCategory.Advanced,
                RiskLevel.High,
                GovernanceOfficialTool.None,
                "Compact OS can reduce Windows footprint but changes OS file compression and should be used only after understanding performance tradeoffs.",
                "Shown as advanced advice only; v2 does not run Compact.exe."),

            new ExplainOnlyTask(
                "restore_points_warning",
                "System restore and shadow copy warning",
                GovernanceCategory.Advanced,
                RiskLevel.High,
                GovernanceOfficialTool.None,
                "Deleting restore points may free space but removes recovery options.",
                "Shown as advanced advice only; v2 does not delete restore points.")
        ];
    }

    public IReadOnlyList<string> ActionIds => _tasks.Select(task => task.ActionId).ToList();

    public async Task<List<ActionPlanV2>> InspectAsync(CancellationToken cancellationToken)
    {
        var plans = new List<ActionPlanV2>();
        foreach (var task in _tasks)
        {
            plans.Add(await task.InspectAsync(cancellationToken));
        }

        return plans
            .OrderBy(plan => plan.Category)
            .ThenBy(plan => plan.RiskLevel)
            .ThenBy(plan => plan.Title)
            .ToList();
    }

    public async Task<GovernanceExecutionResult> ExecuteAsync(string actionId, CancellationToken cancellationToken)
    {
        var task = _tasks.FirstOrDefault(candidate => candidate.ActionId == actionId);
        return task is null
            ? new GovernanceExecutionResult { ActionId = actionId, Succeeded = false, Message = "Unknown governance action_id." }
            : await task.ExecuteAsync(cancellationToken);
    }
}

public sealed class OfficialToolTask : IGovernanceTask
{
    private readonly string _title;
    private readonly GovernanceCategory _category;
    private readonly RiskLevel _riskLevel;
    private readonly GovernanceOfficialTool _officialTool;
    private readonly string _fileName;
    private readonly string _arguments;
    private readonly bool _requiresAdmin;
    private readonly bool _requiresRestart;
    private readonly bool _rollbackAvailable;
    private readonly string _explanation;
    private readonly string _detection;

    public OfficialToolTask(
        string actionId,
        string title,
        GovernanceCategory category,
        RiskLevel riskLevel,
        GovernanceOfficialTool officialTool,
        string fileName,
        string arguments,
        bool requiresAdmin,
        bool requiresRestart,
        bool rollbackAvailable,
        string explanation,
        string detection)
    {
        ActionId = actionId;
        _title = title;
        _category = category;
        _riskLevel = riskLevel;
        _officialTool = officialTool;
        _fileName = fileName;
        _arguments = arguments;
        _requiresAdmin = requiresAdmin;
        _requiresRestart = requiresRestart;
        _rollbackAvailable = rollbackAvailable;
        _explanation = explanation;
        _detection = detection;
    }

    public string ActionId { get; }

    public Task<ActionPlanV2> InspectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ActionPlanV2
        {
            ActionId = ActionId,
            Title = _title,
            Category = _category,
            RiskLevel = _riskLevel,
            EstimatedFreeBytes = EstimateSystemFile(ActionId),
            ActionKind = GovernanceActionKind.OfficialTool,
            OfficialTool = _officialTool,
            RequiresAdmin = _requiresAdmin,
            RequiresRestart = _requiresRestart,
            RollbackAvailable = _rollbackAvailable,
            ConfirmationRequired = true,
            IsExecutable = _riskLevel is not RiskLevel.High,
            IsAdvanced = _category == GovernanceCategory.Advanced,
            Explanation = _explanation,
            Detection = _detection,
            CommandPreview = $"{_fileName} {_arguments}".Trim()
        });
    }

    public Task<GovernanceExecutionResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _fileName,
                Arguments = _arguments,
                UseShellExecute = true,
                Verb = _requiresAdmin && !PrivilegeHelper.IsAdministrator() ? "runas" : ""
            });

            return Task.FromResult(new GovernanceExecutionResult
            {
                ActionId = ActionId,
                Succeeded = true,
                Message = _requiresAdmin
                    ? $"Requested administrator approval for: {_fileName} {_arguments}"
                    : $"Started: {_fileName} {_arguments}"
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(new GovernanceExecutionResult
            {
                ActionId = ActionId,
                Succeeded = false,
                Message = $"Could not start {_fileName} {_arguments}: {ex.Message}"
            });
        }
    }

    private static long EstimateSystemFile(string actionId)
    {
        return actionId switch
        {
            "hibernate_disable" => SafeFileSize(@"C:\hiberfil.sys"),
            _ => 0
        };
    }

    private static long SafeFileSize(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }
}

public sealed class GuidedSettingsTask : IGovernanceTask
{
    private readonly string _title;
    private readonly GovernanceCategory _category;
    private readonly RiskLevel _riskLevel;
    private readonly GovernanceOfficialTool _officialTool;
    private readonly string _settingsUri;
    private readonly string _explanation;
    private readonly string _detection;

    public GuidedSettingsTask(
        string actionId,
        string title,
        GovernanceCategory category,
        RiskLevel riskLevel,
        GovernanceOfficialTool officialTool,
        string settingsUri,
        string explanation,
        string detection)
    {
        ActionId = actionId;
        _title = title;
        _category = category;
        _riskLevel = riskLevel;
        _officialTool = officialTool;
        _settingsUri = settingsUri;
        _explanation = explanation;
        _detection = detection;
    }

    public string ActionId { get; }

    public Task<ActionPlanV2> InspectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ActionPlanV2
        {
            ActionId = ActionId,
            Title = _title,
            Category = _category,
            RiskLevel = _riskLevel,
            ActionKind = GovernanceActionKind.GuidedSettings,
            OfficialTool = _officialTool,
            RequiresAdmin = false,
            RequiresRestart = false,
            RollbackAvailable = false,
            ConfirmationRequired = true,
            IsExecutable = true,
            Explanation = _explanation,
            Detection = _detection,
            CommandPreview = _settingsUri
        });
    }

    public Task<GovernanceExecutionResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Process.Start(new ProcessStartInfo { FileName = _settingsUri, UseShellExecute = true });
        return Task.FromResult(new GovernanceExecutionResult
        {
            ActionId = ActionId,
            Succeeded = true,
            Message = $"Opened settings: {_settingsUri}"
        });
    }
}

public sealed class ExplainOnlyTask : IGovernanceTask
{
    private readonly string _title;
    private readonly GovernanceCategory _category;
    private readonly RiskLevel _riskLevel;
    private readonly GovernanceOfficialTool _officialTool;
    private readonly string _explanation;
    private readonly string _detection;

    public ExplainOnlyTask(string actionId, string title, GovernanceCategory category, RiskLevel riskLevel, GovernanceOfficialTool officialTool, string explanation, string detection)
    {
        ActionId = actionId;
        _title = title;
        _category = category;
        _riskLevel = riskLevel;
        _officialTool = officialTool;
        _explanation = explanation;
        _detection = detection;
    }

    public string ActionId { get; }

    public Task<ActionPlanV2> InspectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ActionPlanV2
        {
            ActionId = ActionId,
            Title = _title,
            Category = _category,
            RiskLevel = _riskLevel,
            ActionKind = GovernanceActionKind.ExplainOnly,
            OfficialTool = _officialTool,
            ConfirmationRequired = true,
            IsExecutable = false,
            IsAdvanced = true,
            Explanation = _explanation,
            Detection = _detection
        });
    }

    public Task<GovernanceExecutionResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new GovernanceExecutionResult
        {
            ActionId = ActionId,
            Succeeded = false,
            Message = "This high-risk action is explain-only in v2."
        });
    }
}

public sealed class PagefileGuidanceTask : IGovernanceTask
{
    public string ActionId => "pagefile_migration_guidance";

    public Task<ActionPlanV2> InspectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var size = SafeFileSize(@"C:\pagefile.sys");
        return Task.FromResult(new ActionPlanV2
        {
            ActionId = ActionId,
            Title = "Pagefile migration guidance",
            Category = GovernanceCategory.AfterRestart,
            RiskLevel = RiskLevel.Medium,
            EstimatedFreeBytes = size,
            ActionKind = GovernanceActionKind.GuidedSettings,
            OfficialTool = GovernanceOfficialTool.None,
            RequiresAdmin = true,
            RequiresRestart = true,
            RollbackAvailable = true,
            ConfirmationRequired = true,
            IsExecutable = true,
            Explanation = "Guides the user to move the virtual memory paging file from C: to another drive. Wrong sizing can affect stability, crash dumps, and low-memory behavior.",
            Detection = size > 0
                ? $"Detected C:\\pagefile.sys at {ScanItem.FormatBytes(size)}."
                : "C:\\pagefile.sys was not detected or is inaccessible.",
            CommandPreview = "SystemPropertiesAdvanced.exe -> Performance Settings -> Advanced -> Virtual memory -> Change"
        });
    }

    public Task<GovernanceExecutionResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Process.Start(new ProcessStartInfo { FileName = "SystemPropertiesAdvanced.exe", UseShellExecute = true });
        return Task.FromResult(new GovernanceExecutionResult
        {
            ActionId = ActionId,
            Succeeded = true,
            Message = "Opened Advanced System Properties. Steps: Performance Settings -> Advanced -> Virtual memory -> Change. Uncheck automatic management, set C: to No paging file, set D: to System managed size, click Set, then restart."
        });
    }

    private static long SafeFileSize(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }
}

public sealed class KnownFolderMoveTask : IGovernanceTask
{
    private readonly string _title;
    private readonly string _registryName;

    public KnownFolderMoveTask(string actionId, string title, string registryName)
    {
        ActionId = actionId;
        _title = title;
        _registryName = registryName;
    }

    public string ActionId { get; }

    public Task<ActionPlanV2> InspectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var current = KnownFolderDetector.GetUserShellFolder(_registryName);
        var target = $@"{AppPaths.DefaultMirrorRoot}\KnownFolders\{_title.Replace(" ", "")}";
        var migrated = !string.IsNullOrWhiteSpace(current) && !current.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase);
        return Task.FromResult(new ActionPlanV2
        {
            ActionId = ActionId,
            Title = _title,
            Category = GovernanceCategory.PreventRecurrence,
            RiskLevel = RiskLevel.Low,
            ActionKind = GovernanceActionKind.UserFileMove,
            OfficialTool = GovernanceOfficialTool.None,
            RequiresAdmin = false,
            RequiresRestart = false,
            RollbackAvailable = true,
            ConfirmationRequired = true,
            IsExecutable = true,
            Explanation = "Opens the current known folder so the user can use the Windows Location tab or manual move workflow. The app does not rewrite shell-folder registry values in v2.",
            Detection = migrated ? "Already outside C:." : "Currently appears to be on C: or could not be confirmed.",
            CurrentValue = current,
            TargetValue = target,
            CommandPreview = string.IsNullOrWhiteSpace(current) ? "explorer.exe shell:usersfilesfolder" : current
        });
    }

    public Task<GovernanceExecutionResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var current = KnownFolderDetector.GetUserShellFolder(_registryName);
        Process.Start(new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(current) ? "explorer.exe" : current,
            UseShellExecute = true
        });
        return Task.FromResult(new GovernanceExecutionResult
        {
            ActionId = ActionId,
            Succeeded = true,
            Message = "Opened current known folder. Use Properties -> Location -> Move to choose a D: target, preserving Windows shell semantics."
        });
    }
}

public sealed class BrowserDownloadPathTask : IGovernanceTask
{
    private readonly string _title;
    private readonly string _relativePreferencesPath;

    public BrowserDownloadPathTask(string actionId, string title, string relativePreferencesPath)
    {
        ActionId = actionId;
        _title = title;
        _relativePreferencesPath = relativePreferencesPath;
    }

    public string ActionId { get; }

    public Task<ActionPlanV2> InspectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var current = BrowserPathDetector.GetDownloadDirectory(_relativePreferencesPath);
        var migrated = !string.IsNullOrWhiteSpace(current) && !current.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase);
        return Task.FromResult(new ActionPlanV2
        {
            ActionId = ActionId,
            Title = _title,
            Category = GovernanceCategory.PreventRecurrence,
            RiskLevel = RiskLevel.Low,
            ActionKind = GovernanceActionKind.GuidedSettings,
            OfficialTool = GovernanceOfficialTool.None,
            RequiresAdmin = false,
            RequiresRestart = false,
            RollbackAvailable = true,
            ConfirmationRequired = true,
            IsExecutable = true,
            Explanation = "Detects the browser download.default_directory from the Preferences JSON when available and guides the user to change it in browser settings.",
            Detection = migrated ? "Download directory is already outside C:." : "Download directory appears to be on C: or was not found.",
            CurrentValue = current,
            TargetValue = $@"{AppPaths.DefaultMirrorRoot}\Downloads",
            CommandPreview = "Open browser download settings manually"
        });
    }

    public Task<GovernanceExecutionResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Process.Start(new ProcessStartInfo { FileName = "ms-settings:appsfeatures", UseShellExecute = true });
        return Task.FromResult(new GovernanceExecutionResult
        {
            ActionId = ActionId,
            Succeeded = true,
            Message = "Open the browser, go to Settings -> Downloads, and change the location to a D: folder."
        });
    }
}

public sealed class ChatStoragePathTask : IGovernanceTask
{
    private readonly string _title;
    private readonly string _folderName;

    public ChatStoragePathTask(string actionId, string title, string folderName)
    {
        ActionId = actionId;
        _title = title;
        _folderName = folderName;
    }

    public string ActionId { get; }

    public Task<ActionPlanV2> InspectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var detected = ChatPathDetector.FindCommonStoragePath(_folderName);
        var size = DirectorySizeEstimator.Estimate(detected, maxFiles: 5000);
        var migrated = !string.IsNullOrWhiteSpace(detected) && !detected.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase);
        return Task.FromResult(new ActionPlanV2
        {
            ActionId = ActionId,
            Title = _title,
            Category = GovernanceCategory.PreventRecurrence,
            RiskLevel = RiskLevel.Medium,
            EstimatedFreeBytes = migrated ? 0 : size,
            ActionKind = GovernanceActionKind.GuidedSettings,
            OfficialTool = GovernanceOfficialTool.None,
            RequiresAdmin = false,
            RequiresRestart = false,
            RollbackAvailable = true,
            ConfirmationRequired = true,
            IsExecutable = true,
            Explanation = "Detects common chat-file storage folders. The actual client setting should be changed inside WeChat/QQ before moving old files.",
            Detection = string.IsNullOrWhiteSpace(detected)
                ? "No common chat storage folder was detected."
                : $"Detected {detected}. Estimated scanned size: {ScanItem.FormatBytes(size)}.",
            CurrentValue = detected,
            TargetValue = $@"{AppPaths.DefaultMirrorRoot}\ChatFiles\{_folderName}",
            CommandPreview = "Open detected folder and change the path inside the chat client settings"
        });
    }

    public Task<GovernanceExecutionResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var detected = ChatPathDetector.FindCommonStoragePath(_folderName);
        if (!string.IsNullOrWhiteSpace(detected) && Directory.Exists(detected))
        {
            Process.Start(new ProcessStartInfo { FileName = detected, UseShellExecute = true });
        }

        return Task.FromResult(new GovernanceExecutionResult
        {
            ActionId = ActionId,
            Succeeded = true,
            Message = "Opened detected storage folder when available. Change the storage path in the chat client first, then migrate old files."
        });
    }
}

public static class KnownFolderDetector
{
    public static string GetUserShellFolder(string registryName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            var value = key?.GetValue(registryName)?.ToString() ?? "";
            return Environment.ExpandEnvironmentVariables(value);
        }
        catch
        {
            return "";
        }
    }
}

public static class BrowserPathDetector
{
    public static string GetDownloadDirectory(string relativePreferencesPath)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), relativePreferencesPath);
            if (!File.Exists(path))
            {
                return "";
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.TryGetProperty("download", out var download) &&
                download.TryGetProperty("default_directory", out var defaultDirectory))
            {
                return Environment.ExpandEnvironmentVariables(defaultDirectory.GetString() ?? "");
            }
        }
        catch
        {
            // Invalid or locked browser Preferences files fall back to guided settings.
        }

        return "";
    }
}

public static class ChatPathDetector
{
    public static string FindCommonStoragePath(string folderName)
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var candidates = new[]
        {
            Path.Combine(documents, folderName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", folderName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), folderName)
        };

        return candidates.FirstOrDefault(Directory.Exists) ?? "";
    }
}

public static class DirectorySizeEstimator
{
    public static long Estimate(string root, int maxFiles)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return 0;
        }

        long total = 0;
        var count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (count++ >= maxFiles)
                {
                    break;
                }

                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    // Ignore inaccessible files in estimates.
                }
            }
        }
        catch
        {
            return total;
        }

        return total;
    }
}

public static class PrivilegeHelper
{
    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }
}

public sealed partial class MainViewModel
{
    public ObservableCollection<ActionPlanV2> GovernanceActions { get; } = [];
    public ObservableCollection<ActionPlanV2> FreeNowActions { get; } = [];
    public ObservableCollection<ActionPlanV2> AfterRestartActions { get; } = [];
    public ObservableCollection<ActionPlanV2> PreventRecurrenceActions { get; } = [];
    public ObservableCollection<CleanupModule> Modules { get; } = [];
    public ObservableCollection<CleanupCategory> CurrentCategories { get; } = [];
    public ObservableCollection<CleanupEntry> CurrentEntries { get; } = [];
    public HomeDashboardState HomeDashboard { get; } = new();

    private CleanupModule? _selectedModule;
    private CleanupStrategy _cleanupStrategy = CleanupStrategy.MoveToRecycleBin;
    private string _selectedSummary = "已选择0项，可释放空间：0 B";

    public CleanupModule? SelectedModule
    {
        get => _selectedModule;
        set => SetProperty(ref _selectedModule, value);
    }

    public CleanupStrategy CleanupStrategy
    {
        get => _cleanupStrategy;
        set => SetProperty(ref _cleanupStrategy, value);
    }

    public string SelectedSummary
    {
        get => _selectedSummary;
        set => SetProperty(ref _selectedSummary, value);
    }
}

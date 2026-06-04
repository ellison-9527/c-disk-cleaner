using System.Collections.ObjectModel;

namespace CDriveCleanupManager;

public enum CleanupModuleKind
{
    Home,
    CDriveCleanup,
    LargeFileMove,
    WeChatCleanup,
    QQCleanup,
    DuplicateCleanup,
    SoftwareUninstall,
    PrivacyCleanup,
    SoftwareCompression,
    SoftwareMove,
    PopupBlock
}

public enum CleanupStrategy
{
    MoveToRecycleBin,
    DeleteLowRiskCache,
    ReportOnly
}

public enum DuplicateScanStage
{
    Size,
    HeaderHash,
    FullHash
}

public sealed class CleanupModule : ObservableObject
{
    private bool _isSelected;

    public CleanupModuleKind Kind { get; set; }
    public string ModuleId { get; set; } = "";
    public string Name { get; set; } = "";
    public string BadgeText { get; set; } = "";
    public string HeaderTitle { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string EmptyText { get; set; } = "";
    public bool IsExecutable { get; set; } = true;
    public ObservableCollection<CleanupCategory> Categories { get; } = [];

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public int SelectedEntryCount => Categories.SelectMany(category => category.Entries).Count(entry => entry.IsSelected);
    public long SelectedBytes => Categories.SelectMany(category => category.Entries).Where(entry => entry.IsSelected).Sum(entry => entry.SizeBytes);
    public int TotalEntryCount => Categories.Sum(category => category.EntryCount);
    public long TotalBytes => Categories.Sum(category => category.SizeBytes);
    public string TotalText => ScanItem.FormatBytes(TotalBytes);
}

public sealed class DriveUsageSnapshot : ObservableObject
{
    public long TotalBytes { get; set; }
    public long UsedBytes { get; set; }
    public long FreeBytes { get; set; }
    public double UsedPercent { get; set; }
    public string TotalText => ScanItem.FormatBytes(TotalBytes);
    public string UsedText => ScanItem.FormatBytes(UsedBytes);
    public string FreeText => ScanItem.FormatBytes(FreeBytes);
    public string UsedPercentText => $"{UsedPercent:0.#}%";
}

public sealed class ModuleSummaryCard : ObservableObject
{
    public CleanupModuleKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public long EstimatedBytes { get; set; }
    public string EstimatedText => ScanItem.FormatBytes(EstimatedBytes);
}

public sealed class HomeDashboardState : ObservableObject
{
    private DriveUsageSnapshot _driveUsage = new();
    private string _lastScanText = "尚未扫描";
    private string _lastReleasedText = "0 B";
    private string _lastModuleText = "无";
    private string _quickScanStatus = "准备就绪";
    private bool _isQuickScanning;

    public DriveUsageSnapshot DriveUsage
    {
        get => _driveUsage;
        set => SetProperty(ref _driveUsage, value);
    }

    public string LastScanText
    {
        get => _lastScanText;
        set => SetProperty(ref _lastScanText, value);
    }

    public string LastReleasedText
    {
        get => _lastReleasedText;
        set => SetProperty(ref _lastReleasedText, value);
    }

    public string LastModuleText
    {
        get => _lastModuleText;
        set => SetProperty(ref _lastModuleText, value);
    }

    public string QuickScanStatus
    {
        get => _quickScanStatus;
        set => SetProperty(ref _quickScanStatus, value);
    }

    public bool IsQuickScanning
    {
        get => _isQuickScanning;
        set => SetProperty(ref _isQuickScanning, value);
    }

    public ObservableCollection<ModuleSummaryCard> ModuleSummaries { get; } = [];
}

public sealed class CleanupCategory : ObservableObject
{
    private bool _isSelected = true;

    public string CategoryId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public RiskLevel RiskLevel { get; set; }
    public ObservableCollection<CleanupEntry> Entries { get; } = [];

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public int EntryCount => Entries.Count;
    public long SizeBytes => Entries.Sum(entry => entry.SizeBytes);
    public string SizeText => ScanItem.FormatBytes(SizeBytes);
}

public sealed class CleanupEntry : ObservableObject
{
    private bool _isSelected = true;

    public string EntryId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public string SizeText => ScanItem.FormatBytes(SizeBytes);
    public RiskLevel RiskLevel { get; set; }
    public bool IsExecutable { get; set; } = true;
    public bool RequiresAdmin { get; set; }
    public bool IsGuidedOnly { get; set; }
    public string SourceActionId { get; set; } = "";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class DuplicateCandidate
{
    public long SizeBytes { get; set; }
    public DuplicateScanStage Stage { get; set; }
    public string HeaderHash { get; set; } = "";
    public string FullHash { get; set; } = "";
    public List<string> Paths { get; set; } = [];
}

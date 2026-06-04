using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace CDriveCleanupManager;

public enum RiskLevel
{
    Low,
    Medium,
    High,
    Protected
}

public enum RecommendedAction
{
    Ignore,
    Cleanup,
    Migrate,
    Review
}

public enum PlanPhase
{
    Cleanup,
    Migration
}

public enum GovernanceCategory
{
    FreeNow,
    AfterRestart,
    PreventRecurrence,
    AppsAndComponents,
    Advanced
}

public enum GovernanceActionKind
{
    OfficialTool,
    GuidedSettings,
    UserFileMove,
    ExplainOnly
}

public enum GovernanceOfficialTool
{
    None,
    StorageSense,
    CleanmgrSageset,
    CleanmgrSagerun,
    DismStartComponentCleanup,
    DismStartComponentCleanupResetBase
}

public sealed class ActionPlanV2 : ObservableObject
{
    private bool _isSelected;

    public string ActionId { get; set; } = "";
    public string Title { get; set; } = "";
    public GovernanceCategory Category { get; set; }
    public RiskLevel RiskLevel { get; set; }
    public long EstimatedFreeBytes { get; set; }
    public string EstimatedFreeText => ScanItem.FormatBytes(EstimatedFreeBytes);
    public GovernanceActionKind ActionKind { get; set; }
    public GovernanceOfficialTool OfficialTool { get; set; }
    public bool RequiresAdmin { get; set; }
    public bool RequiresRestart { get; set; }
    public bool RollbackAvailable { get; set; }
    public bool ConfirmationRequired { get; set; } = true;
    public bool IsExecutable { get; set; }
    public bool IsAdvanced { get; set; }
    public string Explanation { get; set; } = "";
    public string Detection { get; set; } = "";
    public string CommandPreview { get; set; } = "";
    public string CurrentValue { get; set; } = "";
    public string TargetValue { get; set; } = "";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class GovernanceExecutionResult
{
    public string ActionId { get; set; } = "";
    public bool Succeeded { get; set; }
    public string Message { get; set; } = "";
}

public sealed class AiGovernancePlan
{
    [JsonPropertyName("plan_id")]
    public string PlanId { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("actions")]
    public List<AiGovernanceAction> Actions { get; set; } = [];

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = [];

    [JsonPropertyName("user_confirmation_required")]
    public bool UserConfirmationRequired { get; set; } = true;
}

public sealed class AiGovernanceAction
{
    [JsonPropertyName("action_id")]
    public string ActionId { get; set; } = "";

    [JsonPropertyName("rank")]
    public int Rank { get; set; }

    [JsonPropertyName("explanation")]
    public string Explanation { get; set; } = "";
}

public sealed class ScanItem
{
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public string SizeText => FormatBytes(SizeBytes);
    public string Category { get; set; } = "";
    public RiskLevel RiskLevel { get; set; }
    public DateTimeOffset LastModified { get; set; }
    public DateTimeOffset LastAccessed { get; set; }
    public RecommendedAction RecommendedAction { get; set; }
    public string Reason { get; set; } = "";
    public bool IsLocked { get; set; }
    public bool IsWhitelisted { get; set; }
    public bool IsOneDrive { get; set; }
    public bool IsLongPath { get; set; }
    public bool IsSymbolicLink { get; set; }
    public bool IsEncrypted { get; set; }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} {units[unit]}" : $"{value:0.##} {units[unit]}";
    }
}

public sealed class ScanResult
{
    public string ScanId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? CompletedAt { get; set; }
    public List<ScanItem> Items { get; set; } = [];
    public ScanSummary Summary { get; set; } = new();
    public Dictionary<RiskLevel, int> RiskCounts { get; set; } = [];
}

public sealed class ScanSummary
{
    public int TotalItems { get; set; }
    public long CleanupBytes { get; set; }
    public long MigrationBytes { get; set; }
    public int ProtectedItems { get; set; }
}

public sealed class PlanGroup : ObservableObject
{
    private bool _isSelected;

    public string GroupId { get; set; } = Guid.NewGuid().ToString("N");
    public PlanPhase Phase { get; set; }
    public string Category { get; set; } = "";
    public RiskLevel RiskLevel { get; set; }
    public int Count { get; set; }
    public long SizeBytes { get; set; }
    public string SizeText => ScanItem.FormatBytes(SizeBytes);
    public string Reason { get; set; } = "";
    public List<ScanItem> Items { get; set; } = [];

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class AiPlan
{
    [JsonPropertyName("plan_id")]
    public string PlanId { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "";

    [JsonPropertyName("groups")]
    public List<AiPlanGroup> Groups { get; set; } = [];

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = [];

    [JsonPropertyName("user_confirmation_required")]
    public bool UserConfirmationRequired { get; set; } = true;
}

public sealed class AiPlanGroup
{
    [JsonPropertyName("category")]
    public string Category { get; set; } = "";

    [JsonPropertyName("risk_level")]
    public string RiskLevel { get; set; } = "";

    [JsonPropertyName("recommended_action")]
    public string RecommendedAction { get; set; } = "";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";
}

public sealed class WhitelistRule
{
    public string RuleType { get; set; } = "PathPrefix";
    public string Pattern { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public string Source { get; set; } = "User";
    public string Note { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class BatchStatus
{
    public string BatchId { get; set; } = "";
    public string Action { get; set; } = "";
    public bool HasEnd { get; set; }
    public int SeenOperations { get; set; }
}

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

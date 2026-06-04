using System.IO;
using System.Text.Json;

namespace CDriveCleanupManager;

public sealed class ScanHistoryRecord
{
    public DateTimeOffset? LastScanAt { get; set; }
    public long LastReleasedBytes { get; set; }
    public int LastSelectedCount { get; set; }
    public string LastModuleId { get; set; } = "";
    public CleanupStrategy LastStrategy { get; set; } = CleanupStrategy.MoveToRecycleBin;
    public string LedgerPath { get; set; } = "";
    public string ConfigPath { get; set; } = "";
}

public sealed class ScanHistoryService
{
    public string HistoryPath { get; }

    public ScanHistoryService()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        HistoryPath = Path.Combine(appData, "CDriveCleanupManager", "history", "scan-history.json");
    }

    public async Task<ScanHistoryRecord> LoadAsync()
    {
        try
        {
            if (!File.Exists(HistoryPath))
            {
                return new ScanHistoryRecord();
            }

            var json = await File.ReadAllTextAsync(HistoryPath);
            return JsonSerializer.Deserialize<ScanHistoryRecord>(json, JsonOptions.Default) ?? new ScanHistoryRecord();
        }
        catch
        {
            return new ScanHistoryRecord();
        }
    }

    public async Task SaveAsync(ScanHistoryRecord record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
        record.LedgerPath = DriveExists("D") ? AppPaths.LedgerPath : "";
        record.ConfigPath = DriveExists("D") ? AppPaths.ConfigRoot : "";
        var json = JsonSerializer.Serialize(record, JsonOptions.Default);
        await File.WriteAllTextAsync(HistoryPath, json);
    }

    public async Task RecordScanAsync(string moduleId, int selectedCount, long releasedBytes, CleanupStrategy strategy)
    {
        await SaveAsync(new ScanHistoryRecord
        {
            LastScanAt = DateTimeOffset.Now,
            LastModuleId = moduleId,
            LastSelectedCount = selectedCount,
            LastReleasedBytes = releasedBytes,
            LastStrategy = strategy
        });
    }

    public static bool DriveExists(string driveLetter)
    {
        try
        {
            var drive = new DriveInfo(driveLetter);
            return drive.IsReady;
        }
        catch
        {
            return false;
        }
    }
}

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualBasic.FileIO;

namespace CDriveCleanupManager;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private readonly WhitelistService _whitelist = new();
    private readonly AiPlanner _planner = new();
    private readonly GovernanceTaskRegistry _governanceRegistry = new();
    private readonly CleanupWorkbenchBuilder _workbenchBuilder = new();
    private readonly ScanHistoryService _scanHistory = new();
    private CancellationTokenSource? _quickScanCancellation;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await _whitelist.LoadOrCreateAsync();
        await RefreshWorkbenchAsync();
    }

    private async Task RefreshWorkbenchAsync()
    {
        await RefreshWorkbenchCoreAsync();
    }

    private void ModulesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshCurrentModule();
    }

    private async Task RefreshWorkbenchCoreAsync()
    {
        _quickScanCancellation?.Cancel();
        _quickScanCancellation = new CancellationTokenSource();
        var cancellationToken = _quickScanCancellation.Token;
        SetQuickScanState(isScanning: true, "扫描中");

        try
        {
            RefreshDriveInfo();
            UpdateDriveUsageSnapshot();
            await RefreshHistoryAsync();

            var stopwatch = Stopwatch.StartNew();
            var inspectTask = _governanceRegistry.InspectAsync(cancellationToken);
            var delayTask = Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            if (await Task.WhenAny(inspectTask, delayTask) != inspectTask)
            {
                _viewModel.HomeDashboard.QuickScanStatus = "后台加载中";
            }

            var actions = await inspectTask;
            stopwatch.Stop();
            _viewModel.HomeDashboard.QuickScanStatus = stopwatch.Elapsed > TimeSpan.FromSeconds(2)
                ? $"已后台完成，用时 {stopwatch.Elapsed.TotalSeconds:0.0} 秒"
                : $"已完成，用时 {stopwatch.Elapsed.TotalMilliseconds:0} 毫秒";

            await _planner.EnrichGovernanceActionsAsync(actions, _governanceRegistry.ActionIds, cancellationToken);
            var modules = _workbenchBuilder.BuildModules(actions);

            _viewModel.Modules.Clear();
            foreach (var module in modules)
            {
                _viewModel.Modules.Add(module);
            }

            ModulesList.SelectedIndex = 0;
            RefreshCurrentModule();
            RefreshModuleSummaries();

            if (_workbenchBuilder.AdapterWarnings.Count > 0)
            {
                _viewModel.HomeDashboard.QuickScanStatus = $"适配层警告：{_workbenchBuilder.AdapterWarnings.Count} 条";
            }
        }
        catch (OperationCanceledException)
        {
            _viewModel.HomeDashboard.QuickScanStatus = "已取消";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"快速扫描失败：{ex.Message}", "C盘清理专家", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetQuickScanState(isScanning: false, _viewModel.HomeDashboard.QuickScanStatus);
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedModule?.Kind == CleanupModuleKind.DuplicateCleanup)
        {
            await ScanDuplicateCandidatesAsync();
            return;
        }

        await RefreshWorkbenchAsync();
    }

    private void CancelQuickScanButton_Click(object sender, RoutedEventArgs e)
    {
        _quickScanCancellation?.Cancel();
    }

    private void CategoryCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: CleanupCategory category })
        {
            return;
        }

        foreach (var entry in category.Entries)
        {
            entry.IsSelected = category.IsSelected && entry.IsExecutable && !entry.IsGuidedOnly;
        }

        RefreshEntriesFromCategories();
        RefreshSelectedSummary();
    }

    private void EntryCheckBox_Click(object sender, RoutedEventArgs e)
    {
        RefreshSelectedSummary();
    }

    private void StrategyBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StrategyBox.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<CleanupStrategy>(tag, out var strategy))
        {
            _viewModel.CleanupStrategy = strategy;
        }
    }

    private async void CleanNowButton_Click(object sender, RoutedEventArgs e)
    {
        var module = _viewModel.SelectedModule;
        if (module is null)
        {
            return;
        }

        var selected = module.Categories.SelectMany(category => category.Entries)
            .Where(entry => entry.IsSelected && entry.IsExecutable)
            .ToList();

        if (selected.Count == 0)
        {
            MessageBox.Show("请先选择要处理的项目。", "C盘清理专家", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var message =
            $"模块：{module.Name}\n" +
            $"已选择：{selected.Count} 项\n" +
            $"预计释放：{ScanItem.FormatBytes(selected.Sum(entry => entry.SizeBytes))}\n" +
            $"清理策略：{StrategyToText(_viewModel.CleanupStrategy)}\n\n" +
            "所有项目将按当前策略处理。是否继续？";

        if (MessageBox.Show(message, "确认清理", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        if (_viewModel.CleanupStrategy == CleanupStrategy.ReportOnly)
        {
            await _scanHistory.RecordScanAsync(module.ModuleId, selected.Count, 0, _viewModel.CleanupStrategy);
            await RefreshHistoryAsync();
            MessageBox.Show("已生成报告模式：不会删除、迁移或调用系统工具。", "C盘清理专家", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var completed = 0;
        var failed = 0;
        long releasedBytes = 0;
        foreach (var entry in selected)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(entry.SourceActionId))
                {
                    var result = await _governanceRegistry.ExecuteAsync(entry.SourceActionId, CancellationToken.None);
                    if (!result.Succeeded)
                    {
                        failed++;
                    }
                    else
                    {
                        completed++;
                        releasedBytes += entry.SizeBytes;
                    }

                    continue;
                }

                if (!string.IsNullOrWhiteSpace(entry.Path) && Directory.Exists(entry.Path))
                {
                    DeleteDirectoryByStrategy(entry);
                    completed++;
                    releasedBytes += entry.SizeBytes;
                    continue;
                }

                failed++;
            }
            catch
            {
                failed++;
            }
        }

        await _scanHistory.RecordScanAsync(module.ModuleId, selected.Count, releasedBytes, _viewModel.CleanupStrategy);
        MessageBox.Show($"处理完成：成功 {completed} 项，失败 {failed} 项。", "C盘清理专家", MessageBoxButton.OK, MessageBoxImage.Information);
        await RefreshWorkbenchAsync();
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            $"历史记录：{_scanHistory.HistoryPath}\n配置目录：{AppPaths.ConfigRoot}\n回滚记录：{AppPaths.LedgerPath}\nAI拒绝日志：{AppPaths.AiRejectLogPath}",
            "C盘清理专家",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void RefreshCurrentModule()
    {
        if (ModulesList.SelectedItem is CleanupModule selected)
        {
            foreach (var module in _viewModel.Modules)
            {
                module.IsSelected = ReferenceEquals(module, selected);
            }

            _viewModel.SelectedModule = selected;
        }

        _viewModel.CurrentCategories.Clear();
        if (_viewModel.SelectedModule is not null)
        {
            foreach (var category in _viewModel.SelectedModule.Categories)
            {
                _viewModel.CurrentCategories.Add(category);
            }
        }

        RefreshEntriesFromCategories();
        RefreshSelectedSummary();
        TotalReleaseRun.Text = _viewModel.SelectedModule?.TotalText ?? "0 B";
    }

    private void RefreshEntriesFromCategories()
    {
        _viewModel.CurrentEntries.Clear();
        foreach (var entry in _viewModel.CurrentCategories.Where(category => category.IsSelected).SelectMany(category => category.Entries))
        {
            _viewModel.CurrentEntries.Add(entry);
        }
    }

    private async Task ScanDuplicateCandidatesAsync()
    {
        var module = _viewModel.SelectedModule;
        if (module is null)
        {
            return;
        }

        try
        {
            TotalReleaseRun.Text = "扫描中";
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + @"\Downloads",
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            }.Where(Directory.Exists).ToList();

            var files = await Task.Run(() => roots
                .SelectMany(SafeEnumerateFiles)
                .Where(path => !IsProtectedPath(path))
                .Take(3000)
                .ToList());

            var detector = new DuplicateFileDetector();
            var candidates = await Task.Run(() => detector.FindCandidates(files, CancellationToken.None).Take(100).ToList());

            module.Categories.Clear();
            var category = new CleanupCategory
            {
                CategoryId = "duplicate_candidates",
                Name = "重复候选组",
                Description = "大小、头部哈希、全量哈希均相同的候选组。",
                RiskLevel = RiskLevel.Medium
            };

            foreach (var candidate in candidates)
            {
                category.Entries.Add(new CleanupEntry
                {
                    EntryId = "duplicate_" + Math.Abs((candidate.FullHash + candidate.SizeBytes).GetHashCode()),
                    Title = $"重复文件组：{candidate.Paths.Count} 个文件",
                    Detail = "已完成大小、头部哈希、全量哈希三轮检测；删除前请展开逐项确认。",
                    Path = candidate.Paths.FirstOrDefault() ?? "",
                    SizeBytes = Math.Max(0, candidate.Paths.Count - 1) * candidate.SizeBytes,
                    RiskLevel = RiskLevel.Medium,
                    IsExecutable = false,
                    IsGuidedOnly = true,
                    IsSelected = false
                });
            }

            if (category.Entries.Count == 0)
            {
                category.Entries.Add(new CleanupEntry
                {
                    EntryId = "duplicate_none",
                    Title = "未发现重复候选组",
                    Detail = "本次只扫描下载和文档目录的前 3000 个文件。",
                    RiskLevel = RiskLevel.Low,
                    IsExecutable = false,
                    IsGuidedOnly = true,
                    IsSelected = false
                });
            }

            module.Categories.Add(category);
            RefreshCurrentModule();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"重复文件扫描失败：{ex.Message}", "C盘清理专家", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RefreshSelectedSummary()
    {
        var module = _viewModel.SelectedModule;
        if (module is null)
        {
            _viewModel.SelectedSummary = "已选择0项，可释放空间：0 B";
            return;
        }

        var selected = module.Categories.SelectMany(category => category.Entries).Where(entry => entry.IsSelected).ToList();
        _viewModel.SelectedSummary = $"已选择{selected.Count}项，可释放空间：{ScanItem.FormatBytes(selected.Sum(entry => entry.SizeBytes))}";
    }

    private void RefreshDriveInfo()
    {
        try
        {
            var drive = new DriveInfo("C");
            if (!drive.IsReady)
            {
                DriveInfoText.Text = "C盘状态不可用";
                return;
            }

            DriveInfoText.Text = $"C盘（系统盘）共 {ScanItem.FormatBytes(drive.TotalSize)}，可用 {ScanItem.FormatBytes(drive.AvailableFreeSpace)}";
        }
        catch
        {
            DriveInfoText.Text = "C盘容量读取失败";
        }
    }

    private void UpdateDriveUsageSnapshot()
    {
        try
        {
            var drive = new DriveInfo("C");
            if (!drive.IsReady)
            {
                _viewModel.HomeDashboard.DriveUsage = new DriveUsageSnapshot();
                return;
            }

            _viewModel.HomeDashboard.DriveUsage = new DriveUsageSnapshot
            {
                TotalBytes = drive.TotalSize,
                FreeBytes = drive.AvailableFreeSpace,
                UsedBytes = drive.TotalSize - drive.AvailableFreeSpace,
                UsedPercent = drive.TotalSize == 0 ? 0 : (drive.TotalSize - drive.AvailableFreeSpace) * 100d / drive.TotalSize
            };
        }
        catch
        {
            _viewModel.HomeDashboard.DriveUsage = new DriveUsageSnapshot();
        }
    }

    private async Task RefreshHistoryAsync()
    {
        var history = await _scanHistory.LoadAsync();
        _viewModel.HomeDashboard.LastScanText = history.LastScanAt is null
            ? "尚未扫描"
            : history.LastScanAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        _viewModel.HomeDashboard.LastReleasedText = ScanItem.FormatBytes(history.LastReleasedBytes);
        _viewModel.HomeDashboard.LastModuleText = string.IsNullOrWhiteSpace(history.LastModuleId) ? "无" : history.LastModuleId;
    }

    private void RefreshModuleSummaries()
    {
        _viewModel.HomeDashboard.ModuleSummaries.Clear();
        foreach (var module in _viewModel.Modules.Where(module => module.Kind is not CleanupModuleKind.Home).Take(8))
        {
            _viewModel.HomeDashboard.ModuleSummaries.Add(new ModuleSummaryCard
            {
                Kind = module.Kind,
                Name = module.Name,
                EstimatedBytes = module.TotalBytes,
                Status = module.TotalEntryCount == 0 ? "暂无项目" : $"{module.TotalEntryCount} 项"
            });
        }
    }

    private void SetQuickScanState(bool isScanning, string status)
    {
        _viewModel.HomeDashboard.IsQuickScanning = isScanning;
        _viewModel.HomeDashboard.QuickScanStatus = status;
        QuickScanButton.IsEnabled = !isScanning;
        CancelQuickScanButton.IsEnabled = isScanning;
    }

    private void DeleteDirectoryByStrategy(CleanupEntry entry)
    {
        if (IsProtectedPath(entry.Path))
        {
            throw new InvalidOperationException("受保护路径不能清理。");
        }

        if (_viewModel.CleanupStrategy == CleanupStrategy.DeleteLowRiskCache && entry.RiskLevel == RiskLevel.Low)
        {
            Directory.Delete(entry.Path, recursive: true);
            return;
        }

        FileSystem.DeleteDirectory(entry.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
    }

    private static bool IsProtectedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        var protectedPrefixes = new[]
        {
            @"C:\Windows",
            @"C:\Program Files",
            @"C:\Program Files (x86)",
            @"C:\ProgramData\Microsoft",
            @"C:\System Volume Information"
        };

        return protectedPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SafeEnumerateFiles(string root)
    {
        try
        {
            return Directory.GetFiles(root, "*", System.IO.SearchOption.AllDirectories);
        }
        catch
        {
            return [];
        }
    }

    private static string StrategyToText(CleanupStrategy strategy)
    {
        return strategy switch
        {
            CleanupStrategy.DeleteLowRiskCache => "直接删除低风险缓存",
            CleanupStrategy.ReportOnly => "仅生成报告",
            _ => "移入回收站"
        };
    }
}

using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Easy4K.Imagination.Compat;
using Easy4K.LuminolEngine;
using Easy4K.LuminolEngine.CommandBuilders;
using Easy4K.LuminolEngine.RemoteControl;
using Easy4K.Models;
using Easy4K.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Easy4K.Imagination.Views;

/// <summary>主页（Avalonia 迁移版）：路径选择、处理选项、开始处理。</summary>
public partial class MainPage : UserControl
{
    private MainViewModel Vm => App.Services;

    private string _lastVideoPath = "";
    private bool _frameParamsDialogOpen;
    private bool _suppressSrEngineEvent;
    private bool _suppressIfEngineEvent;
    private bool _suppressIfModelEvent;
    private bool _sfAudioPrecisionSyncing;
    private const bool EnforceGpuGating = true;

    public MainPage()
    {
        InitializeComponent();
        DataContext = this;

        GreetingText.Text = BuildGreeting();

        // 单文件「视频 HDR」只在 HDR 可用时出现
        var kinds = new List<string> { "图片", "音频", "视频音频超分" };
        if (Vm.IsHdrEnabled) kinds.Add("视频 HDR");
        SfKindCombo.ItemsSource = kinds;
        if (!Vm.IsHdrEnabled && Vm.SfKindIndex > 2) Vm.SfKindIndex = 0;

        SrScaleCombo.ItemsSource = new[] { 2, 3, 4 };
        IfMultiplierCombo.ItemsSource = new[] { 2, 3, 4, 5 };
        SfImageScaleCombo.ItemsSource = new[] { 2, 3, 4 };
        SfAudioPrecisionCombo.ItemsSource = new[] { "fp16", "fp32" };

        // 「种类」对齐到配置里保存的补帧模型所属的族
        var ifFamily = VfiCatalog.FamilyIndexOf(Vm.IfModel);
        if (EnforceGpuGating && VfiCatalog.IsTorchFamily(ifFamily) && !Vm.VfiTorchUsable)
            ifFamily = 0;
        _suppressIfEngineEvent = true;
        IfEngineCombo.ItemsSource = Vm.IfEngines.ToList();
        IfEngineCombo.SelectedIndex = ifFamily;
        Vm.IfEngineIndex = ifFamily;
        _suppressIfEngineEvent = false;
        ReloadIfModelCombo();

        _suppressSrEngineEvent = true;
        SrEngineCombo.ItemsSource = Vm.SrEngines.ToList();
        SrEngineCombo.SelectedIndex = Vm.SrEngineIndex;
        _suppressSrEngineEvent = false;

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged += OnVmPropertyChanged;
            Vm.ReloadOrphanTasks();
            UpdateSfPrecisionAvailability();
        };
        Unloaded += (_, _) => Vm.PropertyChanged -= OnVmPropertyChanged;
    }

    private static string BuildGreeting()
    {
        var period = DateTime.Now.Hour switch
        {
            >= 0 and < 5 => "凌晨好",
            >= 5 and < 9 => "早上好",
            >= 9 and < 11 => "上午好",
            >= 11 and < 13 => "中午好",
            >= 13 and < 17 => "下午好",
            >= 17 and < 19 => "傍晚好",
            _ => "晚上好",
        };
        var user = GetCurrentUserDisplayName();
        return string.IsNullOrEmpty(user) ? $"{period}，您今天想做些什么？" : $"{period}，{user}。您今天想做些什么？";
    }

    private static string GetCurrentUserDisplayName()
    {
        try
        {
            var size = 256u;
            var buffer = new System.Text.StringBuilder((int)size);
            if (GetUserNameEx(3, buffer, ref size) && buffer.Length > 0)
                return buffer.ToString().Trim();
        }
        catch { }
        try { return Environment.UserName?.Trim() ?? ""; } catch { return ""; }
    }

    [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserNameEx(int nameFormat, System.Text.StringBuilder lpName, ref uint nSize);

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Vm.IfModel))
            Vm.RefreshIfMultiplierLock(Vm.IfModel);
        if (e.PropertyName == nameof(Vm.UseCpuProcessing))
            UpdateSfPrecisionAvailability();
    }

    private void UpdateSfPrecisionAvailability()
    {
        if (Vm.UseCpuProcessing && Vm.SfAudioPrecision == "fp16")
            SetSfAudioPrecision("fp32");
    }

    // ===================== 超分算法 / 补帧种类与模型 =====================

    private void OnSrEngineSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSrEngineEvent) return;
        var idx = SrEngineCombo.SelectedIndex;
        if (idx < 0) return;
        Vm.SwitchSrEngine(idx);
    }

    private async void OnIfEngineSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressIfEngineEvent) return;
        var idx = IfEngineCombo.SelectedIndex;
        if (idx < 0) return;
        if (EnforceGpuGating && VfiCatalog.IsTorchFamily(idx) && !Vm.VfiTorchUsable)
        {
            await WarnTorchEngineNeedsNvidiaAsync();
            return;
        }
        Vm.IfEngineIndex = idx;
        ReloadIfModelCombo();
    }

    private async Task WarnTorchEngineNeedsNvidiaAsync()
    {
        _suppressIfEngineEvent = true;
        try
        {
            IfEngineCombo.SelectedIndex = 0;
            Vm.IfEngineIndex = 0;
        }
        finally { _suppressIfEngineEvent = false; }
        ReloadIfModelCombo();

        await Ui.AlertAsync("这个补帧种类需要 NVIDIA 显卡",
            "RIFE / DRBA / GMFSS / GIMM-VFI 上游只有 PyTorch 实现，依赖 CUDA / cupy，AMD 显卡与核显跑不了。\n\n"
            + "Bro 去买老黄的 RTX 显卡就可以开启本补帧种类了哦！\n\n"
            + "已退回 NCNN-RIFE（Vulkan，全显卡通用）。");
    }

    private void ReloadIfModelCombo()
    {
        var models = Vm.GetIfModels();

        IfModelCombo.SelectionChanged -= OnIfModelSelectionChanged;
        IfModelCombo.ItemsSource = null;
        IfModelCombo.SelectedItem = null;
        IfModelCombo.ItemsSource = models.ToList();

        var selected = "";
        if (models.Count > 0)
        {
            selected = models.Contains(Vm.IfModel) ? Vm.IfModel
                : models.Contains(Vm.DefaultIfModel) ? Vm.DefaultIfModel
                : models[0];
        }
        IfModelCombo.SelectedItem = selected;
        Vm.IfModel = selected;
        Vm.RefreshIfMultiplierLock(selected);
        IfModelCombo.SelectionChanged += OnIfModelSelectionChanged;
    }

    private async void OnIfModelSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressIfModelEvent) return;
        var m = IfModelCombo.SelectedItem is string s ? s : "";
        if (EnforceGpuGating && VfiCatalog.IsTorchModel(m) && !Vm.VfiTorchUsable)
        {
            await WarnTorchModelNeedsNvidiaAsync(m);
            return;
        }
        if (m != Vm.IfModel) Vm.IfModel = m;
        Vm.RefreshIfMultiplierLock(m);
    }

    private async Task WarnTorchModelNeedsNvidiaAsync(string tried)
    {
        var fallback = Vm.IfModel;
        if (string.IsNullOrEmpty(fallback) || VfiCatalog.IsTorchModel(fallback))
            fallback = Vm.GetIfModels().FirstOrDefault(x => !VfiCatalog.IsTorchModel(x)) ?? "";

        _suppressIfModelEvent = true;
        try
        {
            IfModelCombo.SelectedItem = fallback;
            Vm.IfModel = fallback;
            Vm.RefreshIfMultiplierLock(fallback);
        }
        finally { _suppressIfModelEvent = false; }

        await Ui.AlertAsync("这个模型需要 NVIDIA 显卡",
            $"{tried} 上游只有 PyTorch 版实现，依赖 CUDA / cupy，AMD 显卡与核显跑不了。\n\n"
            + "Bro 去买老黄的 RTX 显卡就可以开启本补帧模型了哦！\n\n"
            + "AMD / Intel 显卡请继续用 NCNN-RIFE 种类下的模型。\n"
            + $"已回退到：{fallback}");
    }

    // ===================== 单文件精度 =====================

    private async void OnSfPrecisionSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        await Task.Yield();
        if (_sfAudioPrecisionSyncing) return;
        if (!Vm.UseCpuProcessing) return;
        if (!string.Equals(Vm.SfAudioPrecision, "fp16", StringComparison.OrdinalIgnoreCase)) return;

        SetSfAudioPrecision("fp32");
        await Ui.AlertAsync("CPU 处理模式下不能用 FP16",
            "FP16 权重包只能在 GPU 上推理，已经开启「使用 CPU 处理所有模型」，所以单文件 AudioSR 也只能用 FP32。\n\n"
            + "本次已把精度改回 fp32；想用 fp16 请先在高级页关掉 CPU 处理模式。");
    }

    private void SetSfAudioPrecision(string value)
    {
        _sfAudioPrecisionSyncing = true;
        try { Vm.SfAudioPrecision = value; }
        finally { _sfAudioPrecisionSyncing = false; }
    }

    // ===================== 输入 / 目录 =====================

    private async void OnBrowseInput(object? sender, RoutedEventArgs e) => await PickVideoAsync();

    private void OnClearInputVideo(object? sender, RoutedEventArgs e)
    {
        Vm.ClearInputVideo();
        App.MainWindow?.ShowNotice("已清除输入视频", "检测结果与可用输出已同步清空，选好新视频即可再次开始处理。",
            "重新选择视频", async () => await PickVideoAsync());
    }

    private async void OnInputVideoTextChanged(object? sender, TextChangedEventArgs e)
    {
        var path = (sender as TextBox)?.Text?.Trim() ?? "";
        if (path == _lastVideoPath) return;
        _lastVideoPath = path;
        await Vm.DetectVideoAsync(path);
    }

    private async void OnFrameFolderTextChanged(object? sender, TextChangedEventArgs e)
    {
        var path = (sender as TextBox)?.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(path))
        {
            Vm.ClearExternalFrames();
            return;
        }
        if (Directory.Exists(path))
        {
            var prev = Vm.ExternalFramesDir;
            await Vm.ImportFrameFolderAsync(path);
            if (Vm.HasExternalFrames && Vm.ExternalFramesDir != prev)
                await ShowFrameParamsDialogAsync();
        }
    }

    private async Task ShowFrameParamsDialogAsync()
    {
        if (_frameParamsDialogOpen) return;
        if (!string.IsNullOrEmpty(Vm.InputVideo)) return;
        _frameParamsDialogOpen = true;
        try
        {
            var count = 0;
            var dir = Vm.ExternalFramesDir;
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                count = Directory.GetFiles(dir, "*.png").Length;

            var widthBox = new TextBox { PlaceholderText = "分辨率宽度，如 1920" };
            var heightBox = new TextBox { PlaceholderText = "分辨率高度，如 1080" };
            var framesBox = new TextBox { PlaceholderText = "图片张数（帧数）", Text = count > 0 ? count.ToString() : "" };
            var fpsBox = new TextBox { PlaceholderText = "原视频帧率，如 24 / 60 / 23.976" };

            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(widthBox);
            panel.Children.Add(heightBox);
            panel.Children.Add(framesBox);
            panel.Children.Add(fpsBox);

            var dlg = new FAContentDialog
            {
                Title = "帧文件夹参数",
                Content = panel,
                PrimaryButtonText = "确定",
                CloseButtonText = "取消",
                DefaultButton = FAContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false,
            };

            bool TryNum(TextBox b, out double v) => double.TryParse(b.Text?.Trim(), out v);
            bool ParamsValid() =>
                TryNum(widthBox, out var w) && w >= 1
                && TryNum(heightBox, out var h) && h >= 1
                && TryNum(framesBox, out var f) && f >= 1
                && TryNum(fpsBox, out var fps) && fps > 0;
            void UpdatePrimary() => dlg.IsPrimaryButtonEnabled = ParamsValid();

            widthBox.TextChanged += (_, _) => UpdatePrimary();
            heightBox.TextChanged += (_, _) => UpdatePrimary();
            framesBox.TextChanged += (_, _) => UpdatePrimary();
            fpsBox.TextChanged += (_, _) => UpdatePrimary();

            if (await dlg.ShowAsync(App.MainWindow) != FAContentDialogResult.Primary) return;

            TryNum(widthBox, out var wv);
            TryNum(heightBox, out var hv);
            TryNum(framesBox, out var fv);
            TryNum(fpsBox, out var fpsv);
            Vm.SetManualVideoInfo((int)Math.Round(wv), (int)Math.Round(hv), (long)Math.Round(fv), fpsv);
        }
        finally
        {
            _frameParamsDialogOpen = false;
        }
    }

    private async void OnBrowseTemp(object? sender, RoutedEventArgs e) => await App.MainWindow!.ChooseTempFolderAsync();

    private async void OnBrowseOutput(object? sender, RoutedEventArgs e) => await App.MainWindow!.ChooseOutputFolderAsync();

    private async void OnExtractAudio(object? sender, RoutedEventArgs e)
    {
        await Vm.ExtractAudioAsync();
        if (File.Exists(Vm.ExtractedAudioPath))
            App.MainWindow?.ShowNotice("音频提取完成", $"已保存到 {Vm.ExtractedAudioPath}",
                "打开临时目录", () => App.MainWindow?.OpenTempFolder());
        else
            App.MainWindow?.ShowNotice("音频提取失败", "失败原因见「进行中」页的日志与 ffmpeg 输出。");
    }

    private async void OnImportFrameFolder(object? sender, RoutedEventArgs e) => await ImportFrameFolderAsync();

    private async Task ImportFrameFolderAsync()
    {
        if (RemoteSession.IsActive)
        {
            var remote = await App.MainWindow!.PickRemotePathAsync(folder: true, kind: "video", start: Vm.ExternalFramesDir);
            if (string.IsNullOrWhiteSpace(remote)) return;
            var prevRemote = Vm.ExternalFramesDir;
            await Vm.ImportFrameFolderAsync(remote);
            if (Vm.HasExternalFrames && Vm.ExternalFramesDir != prevRemote)
                await ShowFrameParamsDialogAsync();
            return;
        }

        var folder = await Ui.PickFolderAsync("导入帧文件夹");
        if (folder is null) return;
        var prev = Vm.ExternalFramesDir;
        await Vm.ImportFrameFolderAsync(folder);
        if (Vm.HasExternalFrames && Vm.ExternalFramesDir != prev)
            await ShowFrameParamsDialogAsync();
    }

    private void OnClearFrameFolder(object? sender, RoutedEventArgs e)
    {
        Vm.ClearExternalFrames();
        App.MainWindow?.ShowNotice("已清除帧文件夹", "流程恢复为从输入视频拆帧，请确认输入视频已选择。",
            "重新导入帧文件夹", async () => await ImportFrameFolderAsync());
    }

    private bool _pickVideoOpen;

    private async Task PickVideoAsync()
    {
        if (_pickVideoOpen) return;
        _pickVideoOpen = true;
        try
        {
            if (RemoteSession.IsActive)
            {
                var remote = await App.MainWindow!.PickRemotePathAsync(folder: false, kind: "video", start: null);
                if (!string.IsNullOrWhiteSpace(remote))
                {
                    _lastVideoPath = remote;
                    await Vm.SetInputVideoAsync(remote);
                }
                return;
            }

            var file = await Ui.PickFileAsync("选择输入视频", "视频文件", new[] { "*.mp4", "*.mkv", "*.avi", "*.mov" });
            if (file is not null)
            {
                _lastVideoPath = file;
                await Vm.SetInputVideoAsync(file);
            }
        }
        finally { _pickVideoOpen = false; }
    }

    // ===================== 单文件超分 =====================

    private async void OnBrowseSfInput(object? sender, RoutedEventArgs e)
    {
        string[] patterns = Vm.SfIsImage
            ? new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" }
            : Vm.SfIsVideoHdr || Vm.SfIsVideoAudio
                ? new[] { "*.mp4", "*.mkv", "*.mov", "*.avi", "*.ts", "*.m2ts", "*.webm" }
                : new[] { "*.wav", "*.mp3", "*.flac", "*.m4a", "*.aac", "*.ogg", "*.wma" };

        var file = await Ui.PickFileAsync("选择单文件输入", "输入文件", patterns);
        if (file is not null) Vm.SfInput = file;
    }

    private void OnClearSfInput(object? sender, RoutedEventArgs e) => Vm.SfInput = "";

    private async void OnStartSingleFile(object? sender, RoutedEventArgs e)
    {
        await Vm.StartSingleFileAsync();
        if (Vm.SfStatus.StartsWith("完成：", StringComparison.Ordinal))
            App.MainWindow?.ShowNotice("单文件超分完成", Vm.SfStatus[3..]);
        else if (!string.IsNullOrEmpty(Vm.SfStatus))
            App.MainWindow?.ShowNotice("单文件超分未完成", Vm.SfStatus);
    }

    private void OnStopSingleFile(object? sender, RoutedEventArgs e) => Vm.StopSingleFile();

    // ===================== 开始 / 停止 / 清理 =====================

    private async void OnStart(object? sender, RoutedEventArgs e) => await StartWithFrameParamsAsync();

    private async Task StartWithFrameParamsAsync()
    {
        if (RemoteSession.IsActive)
        {
            await Vm.StartAsync();
            return;
        }

        if (IfModelCombo.SelectedItem is string m && m != Vm.IfModel)
            Vm.IfModel = m;

        if (Vm.HasExternalFrames && (Vm.Video is null || !Vm.Video.IsValid))
        {
            await ShowFrameParamsDialogAsync();
            if (Vm.Video is null || !Vm.Video.IsValid) return;
        }

        if (!await Vm.ConfirmStartAsync()) return;

        bool inputReady;
        if (Vm.Video is null || !Vm.Video.IsValid) inputReady = false;
        else if (!Vm.HasExternalFrames && !File.Exists(Vm.InputVideo)) inputReady = false;
        else inputReady = true;

        if (inputReady && !Vm.SkipStartupSelfTest)
        {
            var (outcome, reason) = await Vm.RunPreProcessTestAsync();
            if (outcome == MainViewModel.PreProcessTestOutcome.Failed)
            {
                await ShowPreTestFailedAsync(reason);
                return;
            }
            if (outcome == MainViewModel.PreProcessTestOutcome.Canceled)
            {
                Vm.Logger.Warn("已取消本次处理（未运行正式流程）");
                return;
            }
        }

        await Vm.StartAsync();
    }

    private async Task ShowPreTestFailedAsync(string? reason)
    {
        Vm.Logger.Error("处理前测试未通过，已取消本次正式处理");
        await Ui.AlertAsync("处理前测试未通过",
            "正式处理开始前，软件先用 1 秒测试视频按你当前勾选的流程验证，但未能正常跑通，已取消本次正式处理。\n\n"
            + (string.IsNullOrWhiteSpace(reason) ? "" : $"原因：{reason}\n\n")
            + "请查看「进行中」页的命令输出与日志定位问题（例如所选模型不兼容当前显卡、工具未就绪），调整后再试。");
        App.MainWindow?.HideNavAndGoHome();
    }

    private void OnStop(object? sender, RoutedEventArgs e) => Vm.Stop();

    private async void OnCleanTemp(object? sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not null) await App.MainWindow.CleanTempAsync();
    }

    // ===================== 孤儿执行任务 =====================

    private async void OnAddOrphanTask(object? sender, RoutedEventArgs e)
    {
        if (!Vm.CanStart)
        {
            var reason = string.IsNullOrWhiteSpace(Vm.CanStartReason)
                ? "请先点「浏览」选择输入视频（帧文件夹则点「导入帧文件夹」）。"
                : Vm.CanStartReason;
            await Ui.AlertAsync("还不能添加孤儿执行任务", reason);
            return;
        }

        var datePicker = new DatePicker
        {
            SelectedDate = DateTimeOffset.Now,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var timePicker = new TimePicker
        {
            ClockIdentifier = "24HourClock",
            SelectedTime = NextQuarterHour(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "到点自动启动 Easy4K，按当前选项处理这支视频，跑完自动关闭；期间可继续排队其它任务。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(datePicker);
        panel.Children.Add(timePicker);

        var dlg = new FAContentDialog
        {
            Title = "选择孤儿模式启动时间",
            Content = panel,
            PrimaryButtonText = "添加任务",
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Primary,
        };
        if (await dlg.ShowAsync(App.MainWindow) != FAContentDialogResult.Primary) return;

        var date = datePicker.SelectedDate?.DateTime.Date ?? DateTime.Now.Date;
        var time = timePicker.SelectedTime ?? NextQuarterHour();
        var when = date + time;
        var today = DateTime.Now;

        if (when.Year < today.Year)
        {
            App.MainWindow?.ShowNotice("今夕是何年?",
                $"现在是 {today:yyyy} 年，孤儿任务只能排在 {today:yyyy} 年内，不能往回排到 {when:yyyy} 年。");
            return;
        }
        if (when.Year > today.Year)
        {
            App.MainWindow?.ShowNotice("并非永远哦",
                $"孤儿任务只能排在 {today:yyyy} 年内，不能排到 {when:yyyy} 年。");
            return;
        }
        if (when <= today)
        {
            App.MainWindow?.ShowNotice("启动时间已过去", "请选一个还没到的时间点，任务才能排进队列。");
            return;
        }

        var conflict = Vm.OrphanTasks
            .Where(t => SameDrive(t.Settings.TempRoot, Vm.TempRoot))
            .OrderBy(t => t.RunAt)
            .FirstOrDefault();

        var videoName = Vm.HasExternalFrames
            ? Path.GetFileName(Vm.ExternalFramesDir.TrimEnd('\\', '/'))
            : Path.GetFileName(Vm.InputVideo);

        var content = "点「确认添加」后，Easy4K 会创建一个静默后台进程（Easy4K.Orphan.exe：没有窗口、不在任务栏显示）。\n\n"
                    + $"启动时间：{when:yyyy-MM-dd HH:mm}\n"
                    + $"到点会自动启动 Easy4K 处理「{videoName}」，跑完再自动关闭。\n\n"
                    + "任务是一个接一个执行的：前一个没跑完，这个会等它结束再开始，不会同时开两个。\n\n"
                    + "期间可以继续排其它任务；不想执行了就在任务列表里点「删除」。";
        if (conflict is not null)
            content += $"\n\n注意：已排队的「{conflict.DisplayName}」（{conflict.RunAt:yyyy-MM-dd HH:mm}）跟这条任务用的是同一块盘上的临时目录：\n"
                     + $"{Vm.TempRoot}\n要不要在这条任务启动时先强制清理？";

        var confirm = new FAContentDialog
        {
            Title = "确认添加孤儿执行任务",
            Content = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap },
            DefaultButton = FAContentDialogButton.Primary,
        };
        if (conflict is null)
        {
            confirm.PrimaryButtonText = "确认添加";
            confirm.CloseButtonText = "取消";
        }
        else
        {
            confirm.PrimaryButtonText = "启动前强制清理";
            confirm.SecondaryButtonText = "不清理，直接启动";
            confirm.CloseButtonText = "取消";
        }

        var result = await confirm.ShowAsync(App.MainWindow);
        if (result == FAContentDialogResult.None) return;

        var cleanTemp = conflict is null || result == FAContentDialogResult.Primary;
        var task = Vm.AddOrphanTask(when, cleanTemp);
        App.MainWindow?.ShowNotice("已添加孤儿执行任务",
            $"{task.RunAt:yyyy-MM-dd HH:mm:ss} 将自动启动 Easy4K 处理「{task.DisplayName}」。当前有 {Vm.OrphanTasks.Count} 个孤儿执行任务。");
    }

    private static bool SameDrive(string a, string b)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            var ra = Path.GetPathRoot(Path.GetFullPath(a));
            var rb = Path.GetPathRoot(Path.GetFullPath(b));
            return !string.IsNullOrEmpty(ra) && ra.Equals(rb, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private void OnRemoveOrphanTask(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;
        var task = Vm.OrphanTasks.FirstOrDefault(t => t.Id == id);
        if (task is null) return;
        Vm.RemoveOrphanTask(task);
        App.MainWindow?.ShowNotice("已删除孤儿执行任务",
            $"「{task.DisplayName}」不会再自动执行。当前有 {Vm.OrphanTasks.Count} 个孤儿执行任务。");
    }

    private static TimeSpan NextQuarterHour()
    {
        var now = DateTime.Now;
        var next = now.AddMinutes(15 - now.Minute % 15).AddSeconds(-now.Second);
        return next.TimeOfDay;
    }
}

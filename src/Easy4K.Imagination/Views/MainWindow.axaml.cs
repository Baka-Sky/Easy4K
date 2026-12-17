using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Easy4K.Imagination.Compat;
using Easy4K.LuminolEngine;
using Easy4K.LuminolEngine.RemoteControl;
using Easy4K.Models;
using Easy4K.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Easy4K.Imagination.Views;

/// <summary>
/// 主窗口（Avalonia 迁移版）：导航、通知条、远程控制覆盖层、欢迎层。
/// 对应主程序的 MainWindow.xaml / MainWindow.xaml.cs。
/// </summary>
public partial class MainWindow : Window
{
    private MainViewModel Vm => App.Services;

    private Control? _mainPage, _advancedPage, _progressPage, _settingsPage, _aboutPage, _introPage, _guidePage, _remoteClientPage;
    private string _currentTag = "";
    private bool _allowClose;

    private DispatcherTimer? _noticeTimer;
    private Action? _noticeAction;

    private RemoteControlServer? _remote;
    private bool _cacheDialogOpen;
    private int _cacheWarnCount;
    private bool _welcomeActive;

    private static readonly FontFamily AppFont =
        new("avares://Easy4K.Imagination/Assets/Fonts/HarmonyOS_Sans_SC_Regular.ttf#HarmonyOS Sans SC");

    public MainWindow()
    {
        InitializeComponent();

        Title = $"Easy4K 3 · Imagination  v{Vm.Version}";
        TitleText.Text = "Easy4K 3";
        VersionText.Text = $"v{Vm.Version} · Avalonia 迁移测试";

        Closing += OnClosing;
        InitEvents();
        ApplyThemeFromSettings(Vm.SavedTheme);

        NavigatePage("ez");

#if DEBUG
        NavIntro.IsVisible = true;
        NavGuide.IsVisible = true;
#endif

        // 首次启动：显示欢迎层（迁移版为静态排版淡入，不再复刻 WelcomeHero 粒子动画）
        if (!Vm.WelcomeShown)
        {
            ShowWelcome();
            Vm.MarkWelcomeShown();
        }
    }

    // ===================== 事件装配 =====================

    private void InitEvents()
    {
        Vm.ProcessingStarted += () => Dispatcher.UIThread.Post(() =>
        {
            RemoteControlServer.Current?.PushStarted();
            NavProgress.IsVisible = true;
            NavigatePage("progress");
        });

        Vm.ProcessingCompleted += r => Dispatcher.UIThread.Post(() =>
        {
            NavProgress.IsVisible = false;
            NavigatePage("ez");
            if (RemoteControlServer.IsActive || RemoteSession.IsActive) return;
            Vm.TryGenerateReport(r.OutputPath, r.StepsText, r.Elapsed);
            _ = ShowCompletionDialogAsync(r);
        });

        Vm.SingleFileFinished += ok => Dispatcher.UIThread.Post(() =>
        {
            if (!ok) return;
            NavProgress.IsVisible = false;
            NavigatePage("ez");
        });

        Vm.ProgressChanged += p =>
        {
            RemoteControlServer.Current?.PushProgress(p);
            Dispatcher.UIThread.Post(() =>
            {
                if (p.Total > 0) ThinProgress.Value = p.Percent;
                ThinProgress.IsVisible = Vm.IsProcessing && _currentTag != "progress";
            });
        };

        Vm.StartFailed += msg => Dispatcher.UIThread.Post(() => _ = Ui.AlertAsync("无法开始处理", msg));

        Vm.TempCacheMismatchDetected += fromStart => Dispatcher.UIThread.Post(async () =>
        {
            if (RemoteControlServer.IsActive || RemoteSession.IsActive)
            {
                Vm.DialogResult(true);
                return;
            }
            if (_cacheDialogOpen)
            {
                Vm.DialogResult(false);
                return;
            }

            _cacheDialogOpen = true;
            if (fromStart) _cacheWarnCount++;
            try
            {
                var angry = fromStart && _cacheWarnCount >= 5;
                var dlg = new FAContentDialog
                {
                    Title = angry ? "你为什么不听呢" : "临时目录有旧文件",
                    Content = new TextBlock
                    {
                        Text = angry
                            ? "欸朋友，我跟你说话你怎么不听呢？都说了临时目录有旧文件会导致处理中断，你为什么不听呢？\n\n请重新选择临时目录，或先清理缓存！"
                            : "当前临时目录中的缓存来自其他视频，直接处理会被旧缓存误导导致中断。\n\n请重新选择临时目录，或先清理缓存。",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    PrimaryButtonText = "重新选择临时目录",
                    SecondaryButtonText = "清理缓存",
                    CloseButtonText = "取消",
                    DefaultButton = FAContentDialogButton.Primary,
                };
                var r = await dlg.ShowAsync(this);
                if (r == FAContentDialogResult.Primary)
                    await PickTempFolderAsync();
                else if (r == FAContentDialogResult.Secondary)
                    await ConfirmCleanTempAsync();

                Vm.RefreshCacheBlock();
                var resolved = !Vm.CacheBlocked;
                if (resolved) _cacheWarnCount = 0;
                Vm.DialogResult(resolved);
            }
            finally
            {
                _cacheDialogOpen = false;
            }
        });

        Vm.VariableFrameRateDetected += () => Dispatcher.UIThread.Post(async () =>
        {
            if (RemoteControlServer.IsActive || RemoteSession.IsActive)
            {
                Vm.DialogResult(true);
                return;
            }
            var dlg = new FAContentDialog
            {
                Title = "检测到动态帧率",
                Content = new TextBlock
                {
                    Text = "当前视频是动态帧率（VFR）。启动流水线前会先自动转换为静态帧率（CFR），转换会多花一些时间，请耐心等待。\n\n是否继续处理？",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "更换当前视频",
                SecondaryButtonText = "继续处理",
                CloseButtonText = "取消",
                DefaultButton = FAContentDialogButton.Primary,
            };
            var r = await dlg.ShowAsync(this);
            if (r == FAContentDialogResult.Primary)
            {
                Vm.DialogResult(false);
                await PickVideoAsync();
            }
            else if (r == FAContentDialogResult.Secondary)
            {
                Vm.DialogResult(true);
            }
            else
            {
                Vm.DialogResult(false);
            }
        });

        Vm.VariableFrameRateNoticed += () => Dispatcher.UIThread.Post(() =>
            ShowNotice("检测到动态帧率", "该视频是 VFR；开始处理前会先自动转成静态帧率（CFR）。"));

        Vm.CpuFinalWarningRequired += () => Dispatcher.UIThread.Post(async () =>
        {
            if (RemoteControlServer.IsActive || RemoteSession.IsActive)
            {
                Vm.DialogResult(true);
                return;
            }
            var ok = await Ui.ConfirmAsync(
                "不建议开启 CPU 处理",
                "当前已开启 CPU 处理模式，所有模型将使用 CPU 推理，处理速度会大幅下降（可能比 GPU 慢 10 倍以上）。\n\n确定要以 CPU 模式启动处理吗？",
                "继续处理", "取消", defaultPrimary: false);
            Vm.DialogResult(ok);
        });

        Vm.TurboDisabledRequired += reason => Dispatcher.UIThread.Post(async () =>
        {
            if (RemoteControlServer.IsActive || RemoteSession.IsActive) return;
            var switchDir = await Ui.ConfirmAsync("涡轮模式未生效", reason, "切换临时目录", "知道了", defaultPrimary: false);
            if (switchDir) await ChooseTempFolderAsync();
        });

        Vm.FailureReportSaved += path => Dispatcher.UIThread.Post(() =>
            ShowNotice("已生成失败报告", path, "打开报告目录", () => OpenFolder(Path.GetDirectoryName(path) ?? path)));
    }

    // ===================== 导航 =====================

    private void NavigatePage(string tag)
    {
        Control page = tag switch
        {
            "adv" => _advancedPage ??= new AdvancedPage(),
            "progress" => _progressPage ??= new ProgressPage(),
            "settings" => _settingsPage ??= new SettingsPage(),
            "about" => _aboutPage ??= new AboutPage(),
            "intro" => _introPage ??= new IntroPage(),
            "guide" => _guidePage ??= new GuidePage(),
            "remote" => _remoteClientPage ??= new RemoteClientPage(),
            _ => _mainPage ??= new MainPage(),
        };

        RootHost.Content = page;
        _currentTag = tag;
        ThinProgress.IsVisible = Vm.IsProcessing && tag != "progress";
        UpdateNavHighlight(tag);
    }

    private void UpdateNavHighlight(string tag)
    {
        NavHome.Classes.Set("active", tag == "ez");
        NavAdv.Classes.Set("active", tag == "adv");
        NavProgress.Classes.Set("active", tag == "progress");
        NavIntro.Classes.Set("active", tag == "intro");
        NavGuide.Classes.Set("active", tag == "guide");
    }

    private void OnNavHome(object? sender, RoutedEventArgs e) => NavigatePage("ez");
    private void OnNavAdv(object? sender, RoutedEventArgs e) => NavigatePage("adv");
    private void OnNavProgress(object? sender, RoutedEventArgs e) => NavigatePage("progress");
    private void OnNavIntro(object? sender, RoutedEventArgs e) => NavigatePage("intro");
    private void OnNavGuide(object? sender, RoutedEventArgs e) => NavigatePage("guide");
    private void OnNavSettings(object? sender, RoutedEventArgs e) => NavigatePage("settings");
    private void OnOpenRemoteClient(object? sender, RoutedEventArgs e) => NavigateToRemoteClient();

    public void NavigateToHome() => NavigatePage("ez");
    public void NavigateToProgress() => NavigatePage("progress");
    public void NavigateToSettings() => NavigatePage("settings");
    public void NavigateToAbout() => NavigatePage("about");
    public void NavigateToRemoteClient() => NavigatePage("remote");

    public void HideNavAndGoHome()
    {
        NavProgress.IsVisible = false;
        NavigatePage("ez");
    }

    // ===================== 通知条 =====================

    public void ShowNotice(string title, string message, string? actionText = null, Action? action = null)
    {
        NoticeTitle.Text = title;
        NoticeMessage.Text = message;
        NoticeActionButton.Content = actionText ?? "";
        NoticeActionButton.IsVisible = actionText is not null;
        _noticeAction = actionText is null ? null : action;

        NoticeBar.IsVisible = true;
        NoticeBar.Opacity = 1;

        _noticeTimer?.Stop();
        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _noticeTimer.Tick += (_, _) => HideNotice();
        _noticeTimer.Start();
    }

    private void OnNoticeAction(object? sender, RoutedEventArgs e)
    {
        var action = _noticeAction;
        HideNotice();
        action?.Invoke();
    }

    private void OnNoticeClose(object? sender, RoutedEventArgs e) => HideNotice();

    private void HideNotice()
    {
        _noticeTimer?.Stop();
        _noticeTimer = null;
        _noticeAction = null;
        NoticeBar.IsVisible = false;
    }

    // ===================== 对话框 / 目录 =====================

    public Task ShowInfoDialogAsync(string title, string content) => Ui.AlertAsync(title, content);

    public async Task<bool> ShowChoiceDialogAsync(string title, string content, string primaryText, string closeText)
        => await Ui.ConfirmAsync(title, content, primaryText, closeText);

    public Task ShowHelpAsync() => Ui.AlertAsync("使用说明", HelpText);

    public Task ShowAboutAsync() => Ui.AlertAsync("关于 Easy4K 3 · Imagination", AboutText);

    public string AboutText =>
        $"Easy4K 3 v{Vm.Version} - 一键视频超分补帧工具\n\n代号 Imagination（上一代代号 Hikari）\n" +
        "本迁移测试版界面框架：Avalonia 12 + FluentAvalonia（原版为 WinUI 3 / Windows App SDK）\n\n" +
        "本软件完全免费，无任何收费内容。\n\n" +
        "附加能力（「高级」页）：帧去重（自研 SFDP 孪生网络 ONNX，DirectML / CPU 自动降级）、\n" +
        "  转场优化（PySceneDetect 检测镜头切换，转场处不插值）、音频超分（AudioSR，48kHz 高带宽重建）。\n" +
        "性能选项：四段解析线程（解码 / 编码分开）、流水线 GPU 指定、涡轮多段并行、\n" +
        "  HDR 由 NVEncC 完成、FFmpeg 处理失败自动回退 CPU。\n\n" +
        "========== 免责声明 ==========\n\n" +
        "1. 本软件以\"现状\"（AS-IS）提供，开发者不对其正确性、可靠性、完整性及适用性作任何明示或暗示保证。\n\n" +
        "2. 使用本软件及所调用第三方组件产生的一切后果（处理结果错误、文件损坏或丢失、硬件故障、系统崩溃、数据泄露、时间与经济损失等），均由使用者自行承担。\n\n" +
        "3. 软件运行时会调用系统全部 CPU/GPU 资源，可能导致设备高负载、发热、降频甚至崩溃，请自行评估风险。\n\n" +
        "4. 输出的视频/音频内容之版权、合法性与用途由使用者自行负责，请勿用于任何非法用途。\n\n" +
        "5. 所调用的第三方组件受其各自许可证约束，使用前请自行查阅并遵守。\n\n" +
        "6. 使用本软件即表示已阅读并同意以上全部条款；不同意请立即停止使用并删除本软件。\n\n" +
        "========== 版权信息 ==========\n\n" +
        $"Copyright © 2025-{DateTime.Now.Year} Wells,Jiang. All rights reserved.\n" +
        "Easy4K 源代码依据 GPL-3.0 发布。\n" +
        "Easy4K 名称、图标及 SFDP 帧去重算法的版权归 Wells,Jiang 所有；Siamese NET AI 模型依据 CC BY-NC 4.0 开源。\n" +
        "项目主页：https://github.com/Baka-Sky/Easy4K\n" +
        "模型主页：https://huggingface.co/Sudabaka/SFDP-Siamese-NET-AI";

    private static string HelpText =>
        "1. 选择输入视频\n2. 自动检测分辨率/帧率\n3. 勾选要执行的处理（超分/补帧/合并/音频/HDR）\n" +
        "4. 选择模型与倍率（超分倍率会自动过滤可用模型）\n5. 点击开始处理\n\n" +
        "处理流程：拆帧 → 帧去重 → 超分 → 补帧 → 合并视频 → SDR→HDR → 音频超分 → 嵌入音频\n\n" +
        "【高级】页可开启的额外能力：\n" +
        "· 帧去重：超分/补帧前剔除与上一帧重复的画面，处理完按索引表回填，成品时长、帧率与音频不变；\n" +
        "· 转场优化（默认关闭）：PySceneDetect 检测镜头切换，转场处不插值，消除补帧鬼影；\n" +
        "· 音频超分：AudioSR 把音轨升到 48kHz 高带宽。";

    public async Task CleanTempAsync()
    {
        if (Vm.IsProcessing)
        {
            Vm.Logger.Warn("处理进行中，无法清理临时文件");
            return;
        }
        await ConfirmCleanTempAsync();
    }

    private async Task ConfirmCleanTempAsync()
    {
        if (Vm.IsProcessing)
        {
            Vm.Logger.Warn("处理进行中，无法清理临时文件");
            return;
        }
        if (!await Ui.ConfirmAsync("清理临时文件", "确定要删除临时目录中的帧和中间产物吗？删除后无法恢复。", "继续", "取消"))
            return;
        if (!await Ui.ConfirmAsync("再次确认", "再次确认：即将删除临时目录中的全部中间产物（帧、音频、视频缓存），此操作不可撤销。",
                "确认清理", "取消", defaultPrimary: false))
            return;

        var msg = await Vm.CleanTempInAsync(Vm.TempRoot);
        Vm.RefreshCacheBlock();
        ShowNotice(msg.Contains("无法删除") ? "清理完成，但有项目未能删除" : "临时文件已清理",
            msg, "打开临时目录", OpenTempFolder);
    }

    private static void OpenFolder(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{path}\"", UseShellExecute = true });
        }
        catch { }
    }

    public void OpenConfigFolder() => OpenFolder(AppPaths.WritableRoot);
    public void OpenTempFolder() => OpenFolder(Vm.TempRoot);

    // ===================== 文件 / 目录选择 =====================

    public async Task<bool> OpenVideoAsync() => await PickVideoAsync();

    public async Task ChooseTempFolderAsync() => await PickTempFolderAsync();

    public async Task ChooseOutputFolderAsync()
    {
        if (RemoteSession.IsActive)
        {
            var picked = await PickRemotePathAsync(folder: true, kind: "video", start: Vm.OutputRoot);
            if (!string.IsNullOrWhiteSpace(picked)) Vm.SetOutputRoot(picked);
            return;
        }
        var folder = await Ui.PickFolderAsync("选择输出目录");
        if (folder is not null) Vm.SetOutputRoot(folder);
    }

    public async Task ChooseReportFolderAsync()
    {
        var folder = await Ui.PickFolderAsync("选择报告目录");
        if (folder is not null) Vm.ReportDir = folder;
    }

    public async Task<bool> PickVideoAsync()
    {
        if (RemoteSession.IsActive)
        {
            var remote = await PickRemotePathAsync(folder: false, kind: "video", start: null);
            if (string.IsNullOrWhiteSpace(remote)) return false;
            await Vm.SetInputVideoAsync(remote);
            return true;
        }

        var file = await Ui.PickFileAsync("选择输入视频", "视频文件",
            new[] { "*.mp4", "*.mkv", "*.avi", "*.mov" });
        if (file is null) return false;
        await Vm.SetInputVideoAsync(file);
        return true;
    }

    /// <summary>选择临时目录：检测 cache.json，来源视频不符时弹三选一。</summary>
    public async Task PickTempFolderAsync()
    {
        if (RemoteSession.IsActive)
        {
            await PickRemoteTempFolderAsync();
            return;
        }

        while (true)
        {
            var folder = await Ui.PickFolderAsync("选择临时目录");
            if (folder is null) return;

            var (status, source) = Vm.CheckTempCache(folder);
            if (status is MainViewModel.TempCacheStatus.None or MainViewModel.TempCacheStatus.Match)
            {
                Vm.SetTempRoot(folder);
                return;
            }

            var dlg = new FAContentDialog
            {
                Title = "检测到旧缓存文件",
                Content = new TextBlock
                {
                    Text = $"该文件夹的缓存来源是：{source}，与当前输入视频不符。\n\n如何处理？",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "覆盖老缓存",
                SecondaryButtonText = "更换至其他文件夹",
                CloseButtonText = "取消本次实例",
                DefaultButton = FAContentDialogButton.Primary,
            };
            var r = await dlg.ShowAsync(this);
            if (r == FAContentDialogResult.Primary)
            {
                Vm.AcceptTempRoot(folder);
                return;
            }
            if (r == FAContentDialogResult.Secondary) continue;
            return;
        }
    }

    private async Task PickRemoteTempFolderAsync()
    {
        while (true)
        {
            var picked = await PickRemotePathAsync(folder: true, kind: "video", start: Vm.TempRoot);
            if (string.IsNullOrWhiteSpace(picked)) return;

            var (status, source) = await RemoteSession.Current!.SetTempRootAsync(picked);
            if (status is not "mismatch") return;

            var dlg = new FAContentDialog
            {
                Title = "检测到旧缓存文件",
                Content = new TextBlock
                {
                    Text = $"远端电脑的临时目录（{picked}）缓存来源是：{source}，与当前输入视频不符。\n\n如何处理？",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "覆盖老缓存",
                SecondaryButtonText = "更换至其他文件夹",
                CloseButtonText = "取消本次实例",
                DefaultButton = FAContentDialogButton.Primary,
            };
            var r = await dlg.ShowAsync(this);
            if (r == FAContentDialogResult.Primary)
            {
                try { await RemoteSession.Current!.CleanTempAsync(); }
                catch (Exception ex) { ShowNotice("清理远端临时目录失败", ex.Message); }
                return;
            }
            if (r == FAContentDialogResult.Secondary) continue;
            return;
        }
    }

    /// <summary>远端目录浏览：盘符 → 目录逐级下钻（迁移版沿用原协议）。</summary>
    public async Task<string?> PickRemotePathAsync(bool folder, string kind, string? start)
    {
        var session = RemoteSession.Current;
        if (session is null || !session.IsConnected) return null;

        string? current = string.IsNullOrWhiteSpace(start) ? null : start;

        while (true)
        {
            JsonElement res;
            try
            {
                res = await session.ListDirAsync(current, kind);
            }
            catch (Exception ex)
            {
                ShowNotice("读取远端目录失败", ex.Message);
                return null;
            }

            if (current is not null && res.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
            {
                current = null;
                continue;
            }

            if (!res.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
            {
                ShowNotice("远端目录不可用", "对方返回的列表无法解析");
                return null;
            }

            var entries = entriesEl.EnumerateArray().ToList();
            var items = new List<string>();
            if (current is not null) items.Add("↩ 返回上级");
            foreach (var it in entries)
            {
                var isDir = RemoteControlClient.GetBool(it, "isDir");
                var name = RemoteControlClient.GetStr(it, "name");
                if (name.Length == 0) continue;
                if (!isDir && folder) continue;
                items.Add(isDir ? $"📁 {name}" : $"🎬 {name}");
            }

            var list = new ListBox { ItemsSource = items, MaxHeight = 380, MinHeight = 240, SelectedIndex = -1 };
            var dlg = new FAContentDialog
            {
                Title = folder ? "选择远端电脑上的输出目录" : "选择远端电脑上的视频文件",
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = current ?? "此电脑（选择盘符）",
                            FontSize = 12,
                            Opacity = 0.75,
                            TextWrapping = TextWrapping.Wrap,
                        },
                        list,
                    },
                },
                PrimaryButtonText = folder && current is not null ? "选择此目录" : "打开",
                CloseButtonText = "取消",
                DefaultButton = FAContentDialogButton.Close,
            };

            var result = await dlg.ShowAsync(this);
            if (result != FAContentDialogResult.Primary)
                return folder && current is not null ? current : null;

            var sel = list.SelectedIndex;
            if (folder && current is not null && sel < 0) return current;
            if (sel < 0) continue;

            if (current is not null && sel == 0)
            {
                current = Path.GetDirectoryName(current.TrimEnd('\\', '/'));
                if (string.IsNullOrWhiteSpace(current)) current = null;
                continue;
            }

            var offset = current is not null ? sel - 1 : sel;
            if (offset < 0 || offset >= entries.Count) continue;
            var picked = entries[offset];
            var pickedName = RemoteControlClient.GetStr(picked, "name");
            var pickedIsDir = RemoteControlClient.GetBool(picked, "isDir");

            if (pickedIsDir)
            {
                current = current is null ? pickedName : Path.Combine(current, pickedName);
                continue;
            }

            if (folder) continue;
            return current is null ? pickedName : Path.Combine(current, pickedName);
        }
    }

    // ===================== 远程控制（服务端） =====================

    private const string SecurityNoticeText =
        "已设置好链接安全密钥。以下是你的数据在传输过程中的保护方式：\n\n" +
        "· 全链路加密：手机端 / 另一台电脑与本机之间的所有通信（指令、进度、日志、图片预览、成品文件）都走 TLS 加密通道。\n" +
        "· 密钥验证：连接时必须先通过安全密钥验证；密钥只保存在本机，不上传任何服务器。\n" +
        "· 防冒充：每台电脑的加密证书会在客户端第一次连接时被记住（指纹固定），之后指纹变化会直接拒绝连接。\n" +
        "· 本地留存：处理日志与失败报告只保存在本机，不会自动外发。";

    public async Task StartRemoteControlAsync()
    {
        if (RemoteControlServer.IsActive || RemoteSession.IsActive)
        {
            RemoteOverlay.IsVisible = true;
            return;
        }

        if (!Vm.HasRemoteKey)
        {
            var key = await ShowRemoteKeyDialogAsync(
                "创建链接安全密钥",
                "首次启动远程控制需要创建安全密钥。手机或另一台 Easy4K 连接时必须输入该密钥。\n密钥只保存在本机；忘记后无法找回，只能重装 Easy4K 或清除配置文件。",
                askOld: false);
            if (string.IsNullOrEmpty(key)) return;
            await Vm.SetRemoteKeyAsync(key);
            await ShowInfoDialogAsync("您的数据安全是我们的第一要务", SecurityNoticeText);
        }

        var server = new RemoteControlServer(Vm, Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        server.StatusChanged += () => Dispatcher.UIThread.Post(UpdateRemoteOverlay);
        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            await server.StopAsync();
            await ShowInfoDialogAsync("远程控制启动失败",
                $"无法监听 {RemoteControlServer.Port} 端口：{ex.Message}\n\n请确认该端口未被其他程序占用，然后重试。");
            return;
        }

        _remote = server;
        UpdateRemoteOverlay();
        RemoteOverlay.IsVisible = true;
        Vm.Logger.Info($"远程控制已启动，正在监听 {RemoteControlServer.GetLocalIPv4()}:{RemoteControlServer.Port}");
    }

    private void UpdateRemoteOverlay()
    {
        var s = _remote;
        if (s is null) return;

        var ips = RemoteControlServer.GetLocalIPv4Candidates();
        RemoteAddress.Text = $"{(ips.Count > 0 ? ips[0] : "127.0.0.1")}:{RemoteControlServer.Port}";
        RemotePort.Text = "连接方式: 使用本IP连接";
        _ = RefreshRemoteKeyTextAsync();

        if (s.HasClient)
        {
            RemoteTitle.Text = string.IsNullOrEmpty(s.ClientName) ? "客户端已连接" : $"客户端已连接：{s.ClientName}";
            RemoteHint.Text = "远程控制进行中：手机端可操作输入/输出视频、输出目录与全部超分补帧功能。";
        }
        else
        {
            RemoteTitle.Text = "正在等待客户端设备链接";
            RemoteHint.Text = "请在同一局域网内，用 Easy4K 手机客户端连接以下地址";
        }
    }

    private async Task RefreshRemoteKeyTextAsync()
    {
        var key = await Vm.GetRemoteKeyAsync();
        if (string.IsNullOrEmpty(key))
        {
            RemoteKeyText.Text = "";
            RemoteKeyText.IsVisible = false;
            return;
        }
        RemoteKeyText.Text = $"本机安全密钥：{key}";
        RemoteKeyText.IsVisible = true;
    }

    public async Task ChangeRemoteKeyAsync()
    {
        var key = await ShowRemoteKeyDialogAsync(
            "修改安全密钥",
            "修改前需要验证当前安全密钥。\n如果已经忘记原密钥，无法找回，只能重装 Easy4K 或清除配置文件。",
            askOld: true);
        if (string.IsNullOrEmpty(key)) return;
        await Vm.SetRemoteKeyAsync(key);
        await ShowInfoDialogAsync("您的数据安全是我们的第一要务", SecurityNoticeText);
        await RefreshRemoteKeyTextAsync();
    }

    /// <summary>遥控另一台 Easy4K 时，对方要求安全密钥 → 弹出输入框。</summary>
    public async Task<string?> PromptRemoteKeyInputAsync()
    {
        var box = new TextBox { PlaceholderText = "对方 Easy4K 的安全密钥", PasswordChar = '●', FontFamily = AppFont };
        var dlg = new FAContentDialog
        {
            Title = "输入安全密钥",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "对方已启用远程控制安全密钥，请输入后连接。", TextWrapping = TextWrapping.Wrap },
                    box,
                },
            },
            PrimaryButtonText = "连接",
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Primary,
        };
        return await dlg.ShowAsync(this) == FAContentDialogResult.Primary ? box.Text : null;
    }

    private async Task<string?> ShowRemoteKeyDialogAsync(string title, string message, bool askOld)
    {
        var oldBox = new TextBox { PlaceholderText = "原安全密钥", PasswordChar = '●' };
        var newBox = new TextBox { PlaceholderText = $"新安全密钥（至少 {RemoteKeyStore.MinLength} 位）", PasswordChar = '●' };
        var confirmBox = new TextBox { PlaceholderText = "再次输入新密钥", PasswordChar = '●' };

        while (true)
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
            if (askOld) panel.Children.Add(oldBox);
            panel.Children.Add(newBox);
            panel.Children.Add(confirmBox);

            var dlg = new FAContentDialog
            {
                Title = title,
                Content = panel,
                PrimaryButtonText = "确定",
                CloseButtonText = "取消",
                DefaultButton = FAContentDialogButton.Primary,
            };
            if (await dlg.ShowAsync(this) != FAContentDialogResult.Primary) return null;

            if (askOld && !await Vm.VerifyRemoteKeyAsync(oldBox.Text ?? ""))
            {
                await Ui.AlertAsync("原安全密钥不正确", "请重新输入当前安全密钥。");
                continue;
            }
            if ((newBox.Text ?? "").Length < RemoteKeyStore.MinLength)
            {
                await Ui.AlertAsync("安全密钥太短", $"新密钥至少 {RemoteKeyStore.MinLength} 位。");
                continue;
            }
            if (newBox.Text != confirmBox.Text)
            {
                await Ui.AlertAsync("两次输入不一致", "两次输入的新密钥不一致，请重新输入。");
                continue;
            }
            return newBox.Text;
        }
    }

    private async void OnStopRemoteControl(object? sender, RoutedEventArgs e) => await ShutdownRemoteAsync();

    private async Task ShutdownRemoteAsync()
    {
        if (_remote is not null)
        {
            try { await _remote.StopAsync(); } catch { }
            _remote = null;
        }
        RemoteOverlay.IsVisible = false;
        Vm.Logger.Info("远程控制已结束");
    }

    private async void OnRemoteBannerDisconnect(object? sender, RoutedEventArgs e)
    {
        if (RemoteSession.Current is not null)
        {
            try { await RemoteSession.Current.DisconnectAsync(); } catch { }
        }
        HideRemoteConnectedBanner();
    }

    public void ShowRemoteConnectedBanner(string address)
    {
        RemoteBannerText.Text = $"已连接至 {address}";
        RemoteBanner.IsVisible = true;
    }

    public void HideRemoteConnectedBanner() => RemoteBanner.IsVisible = false;

    // ===================== 欢迎层 / 引导 =====================

    private void ShowWelcome()
    {
        _welcomeActive = true;
        WelcomeLogo.Source = Ui.LoadAssetBitmap(Ui.ThemeArtName("AboutLogo"), 480);
        WelcomeOverlay.IsVisible = true;
    }

    private void FinishWelcome()
    {
        _welcomeActive = false;
        WelcomeOverlay.IsVisible = false;
    }

    public void ReplayWelcome() => ShowWelcome();

    public void ReplayTour()
    {
        FinishWelcome();
        _ = RunTourAsync();
    }

    private void OnWelcomeSkip(object? sender, RoutedEventArgs e)
    {
        FinishWelcome();
        ShowNotice("已跳过新手教程", "随时可以在「设置 → OOBE」重新启动新手引导。");
    }

    private void OnWelcomeTour(object? sender, RoutedEventArgs e)
    {
        FinishWelcome();
        _ = RunTourAsync();
    }

    /// <summary>迁移版新手引导：不依赖 WinUI 的挖洞覆盖层，按步骤切页 + 通知条讲解。</summary>
    private async Task RunTourAsync()
    {
        var steps = new (string Tag, string Title, string Body)[]
        {
            ("ez", "第一步：告诉 Easy4K 要处理哪支视频", "点「浏览」挑一个视频（mp4 / mkv / avi / mov）。选好后会自动读出分辨率、帧率、时长等信息。"),
            ("ez", "第二步：决定这一遍要做哪些处理", "勾选超分 / 补帧 / 合并 / SDR→HDR；勾得越多越慢，按需选择即可。"),
            ("ez", "第三步：选超分算法和模型", "第一项选算法，第二项选该算法下的模型；显存不足时换轻一点的模型或到高级页降低画质。"),
            ("ez", "第四步：选补帧模型和倍率", "补帧让画面更顺滑；实拍建议 2 倍，动画可以更高。"),
            ("ez", "第五步：开始处理", "点「开始处理」后顶部出现细进度条，「进行中」页显示阶段、百分比与日志。"),
            ("adv", "高级：画面去重", "用 AI 判断相邻帧是否相同，重复帧跳过超分/补帧，处理完按索引回填，成片时长与音频不变。"),
            ("adv", "高级：音频超分 / 涡轮模式", "AudioSR 把音轨升到 48kHz；涡轮模式把视频切段并行处理，需要固态临时目录。"),
            ("settings", "设置：用手机遥控这台电脑", "启动远程控制后，手机端填本机地址与安全密钥即可选片、看进度、下载成品。"),
        };

        foreach (var (tag, title, body) in steps)
        {
            NavigatePage(tag);
            ShowNotice(title, body);
            await Task.Delay(4200);
            HideNotice();
        }

        NavigatePage("ez");
        ShowNotice("新手引导已完成", "随时可以在「设置 → OOBE」重新播放。");
    }

    // ===================== 完成 / 关闭 =====================

    private async Task ShowCompletionDialogAsync(ProcessingResult r)
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = "✔ 当前任务已完成!", FontSize = 18, FontWeight = FontWeight.Bold });
        panel.Children.Add(new TextBlock { Text = $"文件产出在：{r.OutputPath}", TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        panel.Children.Add(new TextBlock { Text = $"进行步骤：{r.StepsText}", TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        panel.Children.Add(new TextBlock { Text = $"总耗时：{FormatElapsed(r.Elapsed)}", FontSize = 13 });
        panel.Children.Add(new TextBlock { Text = "是否清理冗余文件?", FontWeight = FontWeight.SemiBold, FontSize = 13 });

        var dlg = new FAContentDialog
        {
            Title = "完成",
            Content = panel,
            PrimaryButtonText = "是",
            SecondaryButtonText = "否",
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Primary,
        };
        var result = await dlg.ShowAsync(this);
        if (result == FAContentDialogResult.Primary)
            await Vm.CleanTempInAsync(Vm.TempRoot);
    }

    private static string FormatElapsed(TimeSpan t)
        => t.TotalHours >= 1 ? $"{(int)t.TotalHours}小时{t.Minutes}分{t.Seconds}秒"
            : t.TotalMinutes >= 1 ? $"{t.Minutes}分{t.Seconds}秒"
            : $"{t.Seconds}秒";

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        if (!Vm.IsProcessing && !Vm.SfRunning) return;

        e.Cancel = true;
        var ok = await Ui.ConfirmAsync("正在处理中", "当前任务还没结束，关闭窗口会强制停止处理。确定要退出吗？",
            "停止并退出", "继续处理", defaultPrimary: false);
        if (!ok) return;

        try { Vm.Stop(); } catch { }
        _allowClose = true;
        Close();
    }

    // ===================== 主题 =====================

    /// <summary>界面整体缩放（主程序用 Viewbox 实现；迁移版保留接口并写入配置，布局按系统 DPI 缩放）。</summary>
    public void ApplyUiZoom(double zoom)
    {
        // Avalonia 已按系统 DPI 渲染；这里只保留与主程序一致的公开 API，避免业务层调用点缺失。
    }

    public void ApplyThemeFromSettings(string theme)
    {
        var isDark = false;
        switch (theme)
        {
            case "light":
                RequestedThemeVariant = ThemeVariant.Light;
                break;
            case "dark":
                RequestedThemeVariant = ThemeVariant.Dark;
                isDark = true;
                break;
            case "acrylic":
                RequestedThemeVariant = ThemeVariant.Dark;
                isDark = true;
                ApplyBackdropImage(null);
                BackdropOverlay.IsVisible = true;
                break;
            case "image":
                RequestedThemeVariant = ThemeVariant.Dark;
                isDark = true;
                ApplyBackdropImage(Vm.BackgroundImage);
                BackdropOverlay.IsVisible = true;
                UpdateBackdropOpacity();
                break;
            default:
                RequestedThemeVariant = ThemeVariant.Default;
                isDark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
                BackdropImage.IsVisible = false;
                BackdropOverlay.IsVisible = false;
                break;
        }

        if (theme is not ("image" or "acrylic"))
        {
            BackdropImage.IsVisible = false;
            BackdropOverlay.IsVisible = false;
        }

        WelcomeLogo.Source = Ui.LoadAssetBitmap(isDark ? "AboutLogo_white.png" : "AboutLogo_black.png", 480);
    }

    private void ApplyBackdropImage(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                BackdropImage.Source = null;
                BackdropImage.IsVisible = false;
                return;
            }
            BackdropImage.Source = new Bitmap(path);
            BackdropImage.IsVisible = true;
        }
        catch
        {
            BackdropImage.Source = null;
            BackdropImage.IsVisible = false;
        }
    }

    public void UpdateBackdropOpacity()
    {
        var percent = Math.Clamp(Vm.BackdropAcrylicPercent, 0, 100);
        BackdropOverlay.Opacity = 0.15 + percent / 100.0 * 0.75;
    }
}

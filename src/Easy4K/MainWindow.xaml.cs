using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Threading.Tasks;
using Easy4K.Models;
using Easy4K.LuminolEngine;
using Easy4K.LuminolEngine.RemoteControl;
using Easy4K.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Windowing;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Easy4K;

/// <summary>应用窗口：自定义标题栏 + 全局菜单栏 + 主页/进行中导航 + 纯进度条。</summary>
public sealed partial class MainWindow : Window
{
    private MainViewModel Vm => App.Services;
    private bool _allowClose;
    /// <summary>老缓存弹窗是否已打开（防止重复触发时叠弹多个）</summary>
    private bool _cacheDialogOpen;
    /// <summary>临时目录旧文件提示弹窗连续弹出次数（用户一直点取消/不处理时逐次累加，超过 5 次转"你怎么不听"警告）</summary>
    private int _cacheWarnCount;
    /// <summary>亚克力主题材质（作为独立主题选项，与普通主题互斥）</summary>
    private DesktopAcrylicBackdrop? _acrylic;
    /// <summary>遥测同意弹窗是否已触发（Loaded 可能多次触发，避免重复弹窗）</summary>
    private bool _telemetryAsked;
    /// <summary>远程控制服务端实例（仅远程模式期间非空）</summary>
    private RemoteControlServer? _remote;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // 标题栏走 48 高的 Tall 模式：系统的最小化/最大化/关闭按钮跟着变高，
        // 与自定义标题栏同高，否则按钮会偏上、悬停高亮与标题栏错位。
        try
        {
            AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }
        catch { /* 旧版 Windows 不支持，保持默认高度 */ }

        // 自绘标题栏高度对齐系统实际值（Win10 不支持 Tall，只有 32），徽标尺寸随之调整
        SyncTitleBarMetrics();

        AppWindow.SetIcon("Assets/AppIcon.ico");

        // 标题追加版本号（版本号来自 config 文件 appsettings.json 的 Version）
        var title = $"Easy4K v{Vm.Version}";
#if DEBUG
        title += " (Developer)";
#endif
        Title = title;
        TitleTextBlock.Text = title;

        App.DeveloperOrTestModeChanged += InitDebugOverlay;
        Closed += (_, _) =>
        {
            App.DeveloperOrTestModeChanged -= InitDebugOverlay;
            CompositionTarget.Rendering -= OnDebugRendering;
        };
        InitDebugOverlay();
        InitWelcome();
#if DEBUG
        IntroNavItem.Visibility = Visibility.Visible;   // 「开场」页只在开发版出现
        GuideNavItem.Visibility = Visibility.Visible;   // 「引导」页只在开发版出现
        TourNavItem.Visibility = Visibility.Visible;    // 「使用引导」只在开发版出现（发布版隐藏）
#endif

        // 界面整体缩放（设置 → 外观）：仅窗口最大化时生效；尺寸/最大化状态/DPI 变化时重新定尺
        ApplyUiZoom(Vm.UiZoom);
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidSizeChange || e.DidPresenterChange) UpdateZoomLayout();
        };
        RootLayout.Loaded += (_, _) => UpdateZoomLayout();
        Activated += (_, _) => UpdateZoomLayout();

        // 窗口按 16:9 比例设置初始尺寸（1280x720，按 DPI 缩放），并在当前显示器正中间显示
        var hwnd = WindowNative.GetWindowHandle(this);
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        var scale = dpi / 96.0;
        var winW = (int)(1280 * scale);
        var winH = (int)(720 * scale);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var work = area.WorkArea;   // 工作区（已排除任务栏），按它居中才不会压到任务栏
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            work.X + (work.Width - winW) / 2,
            work.Y + (work.Height - winH) / 2,
            winW, winH));

        // 处理中关闭窗口 → 警告并确认，确认后强杀工具进程
        AppWindow.Closing += OnAppWindowClosing;

        RootFrame.Navigate(typeof(MainPage));

        // 处理开始 → 显示导航按钮 + 自动切到"进行中"页
        Vm.ProcessingStarted += () =>
        {
            RemoteControlServer.Current?.PushStarted();
            DispatcherQueue.TryEnqueue(() =>
            {
                ProgressNavItem.Visibility = Visibility.Visible;
                NavigateToProgress();
            });
        };

        // 处理结束 → 弹完成窗体（窗口级 XamlRoot，页面切换/卸载不影响）+ 隐藏导航按钮 + 切回主页
        Vm.ProcessingCompleted += r =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                ProgressNavItem.Visibility = Visibility.Collapsed;
                NavigateToHome();
                // 远程控制模式下不弹本机窗体（结果由服务端推给手机端）
                if ((RemoteControlServer.IsActive || RemoteSession.IsActive)) return;
                // 正式处理完成 → 自动生成 HTML 报告（选项/命令/测试帧/中间帧抽帧），随后弹完成窗体
                Vm.TryGenerateReport(r.OutputPath, r.StepsText, r.Elapsed);
                _ = ShowCompletionDialogAsync(r);
            });
        };

        // 单文件超分结束：成功回主页并收起导航；失败留在「进行中」页，方便直接看报错日志
        Vm.SingleFileFinished += ok =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!ok) return;
                ProgressNavItem.Visibility = Visibility.Collapsed;
                NavigateToHome();
            });
        };

        // 纯进度条实时更新（进行页隐藏，主页可见）
        // 只接受有总帧数的进度事件；拆帧/超分预览轮询事件(Total=0)只用于刷新预览图，
        // 若也写入进度条，会被每 200ms 一次的轮询事件归零导致进度条抽搐
        Vm.ProgressChanged += p =>
        {
            RemoteControlServer.Current?.PushProgress(p);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (p.Total > 0) ThinProgressBar.Value = p.Percent;
            });
        };

        // 自动测试结束 → 回主页并展示结果
        Vm.AutoTestFinished += ok => DispatcherQueue.TryEnqueue(() =>
        {
            ProgressNavItem.Visibility = Visibility.Collapsed;
            ThinProgressBar.Visibility = Visibility.Collapsed;
            NavigateToHome();
            Vm.ProgressDetail = ok ? "自动测试全部通过，总结见日志" : "自动测试结束（有失败项），详见日志/总结文件";
            Vm.Logger.Info(ok ? "自动测试全部通过" : "自动测试结束（存在失败项），请查看 Res\\autotest_summary.txt 与失败保留目录");
        });

        // 遥控远端：进入处理 → 切「进行中」；会话结束（对端关闭/网络中断）→ 收起横幅回主页。
        // 不走 IsProcessing 属性通知：重连或残留状态下该值可能本来就是 true，不会触发变更。
        RemoteSession.EnteredProcessing += () => DispatcherQueue.TryEnqueue(() =>
        {
            ThinProgressBar.IsIndeterminate = false;
            ThinProgressBar.Visibility = Visibility.Visible;
            NavigateToProgress();
        });
        RemoteSession.SessionEnded += reason => DispatcherQueue.TryEnqueue(() =>
        {
            HideRemoteConnectedBanner();
            ProgressNavItem.Visibility = Visibility.Collapsed;
            ThinProgressBar.Visibility = Visibility.Collapsed;
            NavigateToHome();
            ShowNotice("远端连接已断开", reason);
        });

        // 清理临时文件：主页进度条显示清理进度（不定进度转圈，避免 0→100→0 跳变抽搐；不切换进行中页）
        Vm.PropertyChanged += (s, e) => DispatcherQueue.TryEnqueue(() =>
        {
            if (e.PropertyName == nameof(Vm.IsCleaning))
            {
                ThinProgressBar.IsIndeterminate = Vm.IsCleaning; // 清理用不定进度
                ThinProgressBar.Visibility = (Vm.IsCleaning || Vm.IsProcessing) ? Visibility.Visible : Visibility.Collapsed;
                if (!Vm.IsCleaning && !Vm.IsProcessing)
                    ThinProgressBar.IsIndeterminate = false; // 恢复定值进度供处理使用
            }
            else if (e.PropertyName == nameof(Vm.BackgroundImage) && Vm.SavedTheme == "image")
            {
                ApplyBackdropImage(); // 图片背景主题下换图立即生效
            }
            else if (e.PropertyName == nameof(Vm.BackdropAcrylicPercent) && Vm.SavedTheme == "image")
            {
                ApplyBackdropOpacity(); // 拖动浓度条立即生效
            }
            // 遥控远端时本机没有 ProcessingStarted 事件，靠远端推来的 IsProcessing 打开/收起「进行中」页
            else if (e.PropertyName == nameof(Vm.IsProcessing) && RemoteSession.IsActive)
            {
                if (Vm.IsProcessing)
                {
                    ThinProgressBar.IsIndeterminate = false;
                    ThinProgressBar.Visibility = Visibility.Visible;
                    NavigateToProgress();
                }
                else
                {
                    // 远端失败时留在「进行中」页，方便直接看报错日志与已下载的报错文件
                    if (Vm.Stage == Easy4K.Models.ProcessStage.Failed) return;
                    ThinProgressBar.Visibility = Visibility.Collapsed;
                    ProgressNavItem.Visibility = Visibility.Collapsed;
                    NavigateToHome();
                }
            }
            // 远端进度不走本机 ProgressChanged，主页细进度条单独跟着 Vm.ProgressPercent 走
            else if (e.PropertyName == nameof(Vm.ProgressPercent) && RemoteSession.IsActive)
            {
                if (Vm.IsProcessing) ThinProgressBar.Value = Vm.ProgressPercent;
            }
        });

        // 临时目录有旧文件（缓存来自其他视频/残留帧）→ 弹窗引导（重新选择临时目录 / 清理缓存 / 取消）
        // 启动按钮不再因缓存不符置灰：用户每次点"开始处理"都会再次弹窗，直到清理或更换目录；
        // 愤怒计数仅在"点开始处理"触发时累计，按下第 5 次仍不处理时改为"你怎么不听"的警告文案；
        // 选视频等其它途径触发的一律保持普通弹窗，不累计。
        Vm.TempCacheMismatchDetected += fromStart => DispatcherQueue.TryEnqueue(async () =>
        {
            // 远程控制模式：无人值守，直接放行（服务端启动前已自动清理缓存）
            if ((RemoteControlServer.IsActive || RemoteSession.IsActive)) { Vm.DialogResult(true); return; }
            if (_cacheDialogOpen) return;
            _cacheDialogOpen = true;
            if (fromStart) _cacheWarnCount++; // 仅点开始处理累计愤怒计数
            try
            {
                var angry = fromStart && _cacheWarnCount >= 5; // 点开始处理第 5 次起上警告
                var dlg = new ContentDialog
                {
                    Title = angry ? "你为什么不听呢" : "临时目录有旧文件",
                    Content = angry
                        ? "欸朋友，我跟你说话你怎么不听呢？都说了临时目录有旧文件会导致处理中断，你为什么不听呢？\n\n" +
                          "请重新选择临时目录，或先清理缓存！"
                        : "当前临时目录中的缓存来自其他视频，直接处理会被旧缓存误导导致中断。\n\n请重新选择临时目录，或先清理缓存。",
                    PrimaryButtonText = "重新选择临时目录",
                    SecondaryButtonText = "清理缓存",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = RootFrame.XamlRoot
                };
                var r = await dlg.ShowLocalizedAsync();
                if (r == ContentDialogResult.Primary)
                {
                    await PickTempFolderAsync();
                }
                else if (r == ContentDialogResult.Secondary)
                {
                    // 清理缓存（双重警告确认后执行，含 cache.json 一并删除）
                    await ConfirmCleanTempAsync();
                }
                // 重新评估：已清理/已更换到匹配或无缓存目录 → 放行并重置警告计数；
                // 仍不匹配（含用户点取消/更换时取消选择器）→ 计数继续累加，下次点击启动再弹
                Vm.RefreshCacheBlock();
                var resolved = !Vm.CacheBlocked;
                if (resolved) _cacheWarnCount = 0;
                Vm.DialogResult(resolved); // 唤醒启动确认流程：true 继续（可能弹 CPU 警告），false 阻断启动
            }
            finally
            {
                _cacheDialogOpen = false;
            }
        });

        // 选择视频时检测到动态帧率（VFR）→ 与启动时同一个居中大弹窗，提醒改用 PR / 剪映转静态帧率
        Vm.VariableFrameRateNoticed += () => DispatcherQueue.TryEnqueue(async () =>
        {
            if ((RemoteControlServer.IsActive || RemoteSession.IsActive)) return;

            // 先等临时目录提示关掉：WinUI 同一时刻只能显示一个 ContentDialog，否则直接抛异常
            for (var i = 0; i < 1200 && _cacheDialogOpen; i++) await Task.Delay(100);

            var dlg = new ContentDialog
            {
                Title = "检测到动态帧率",
                Content = "当前视频是动态帧率（VFR）。选择此视频后，启动流水线前会先自动把它转换为静态帧率（CFR），"
                          + "以保证拆帧、补帧与音画同步稳定；转换会多花一些时间。\n\n"
                          + "也可以先用 Adobe Premiere Pro 或剪映导出为静态帧率后再导入。",
                PrimaryButtonText = "更换当前视频",
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootFrame.XamlRoot
            };
            try
            {
                if (await dlg.ShowLocalizedAsync() == ContentDialogResult.Primary &&
                    !await PickVideoAsync())
                {
                    // 点了「更换当前视频」但没选新文件：不再沿用这个动态帧率视频
                    Vm.ClearInputVideo();
                    Vm.Logger.Info("已取消更换视频，当前输入已清空（动态帧率视频不再继续使用）");
                }
            }
            catch
            {
                // 极端情况下仍有其它弹窗占用：退化为底部通知条，至少不丢失提示
                ShowNotice("检测到动态帧率",
                    "当前视频是动态帧率（VFR），建议先用 PR / 剪映导出为静态帧率（CFR）后再处理。");
            }
        });

        // 启动时检测到动态帧率（VFR）→ 最先提示改用 PR / 剪映转静态帧率，用户可坚持继续
        Vm.VariableFrameRateDetected += () => DispatcherQueue.TryEnqueue(async () =>
        {
            // 远程控制模式：无人值守，直接放行
            if ((RemoteControlServer.IsActive || RemoteSession.IsActive)) { Vm.DialogResult(true); return; }
            var dlg = new ContentDialog
            {
                Title = "检测到动态帧率",
                Content = "当前视频是动态帧率（VFR）。启动流水线前会先自动转换为静态帧率（CFR），"
                          + "转换会多花一些时间，请耐心等待。\n\n是否继续处理？",
                PrimaryButtonText = "更换当前视频",
                SecondaryButtonText = "继续处理",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootFrame.XamlRoot
            };
            var r = await dlg.ShowLocalizedAsync();
            if (r == ContentDialogResult.Primary)
            {
                Vm.DialogResult(false);      // 先阻断本次启动
                if (!await PickVideoAsync())
                {
                    // 没选到新视频：清空输入，避免"点了更换却仍用原视频"
                    Vm.ClearInputVideo();
                    Vm.Logger.Info("已取消更换视频，本次启动已取消，当前输入已清空");
                }
                return;
            }
            Vm.DialogResult(r == ContentDialogResult.Secondary);
        });

        // 启动前 CPU 最终警告（ConfirmStartAsync 在临时目录冲突通过后触发）
        Vm.CpuFinalWarningRequired += () => DispatcherQueue.TryEnqueue(async () =>
        {
            if ((RemoteControlServer.IsActive || RemoteSession.IsActive)) { Vm.DialogResult(true); return; }
            var dlg = new ContentDialog
            {
                Title = "不建议开启 CPU 处理",
                Content = "当前已开启 CPU 处理模式，所有模型将使用 CPU 推理，处理速度会大幅下降（可能比 GPU 慢 10 倍以上）。\n\n确定要以 CPU 模式启动处理吗？",
                PrimaryButtonText = "继续处理",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootFrame.XamlRoot
            };
            Vm.DialogResult(await dlg.ShowLocalizedAsync() == ContentDialogResult.Primary);
        });

        // 涡轮模式因临时目录在机械盘未生效 → 明确弹窗告知（不静默关闭），并提供直接切换临时目录的入口
        Vm.TurboDisabledRequired += reason => DispatcherQueue.TryEnqueue(async () =>
        {
            if ((RemoteControlServer.IsActive || RemoteSession.IsActive)) return;
            var dlg = new ContentDialog
            {
                Title = "涡轮模式未生效",
                Content = new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Text = reason }
                },
                PrimaryButtonText = "切换硬盘",
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootFrame.XamlRoot
            };
            if (await dlg.ShowLocalizedAsync() == ContentDialogResult.Primary)
                await ChooseTempFolderAsync();
        });

        // 开始处理被前置校验拦截（如目录不可写）→ 弹窗告知原因，避免主页看不到日志而表现为"点了没反应"
        Vm.StartFailed += msg => DispatcherQueue.TryEnqueue(async () =>
        {
            if ((RemoteControlServer.IsActive || RemoteSession.IsActive)) return;
            var dlg = new ContentDialog
            {
                Title = DialogTitle("无法开始处理"),
                Content = msg,
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootFrame.XamlRoot
            };
            await dlg.ShowLocalizedAsync();
        });

        // 启动时恢复上次保存的主题（light/dark/system/acrylic/image）
        switch (Vm.SavedTheme)
        {
            case "light": SetTheme(ElementTheme.Light); break;
            case "dark": SetTheme(ElementTheme.Dark); break;
            case "acrylic": SetAcrylicTheme(); break;
            case "image": SetImageBackdropTheme(); break;
            // 跟随系统（含首次启动的默认值）：底色层用 ThemeResource 自动跟随系统深浅色，
            // 这里只保证它可见，系统在浅色/深色之间切换时无需重启就会跟着变。
            default:
                ApplyRequestedTheme(ElementTheme.Default);
                ShowThemeBackdrop(true);
                SetGlassCards(true); // 跟随系统也算玻璃主题，卡片透出背景
                break;
        }

        // 系统标题栏按钮（— □ ✕）颜色跟着实际主题走：浅色黑字、深色白字。
        // ActualThemeChanged 能同时覆盖手动切主题与系统深浅色变化两条路径。
        RootLayout.ActualThemeChanged += (_, _) =>
        {
            UpdateTitleBarColors();
            RefreshCardGlass(); // 玻璃主题下跟随系统深浅色换对应的半透明底色
            // 说明文字的透明度被折进了 Foreground（本地实色），主题切换要重新折算，否则浅色主题下仍是浅色字
            Loc.RefoldOpacities();
        };
        // 布局完成后、以及跨显示器 DPI 变化后，重新对齐标题栏高度/徽标尺寸
        void SyncTitleBar()
        {
            UpdateTitleBarColors();
            SyncTitleBarMetrics();
        }
        if (RootLayout.IsLoaded) SyncTitleBar();
        else RootLayout.Loaded += (_, _) => SyncTitleBar();
        // 跨显示器（DPI 变化）时系统标题栏高度可能变，跟着重新对齐
        RootLayout.Loaded += (_, _) =>
        {
            try { RootLayout.XamlRoot.Changed += (_, _) => SyncTitleBar(); } catch { }
            RefreshCardGlass(); // 首屏构造期还没有可视树，加载完成后补一次
        };

        // 导航：默认选中第 1 项（主页）；随窗口宽度在顶栏/左侧最小化之间自适应
        if (RootNav.MenuItems.Count > 0) RootNav.SelectedItem = RootNav.MenuItems[0];
        RootNav.SizeChanged += (_, e) => UpdatePaneDisplayMode(e.NewSize.Width);
        UpdatePaneDisplayMode(RootNav.ActualWidth);

        // 多语言：界面加载完/切页/切语言时重新本地化（语言在设置页切换）
        // 注意：Frame.Navigated 触发时新页面的可视树往往还没构建，直接遍历会什么都扫不到
        //（表现为"切到另一个页面就变回中文"），所以再挂一次该页面的 Loaded。
        Loc.LanguageChanged += () => DispatcherQueue.TryEnqueue(ApplyLocalization);
        RootFrame.Navigated += (_, e) =>
        {
            if (e.Content is FrameworkElement page) HookPageLocalization(page);
            DispatcherQueue.TryEnqueue(ApplyLocalization);
            DispatcherQueue.TryEnqueue(RefreshCardGlass); // 新页面的卡片也要按当前主题换成玻璃/不透明
            if (App.IsDeveloperOrTestMode) DispatcherQueue.TryEnqueue(MarkUiUpdated);
        };
        // 首页在构造函数前段就 Navigate 完了，那时还没订阅 Navigated，不补这一次的话
        // 首屏的字重/小字修正要等切一次页面才生效（表现为"刚开启有锯齿，切页就好了"）。
        if (RootFrame.Content is FrameworkElement startupPage) HookPageLocalization(startupPage);
        DispatcherQueue.TryEnqueue(ApplyLocalization);

        // 启动后异步检查微软商店更新（商店有更高版本时弹窗，确认后跳转商店）
        _ = CheckStoreUpdateAsync();

        // 首次进入主界面：先询问是否同意上传遥测数据（仅第一次启动；已有选择则静默跳过）
        RootFrame.Loaded += async (_, _) =>
        {
            if (_telemetryAsked) return;
            _telemetryAsked = true;
            try
            {
                await Task.Delay(400); // 等界面呈现稳定后再弹，避免与启动自检抢焦点
                await AskTelemetryWhenIdleAsync();
            }
            catch (Exception ex)
            {
                Vm.Logger.Warn($"遥测同意询问失败（忽略）: {ex.Message}");
            }
        };
    }

    /// <summary>
    /// 遥测询问要等 OOBE 欢迎动画 / 新手引导都结束之后再弹，
    /// 否则会和全屏动画抢焦点、挡住第一步引导。
    /// </summary>
    private async Task AskTelemetryWhenIdleAsync()
    {
        if (!Vm.NeedsTelemetryConsent)
        {
            return;
        }

        while (_welcomeActive || _welcomeDismissing || _tourActive)
        {
            await Task.Delay(300);
        }

        await Task.Delay(250);
        await AskTelemetryConsentAsync();
    }

    // ===================== 匿名遥测同意（仅首次启动询问一次） =====================

    /// <summary>首次进入主界面时询问是否同意上传遥测数据；同意/拒绝都只问这一次（结果写进 appsettings.json）。</summary>
    private async Task AskTelemetryConsentAsync()
    {
        if (!Vm.NeedsTelemetryConsent) return; // 已选择过 → 不再询问

        var dlg = new ContentDialog
        {
            Title = "是否同意上传遥测数据",
            Content =
                "为了解 Easy4K 的实际使用情况、改进软件，我们希望收集少量匿名信息并上传到官方服务器。\n\n" +
                "会收集：\n" +
                "· 软件启动时间\n" +
                "· 本次开启的功能（拆分 / 超分 / 补帧 / 帧去重 / 音频超分等）\n" +
                "· Easy4K 版本号\n" +
                "· Windows 系统版本\n" +
                "· 所在地区（仅国家/地区，取自系统区域设置）\n\n" +
                "不会收集：视频或音频内容、文件名、文件路径、电脑用户名、账号等任何可识别到个人的信息，也不会收集 IP 定位。\n\n" +
                "数据仅用于统计功能使用情况与系统兼容性，帮助定位问题、改进软件，不用于其他用途。\n\n" +
                "同意后，每次点击「开始处理」时会自动上传一条。\n\n" +
                "本提示只在首次启动时出现一次：选择「不同意」同样不会影响任何功能。",
            PrimaryButtonText = "同意",
            CloseButtonText = "不同意",
            DefaultButton = ContentDialogButton.Close, // 默认落在「不同意」，避免误触上传
            XamlRoot = RootFrame.XamlRoot
        };
        Vm.SetTelemetryConsent(await dlg.ShowLocalizedAsync() == ContentDialogResult.Primary);
    }

    // ===================== 多语言 =====================

    /// <summary>把窗口内（含导航栏、当前页面）的中文文案替换成当前语言译文。语言在设置页切换。</summary>
    private void ApplyLocalization()
    {
        Loc.LocalizeNavView(RootNav); // 顶栏导航项：窄窗口下不在可视树里，按数据翻译
        if (Content is DependencyObject root) Loc.LocalizeTree(root);
        // 下拉列表 / ToolTip / Flyout 挂在弹出层，不在常规可视树里，单独刷一遍
        Loc.LocalizeOpenPopups(RootFrame.XamlRoot);
        // 本地化会整树重写文本，遥控横幅是运行时文案，翻译后重新写回
        if (RemoteSession.IsActive) RefreshRemoteBannerText();
    }

    /// <summary>页面可视树还没构建时（Navigated 刚触发）遍历不到任何东西，
    /// 所以等页面的 Loaded 再本地化；已经加载过的（如启动首屏）立即处理。</summary>
    private void HookPageLocalization(FrameworkElement page)
    {
        if (page.IsLoaded)
        {
            Loc.LocalizeTree(page);
            RefreshCardGlass();
            return;
        }
        page.Loaded += (s, _) =>
        {
            if (s is DependencyObject loaded) Loc.LocalizeTree(loaded);
            RefreshCardGlass();
        };
    }

    /// <summary>把「已连接至 …」横幅文字按当前会话重写一遍（本地化/切页后调用）。</summary>
    private void RefreshRemoteBannerText()
    {
        var s = RemoteSession.Current;
        if (s is null) return;
        RemoteBannerText.Text = $"已连接至 {s.Address}";
        RemoteBanner.Visibility = Visibility.Visible;
    }

    // ===================== 界面整体缩放 =====================

    /// <summary>当前界面缩放倍率（1.0 = 100%）</summary>
    private double _uiZoom = 1.0;

    /// <summary>应用界面整体缩放：Viewbox 会把 RootLayout 等比放大到窗口大小，
    /// 所以只要把逻辑画布按倍率缩小，界面视觉上就被整体放大了（最大化时不再稀疏）。</summary>
    public void ApplyUiZoom(double zoom)
    {
        _uiZoom = Math.Clamp(zoom, 1.0, 1.5);
        UpdateZoomLayout();
    }

    /// <summary>按窗口客户区（物理像素 → 逻辑像素）和缩放倍率重新给 RootLayout 定尺。
    /// 缩放只在窗口最大化（或全屏）时生效，普通/还原窗口固定 100%。</summary>
    private void UpdateZoomLayout()
    {
        try
        {
            var scale = RootLayout.XamlRoot?.RasterizationScale ?? 1.0;
            var size = AppWindow.ClientSize;
            if (size.Width <= 0 || size.Height <= 0 || scale <= 0) return;

            var maximized = AppWindow.Presenter is OverlappedPresenter
            {
                State: OverlappedPresenterState.Maximized
            };
            var zoom = maximized ? _uiZoom : 1.0;

            // 标题栏已经移到 ZoomBox 之外，不再参与缩放，可用高度要先扣掉它
            var titleHeight = AppTitleBar.Height;
            if (double.IsNaN(titleHeight) || titleHeight <= 0) titleHeight = 48;

            RootLayout.Width = size.Width / scale / zoom;
            RootLayout.Height = Math.Max(1, size.Height / scale - titleHeight) / zoom;
        }
        catch { /* 窗口尚未就绪时忽略，Loaded/Activated 会再补一次 */ }
    }

    // ===================== 导航 =====================

    /// <summary>顶部导航项的顺序（决定左右滑动的方向）。</summary>
    private static readonly Type[] NavOrder = { typeof(MainPage), typeof(AdvancedPage), typeof(ProgressPage), typeof(IntroPage), typeof(GuidePage) };

    /// <summary>统一页面切换动画：左右滑入（与顶部导航按钮的顺序一致），而不是默认的向上浮入。
    /// 往导航栏右侧的页面切换 → 从右边滑入；往左 → 从左边滑入；设置/关于/遥控页固定从右滑入。</summary>
    private void NavigatePage(Type pageType)
    {
        var current = RootFrame.CurrentSourcePageType;
        if (current == pageType) return;

        var from = Array.IndexOf(NavOrder, current);
        var to = Array.IndexOf(NavOrder, pageType);
        var effect = from >= 0 && to >= 0 && to < from
            ? SlideNavigationTransitionEffect.FromLeft
            : SlideNavigationTransitionEffect.FromRight;

        RootFrame.Navigate(pageType, null, new SlideNavigationTransitionInfo { Effect = effect });
    }

    public void NavigateToHome()
    {
        NavigatePage(typeof(MainPage));
        SyncNavSelection("ez"); // 主页 = EZ Mode，导航高亮同步回来
        // 未启动处理时不显示进度条；处理中手动回主页才显示全局进度
        ThinProgressBar.Visibility = Vm.IsProcessing ? Visibility.Visible : Visibility.Collapsed;
    }

    public void NavigateToProgress()
    {
        ProgressNavItem.Visibility = Visibility.Visible; // 「进行中」只在处理期间存在，进页面前确保可见
        NavigatePage(typeof(ProgressPage));
        SyncNavSelection("progress"); // 导航高亮移到「进行中」
        ThinProgressBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>处理前测试未通过（已取消正式处理）后调用：隐藏「进行中」导航项并回主页。</summary>
    public void HideNavAndGoHome()
    {
        ProgressNavItem.Visibility = Visibility.Collapsed;
        ThinProgressBar.Visibility = Visibility.Collapsed;
        NavigateToHome();
    }

    /// <summary>进入设置页（齿轮项不在 MenuItems 里，导航走这里统一处理）。</summary>
    public void NavigateToSettings()
    {
        NavigatePage(typeof(SettingsPage));
        ThinProgressBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>进入关于页面（由设置页进入，页面内可返回设置）。</summary>
    public void NavigateToAbout()
    {
        NavigatePage(typeof(AboutPage));
        ThinProgressBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>主窗口内容根（供弹窗指定 XamlRoot，避免页面卸载后引用失效）。</summary>
    public Microsoft.UI.Xaml.XamlRoot WindowContentRoot => RootFrame.XamlRoot;

    // ===================== 首次启动的全屏欢迎动画 =====================

    private bool _welcomeActive;
    private bool _welcomeHooked;
    private bool _welcomeDismissed;
    private bool _welcomeDismissing;

    /// <summary>每次显示/关闭递增，用于让旧的关闭流程失效，避免和重播互相打断。</summary>
    private int _welcomeGeneration;

    /// <summary>第一次启动时铺满整窗播放入场动画，结束后浮出欢迎标题和「跳过 / 进入新手教程」。</summary>
    private void InitWelcome()
    {
        if (!_welcomeHooked)
        {
            _welcomeHooked = true;
            WelcomeOverlay.SizeChanged += (_, e) =>
            {
                if (_welcomeActive && e.NewSize.Height > 200)
                {
                    WelcomeHero.Height = e.NewSize.Height;
                }
            };
        }

        if (Vm.WelcomeShown)
        {
            // 已经看过：把 Hero 从可视树移除，避免它在后台空跑动画。
            if (WelcomeHero.Parent is Panel hidden)
            {
                hidden.Children.Remove(WelcomeHero);
            }

            _welcomeDismissed = true;
            return;
        }

        ShowWelcome();
    }

    /// <summary>重新播放 OOBE 欢迎动画（设置页按钮调用）。</summary>
    public void ReplayWelcome() => ShowWelcome();

    /// <summary>从第一步重新开始新手引导（设置页按钮调用）。</summary>
    public void ReplayTour()
    {
        if (_welcomeActive)
        {
            return;
        }

        EndTour();
        StartTour();
    }

    private void ShowWelcome()
    {
        if (_welcomeActive)
        {
            return;
        }

        EndTour();
        _welcomeActive = true;
        _welcomeGeneration++;

        // 星座整体上移一点，给底部欢迎文案和按钮留出视觉空间。
        WelcomeHero.ContentOffsetY = -70;
        WelcomeHero.Playback = Easy4K.Controls.WelcomeHero.WelcomeHeroPlayback.Intro;
        WelcomePanel.Visibility = Visibility.Visible;

        // 文字和按钮跟着动画一起浮出（WelcomeHero 自带的分层揭示，和 PowerToys 一样在 Logo 落下后出现）。
        if (!WelcomeHero.RevealTargets.Contains(WelcomePanel))
        {
            WelcomeHero.RevealTargets.Add(WelcomePanel);
        }

        // 上次关闭后 Hero 可能已从可视树移除（仅「启动时已看过」那条路径会移除），需要放回背景层之后。
        // 注意：构造期 Parent 可能还是 null，不能拿 Parent 判断是否已在树里，否则会重复 Insert 抛异常。
        if (_welcomeDismissed && !WelcomeOverlay.Children.Contains(WelcomeHero))
        {
            WelcomeOverlay.Children.Insert(1, WelcomeHero);
        }

        WelcomeOverlay.Visibility = Visibility.Visible;
        ElementCompositionPreview.GetElementVisual(WelcomeOverlay).Opacity = 1f;
        ElementCompositionPreview.GetElementVisual(WelcomePanel).Opacity = 1f;
        ElementCompositionPreview.GetElementVisual(WelcomeHero).Opacity = 1f;

        if (WelcomeOverlay.ActualHeight > 200)
        {
            WelcomeHero.Height = WelcomeOverlay.ActualHeight;
        }

        // 重播：已经加载过的 Hero 需要显式重建场景才会重新播放入场。
        if (_welcomeDismissed && WelcomeHero.IsLoaded)
        {
            WelcomeHero.Restart();
        }
    }

    private void OnWelcomeSkip(object sender, RoutedEventArgs e) => _ = DismissWelcomeAsync(startTour: false);

    private void OnWelcomeTour(object sender, RoutedEventArgs e) => _ = DismissWelcomeAsync(startTour: true);

    /// <summary>
    /// 结束欢迎层：先把文字、图标依次淡出，再把教程铺到下面，最后整层交叉淡出。
    /// 不再做「背景块收缩」，避免收缩终点的缩放/圆角与引导高亮框产生任何错位。
    /// </summary>
    private async Task DismissWelcomeAsync(bool startTour)
    {
        if (!_welcomeActive)
        {
            return;
        }

        _welcomeActive = false;
        _welcomeDismissing = true;      // 收尾期间也算「欢迎流程没结束」，遥测弹窗要等
        _welcomeDismissed = true;
        Vm.MarkWelcomeShown();          // 只出现一次

        var generation = _welcomeGeneration;
        try
        {
            await FadeOutAsync(WelcomePanel, 180);
            if (generation != _welcomeGeneration)
            {
                return;     // 期间又被重播了，交给新的流程
            }

            await FadeOutAsync(WelcomeHero, 260);
            if (generation != _welcomeGeneration)
            {
                return;
            }

            if (startTour)
            {
                // 教程先铺到下面（被欢迎层挡着），随后两层交叉淡出，中间不会露出主界面。
                StartTour();
                for (var i = 0; i < 25 && !TourOverlay.IsActive; i++)
                {
                    await Task.Delay(24);
                }
            }

            await FadeOutAsync(WelcomeOverlay, startTour ? 420 : 300);
            if (generation != _welcomeGeneration)
            {
                return;
            }

            FinishWelcome();
        }
        finally
        {
            if (generation == _welcomeGeneration)   // 只有没被重播接管时才清标志
            {
                _welcomeDismissing = false;
            }
        }
    }

    private static async Task FadeOutAsync(UIElement element, int milliseconds)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 0f);
        fade.Duration = TimeSpan.FromMilliseconds(milliseconds);
        visual.StartAnimation("Opacity", fade);
        await Task.Delay(milliseconds);
    }

    private void FinishWelcome()
    {
        WelcomeOverlay.Visibility = Visibility.Collapsed;

        foreach (var element in new UIElement[] { WelcomeOverlay, WelcomePanel })
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
        }

        var heroVisual = ElementCompositionPreview.GetElementVisual(WelcomeHero);
        heroVisual.StopAnimation("Opacity");
        heroVisual.Opacity = 1f;
    }

    // ===================== 使用引导（介绍每个功能怎么用） =====================

    private sealed record TourStep(Type? Page, string TargetName, string Title, string Body);

    private readonly List<TourStep> _tour =
    [
        new(typeof(MainPage), "InputCard", "第一步：告诉 Easy4K 要处理哪支视频",
            "点「浏览」挑一个视频文件（支持 mp4 / mkv / avi / mov），也可以直接把文件拖进窗口。选好后下方会自动读出分辨率、帧率、时长、编码等信息，方便你确认没选错。\n「临时目录」用来放拆分出来的中间帧，建议放在固态硬盘上、留出 20GB 以上空间；「输出目录」就是成品保存的位置。\n如果之前已经把视频拆成 PNG 帧，点「导入」选那个文件夹，就能跳过拆帧直接处理；点「清除」可以重新选。"),
        new(typeof(MainPage), "OptionsCard", "第二步：决定这一遍要做哪些处理",
            "这一列勾选框就是处理流程：勾「超分」把画面放大变清晰（例如 1080p 提升到 4K）；勾「补帧」提高帧率让运动更顺（例如 30 帧变 60 帧）；勾「SDR -> HDR」让色彩和明暗更有层次；勾「合并视频」把处理后的帧重新合成成品。\n下面三项（字幕、元数据、封面）要原视频里真的有才算数，灰色的说明这支片子没有，不用管。\n勾得越多越慢：只想要清晰度就只勾超分，想又清晰又顺滑就超分 + 补帧一起勾。"),
        new(typeof(MainPage), "SrEngineCombo", "第三步：选超分算法和模型",
            "超分就是用 AI 把画面「脑补」得更清晰。这里第一项选算法/模型：显卡够用就选 GPU 档，速度最快；想要极致画质可以换更重的模型，但会更吃显存。\n如果开始处理时报显存不足或卡顿，可以换轻一点的模型，或者到「高级」页打开「降低部分画质以降低显存/内存占用」。\n选完不需要保存，回主页点开始就会用当前这套配置；处理过程中也可以改，改完下一支片子生效。"),
        new(typeof(MainPage), "IfEngineCombo", "第四步：选补帧模型和倍率",
            "补帧是在相邻两帧之间插入新帧，让画面更顺滑，尤其适合动画、运动镜头和低帧率老片。这里选补帧模型，下面是具体模型；倍率越高越流畅，同时越慢、越吃显存。\n实拍视频建议保守一点（2 倍），动画可以尝试更高倍率。\n补帧可以和超分同时勾选，Easy4K 会把「拆帧 → 超分 → 补帧 → 合并」串成一条流水线一次跑完，不需要先做一遍超分再做一遍补帧。"),
        new(typeof(MainPage), "StartButton", "第五步：开始处理、看进度、拿成品",
            "全部设置好之后点「开始处理」：顶部会出现一条细进度条，「进行中」页会实时显示当前阶段（拆帧 / 超分 / 补帧 / 合并）、百分比、预计剩余时间和完整日志，想中途放弃点旁边的「停止」。\n处理完成会自动回到主页并弹出完成提示，可以直接点「下载成品到本机」打开所在文件夹，也可以自己到输出目录取；还可以顺手清理中间文件释放空间。\n如果中途失败，会生成一份报错报告并自动同步给已连接的手机端，方便排查。"),
        new(typeof(AdvancedPage), "DedupSwitch", "高级：画面去重，能省掉一半时间",
            "很多视频（尤其是动画）相邻两帧其实是同一张画面，超分和补帧对它们重复计算很浪费。打开「画面去重」后，会先用 AI 判断两帧是否相同，重复帧直接跳过处理，处理完再按原来的顺序补回去，所以成片时长、帧率、音频完全不变。\n动画常见的「一拍二 / 一拍三」通常能省 30%~50% 的时间；实拍视频效果取决于镜头运动。\n下面的「性能模式」更快、「UHD 完美模式」判断更准，画面复杂时建议用完美模式。"),
        new(typeof(AdvancedPage), "AudioSrSwitch", "高级：音频超分，让声音更清楚",
            "老片子、录屏、网络视频的音轨常常采样率低、听起来发闷。打开「音频超分」会把音轨提升到更高采样率，人声和配乐细节会更清楚。\n精度选 FP16 速度快、显存占用低；FP32 更精确但慢一些，音质要求高再选。\n它只处理音频，不会明显拖慢画面处理，可以和超分、补帧同时开启。"),
        new(typeof(AdvancedPage), "TurboSwitch", "高级：涡轮并行，用多段同时跑",
            "默认是一条流水线从头跑到尾。打开「涡轮并行」会把视频按帧号切成 1~5 段，每段各自跑一条完整流水线同时处理，全部完成后再按原顺序汇总、统一合并，所以成片时长和帧率不变。\n段数越多越吃 CPU 和显存带宽，一般 2~3 段就够了；而且因为中间文件读写量很大，临时目录必须在固态硬盘上。\n电脑性能够强、想赶时间时再开，普通笔记本建议保持关闭。"),
        new(typeof(SettingsPage), "RemoteCard", "设置：用手机遥控这台电脑",
            "点「启动远程控制」后，这台电脑会在 11451 端口等待手机连接，界面会切成等待/已连接提示。手机端（Easy4K 安卓版 / 鸿蒙版）填上这台电脑的地址和密钥，就能在手机上选片、看进度和日志、下载成品和报错报告。\n第一次连接需要安全密钥，可以在下面「修改安全密钥」里查看或更换；连上后顶部会出现黄色「已连接至 …」横幅。\n想反过来用这台电脑遥控另一台：点「遥控另一台 Easy4K」；常驻远程使用可以打开「每次开启 Easy4K 自动进入远程连接模式」。"),
    ];

    private int _tourIndex;
    private bool _tourActive;

    /// <summary>开始逐步引导：自动切到目标页面，框选控件并弹出说明。</summary>
    private void StartTour()
    {
        if (_tourActive)
        {
            ShowTourStep(_tourIndex);
            return;
        }

        _tourActive = true;
        _tourIndex = 0;
        TourOverlay.StepRequested += OnTourStepRequested;
        ShowTourStep(0);
    }

    private void EndTour()
    {
        if (!_tourActive)
        {
            return;
        }

        _tourActive = false;
        TourOverlay.StepRequested -= OnTourStepRequested;
        TourOverlay.Close();
    }

    private void OnTourStepRequested(object? sender, int index)
    {
        if (index < 0 || index >= _tour.Count)
        {
            EndTour();
            return;
        }

        ShowTourStep(index);
    }

    private async void ShowTourStep(int index)
    {
        if (!_tourActive || index < 0 || index >= _tour.Count)
        {
            return;
        }

        _tourIndex = index;
        var step = _tour[index];

        // 先换文案再切页/定位，避免点「下一步」后气泡还停在上一段文字上。
        if (TourOverlay.IsActive)
        {
            TourOverlay.UpdateText(step.Title, step.Body, index, _tour.Count);
        }

        if (step.Page is Type pageType)
        {
            if (RootFrame.CurrentSourcePageType != pageType)
            {
                await NavigateForTourAsync(pageType);
            }
            else
            {
                // 已经在这一页：导航栏选中项也要同步过去，否则会一直停在「使用引导」上。
                SyncTourNavSelection(pageType);
            }
        }

        if (!_tourActive || _tourIndex != index)
        {
            return;
        }

        var page = RootFrame.Content as Page;
        var target = page?.FindName(step.TargetName) as FrameworkElement;
        if (target is not null)
        {
            // 目标可能在滚动区域外，先滚进来再量位置。
            target.StartBringIntoView();
            await Task.Delay(160);
            if (!_tourActive || _tourIndex != index)
            {
                return;
            }
        }

        TourOverlay.ShowStep(target, step.Title, step.Body, index, _tour.Count);
    }

    /// <summary>
    /// 引导切页：不做左右滑入（遮罩会把滑动过程一起盖住，看着像错位），直接切换，
    /// 等导航真正完成后再把导航栏选中项同步过去，避免一直停在「使用引导」上。
    /// </summary>
    private async Task NavigateForTourAsync(Type pageType)
    {
        var navigated = new TaskCompletionSource<bool>();
        void OnNavigated(object? sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e) => navigated.TrySetResult(true);

        RootFrame.Navigated += OnNavigated;
        var transitions = RootFrame.ContentTransitions;
        RootFrame.ContentTransitions = null;
        try
        {
            NavigatePage(pageType);
            await Task.WhenAny(navigated.Task, Task.Delay(900));
        }
        finally
        {
            RootFrame.Navigated -= OnNavigated;
            RootFrame.ContentTransitions = transitions;
        }

        SyncTourNavSelection(pageType);

        // 等一帧让新页面完成首次布局，再量目标位置。
        await Task.Delay(80);
    }

    private void SyncTourNavSelection(Type pageType)
    {
        if (pageType == typeof(SettingsPage))
        {
            _suppressNavChange = true;
            RootNav.SelectedItem = RootNav.SettingsItem;
            _suppressNavChange = false;
            return;
        }

        var tag = pageType == typeof(MainPage) ? "ez"
            : pageType == typeof(AdvancedPage) ? "adv"
            : pageType == typeof(ProgressPage) ? "progress"
            : pageType == typeof(IntroPage) ? "intro"
            : pageType == typeof(GuidePage) ? "guide"
            : null;

        if (tag is not null)
        {
            SyncNavSelection(tag);
            return;
        }

        _suppressNavChange = true;
        RootNav.SelectedItem = null;
        _suppressNavChange = false;
    }

    // ===================== 自适应导航（主页 / 高级 / 进行中 / 齿轮设置） =====================

    /// <summary>程序设置导航选中项时抑制 SelectionChanged，避免与页面导航互相触发。</summary>
    private bool _suppressNavChange;

    /// <summary>参考 WinUI 导航指南：宽窗口用顶栏（Top），窄窗口收成左侧最小化（LeftMinimal）。</summary>
    private void UpdatePaneDisplayMode(double width)
    {
        var mode = width >= 1000 ? NavigationViewPaneDisplayMode.Top : NavigationViewPaneDisplayMode.LeftMinimal;
        if (RootNav.PaneDisplayMode != mode) RootNav.PaneDisplayMode = mode;
    }

    /// <summary>顶栏切换：主页 ↔ 高级 ↔ 进行中。</summary>
    private void OnRootNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNavChange) return;
        if (args.SelectedItem is not NavigationViewItem item) return;

        var tag = item.Tag as string;
        if (tag == "tour")
        {
            StartTour();
            return;
        }

        if (tag == "exittest")
        {
            if (App.TryDisableTestMode())
                ShowNotice("测试模式已关闭", "DLSS 超分/补帧、调试信息与厂商限制已恢复为发行版默认。");
            else
                ShowNotice("未能关闭测试模式", "请检查配置目录的写入权限后重试。");
            NavigateToHome();
            return;
        }

        if (_tourActive) EndTour();

        if (tag == "ez") NavigatePage(typeof(MainPage));
        else if (tag == "adv") NavigatePage(typeof(AdvancedPage));
        else if (tag == "progress") NavigatePage(typeof(ProgressPage));
        else if (tag == "intro") NavigatePage(typeof(IntroPage));
        else if (tag == "guide") NavigatePage(typeof(GuidePage));

        ThinProgressBar.Visibility = Vm.IsProcessing && RootFrame.CurrentSourcePageType != typeof(ProgressPage)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>齿轮（设置项）不在 MenuItems 里，只能通过 ItemInvoked 捕获。</summary>
    private void OnRootNavItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (!args.IsSettingsInvoked) return;
        NavigateToSettings();
    }

    /// <summary>把导航选中项同步到指定项（返回主页等场景调用）。</summary>
    private void SyncNavSelection(string tag)
    {
        _suppressNavChange = true;
        foreach (var obj in RootNav.MenuItems)
            if (obj is NavigationViewItem item && (item.Tag as string) == tag)
                RootNav.SelectedItem = item;
        _suppressNavChange = false;
    }

    // ===================== 完成弹窗 =====================

    /// <summary>弹"当前任务已完成"窗体：绿勾 + 产出路径 + 步骤 + 耗时 + 是否清理冗余文件。
    /// 用窗口级 XamlRoot（RootFrame.XamlRoot，不随页面导航卸载失效），处理完成自动切回主页后仍能正常弹出。
    /// 清理在后台线程执行（大量中间文件递归删除会冻结 UI，之前点"是"卡死就是这原因）。</summary>
    private async Task ShowCompletionDialogAsync(ProcessingResult r)
    {
        var check = new FontIcon
        {
            Glyph = "\uE73E",
            FontSize = 48,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 80, 200, 100))
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        panel.Children.Add(new StackPanel
        {
            Spacing = 4,
            Children =
            {
                check,
                new TextBlock { Text = "当前任务已完成!", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center }
            }
        });
        panel.Children.Add(new TextBlock { Text = $"文件产出在：{r.OutputPath}", TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        panel.Children.Add(new TextBlock { Text = $"进行步骤：{r.StepsText}", TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        panel.Children.Add(new TextBlock { Text = $"总耗时：{FormatElapsed(r.Elapsed)}", FontSize = 13 });
        panel.Children.Add(new TextBlock { Text = "是否清理冗余文件?", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13 });

        var dlg = new ContentDialog
        {
            Title = "完成",
            Content = panel,
            PrimaryButtonText = "是",
            SecondaryButtonText = "否",
            CloseButtonText = "取消",
            XamlRoot = RootFrame.XamlRoot,
            DefaultButton = ContentDialogButton.Primary
        };

        var result = await dlg.ShowLocalizedAsync();
        if (result == ContentDialogResult.Primary)
        {
            // 后台清理（主页顶部进度条显示清理进度，不阻塞 UI）
            await Vm.CleanTempInAsync(Vm.TempRoot);
        }
    }

    private static string FormatElapsed(TimeSpan t)
        => t.TotalHours >= 1 ? $"{(int)t.TotalHours}小时{t.Minutes}分{t.Seconds}秒"
           : t.TotalMinutes >= 1 ? $"{t.Minutes}分{t.Seconds}秒"
           : $"{t.Seconds}秒";

    // ===================== 关闭拦截 =====================

    private void OnAppWindowClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        // 已确认关闭（包括无处理任务的正常关闭）直接放行
        if (_allowClose) return;

        args.Cancel = true; // 先阻止关闭，弹窗确认后再决定
        _ = ConfirmCloseAsync();
    }

    private async Task ConfirmCloseAsync()
    {
        // 没在处理 → 直接关闭
        if (!Vm.IsProcessing)
        {
            await ShutdownRemoteAsync();
            _allowClose = true;
            Close();
            return;
        }

        var dlg = new ContentDialog
        {
            Title = "正在处理中",
            Content = "还有处理任务正在进行中，关闭将强制终止 FFmpeg / RealESRGAN / RIFE 等进程并丢弃未完成结果。确定关闭吗？",
            PrimaryButtonText = "关闭并终止",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootFrame.XamlRoot
        };
        var result = await dlg.ShowLocalizedAsync();
        if (result != ContentDialogResult.Primary) return; // 取消 → 继续处理

        // 确认关闭：停止任务 + 强杀工具进程（防止残留占用 GPU/文件）
        Vm.Stop();
        Vm.KillToolProcesses();
        Vm.Logger.Warn("已强制终止处理进程，正在退出...");
        await ShutdownRemoteAsync();
        _allowClose = true;
        Close();
    }

    // ===================== 远程控制 =====================

    /// <summary>由设置页「远程控制 → 启动」调用：开始监听 11451 并盖住整个界面。</summary>
    public async Task StartRemoteControlAsync()
    {
        if ((RemoteControlServer.IsActive || RemoteSession.IsActive)) { RemoteOverlay.Visibility = Visibility.Visible; return; }

        // 首次启动远程控制：先让用户创建链接安全密钥（取消则不启动）
        if (!Vm.HasRemoteKey)
        {
            var key = await ShowRemoteKeyDialogAsync(
                "创建链接安全密钥",
                "首次启动远程控制需要创建安全密钥。手机或另一台 Easy4K 连接时必须输入该密钥。\n"
                + "密钥只保存在本机；忘记后无法找回，只能重装 Easy4K 或清除配置文件。",
                askOld: false);
            if (string.IsNullOrEmpty(key)) return;
            await Vm.SetRemoteKeyAsync(key);
            await ShowInfoDialogAsync("您的数据安全是我们的第一要务", SecurityNoticeText);
        }

        var server = new RemoteControlServer(Vm, DispatcherQueue);
        server.StatusChanged += () => DispatcherQueue.TryEnqueue(UpdateRemoteOverlay);
        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            await server.StopAsync();
            await ShowInfoDialogAsync("远程控制启动失败",
                $"无法监听 {RemoteControlServer.Port} 端口：{ex.Message}\n\n请确认该端口未被其他程序占用（例如另一个 Easy4K 实例正在运行），然后重试。");
            return;
        }

        _remote = server;
        UpdateRemoteOverlay();
        RemoteOverlay.Visibility = Visibility.Visible;
        Vm.Logger.Info($"远程控制已启动，正在监听 {RemoteControlServer.GetLocalIPv4()}:{RemoteControlServer.Port}");
    }

    /// <summary>刷新覆盖层文字：等待中 / 已连接。</summary>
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

    /// <summary>把本机安全密钥显示在「连接方式」下方，方便在手机端输入。</summary>
    private async Task RefreshRemoteKeyTextAsync()
    {
        var key = await Vm.GetRemoteKeyAsync();
        if (string.IsNullOrEmpty(key))
        {
            RemoteKeyText.Text = "";
            RemoteKeyText.Visibility = Visibility.Collapsed;
            return;
        }
        RemoteKeyText.Text = $"本机安全密钥：{key}";
        RemoteKeyText.Visibility = Visibility.Visible;
    }

    /// <summary>设置页「修改安全密钥」：先验证原密钥，再设置新密钥。</summary>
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

    private const string SecurityNoticeText =
        "已设置好链接安全密钥。以下是你的数据在传输过程中的保护方式：\n\n" +
        "· 全链路加密：手机端 / 另一台电脑与本机之间的所有通信（指令、进度、日志、图片预览、成品文件）" +
        "都走 TLS 加密通道，局域网内其他人抓包只能看到密文。\n" +
        "· 密钥验证：连接时必须先通过安全密钥验证，验证通过后才会建立加密通道；密钥只保存在本机，不上传任何服务器。\n" +
        "· 防冒充：每台电脑的加密证书会在客户端第一次连接时被记住（指纹固定），" +
        "之后发现证书指纹变了会直接拒绝连接，避免有人伪装成你的电脑。\n" +
        "· 本地留存：处理日志与失败报告只保存在本机，不会自动外发。";

    /// <summary>遥控另一台 Easy4K 时，对方要求安全密钥 → 弹出输入框。</summary>
    public async Task<string?> PromptRemoteKeyInputAsync()
    {
        var appFont = Application.Current.Resources["AppFontFamily"] as FontFamily;
        var box = new PasswordBox { PlaceholderText = "对方 Easy4K 的安全密钥", FontFamily = appFont };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "对方已启用远程控制安全密钥，请输入后连接。",
            TextWrapping = TextWrapping.Wrap,
            FontFamily = appFont
        });
        panel.Children.Add(box);

        var dialog = new ContentDialog
        {
            Title = DialogTitle("输入安全密钥"),
            FontFamily = appFont,
            Content = panel,
            PrimaryButtonText = "连接",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };
        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary ? box.Password : null;
    }

    /// <summary>创建 / 修改安全密钥对话框；askOld=true 时先验证旧密钥。</summary>
    private async Task<string?> ShowRemoteKeyDialogAsync(string title, string message, bool askOld)
    {
        // 弹窗里的文本框/占位符/说明文字显式指定内嵌字体，避免 PasswordBox 内部走系统默认字体
        var appFont = Application.Current.Resources["AppFontFamily"] as FontFamily;
        var error = new TextBlock
        {
            FontSize = 12,
            FontFamily = appFont,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            Visibility = Visibility.Collapsed
        };
        var oldBox = new PasswordBox { PlaceholderText = "原安全密钥", FontFamily = appFont };
        var newBox = new PasswordBox { PlaceholderText = $"新安全密钥（至少 {RemoteKeyStore.MinLength} 位）", FontFamily = appFont };
        var confirmBox = new PasswordBox { PlaceholderText = "再次输入新密钥", FontFamily = appFont };

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontFamily = appFont });
        if (askOld) panel.Children.Add(oldBox);
        panel.Children.Add(newBox);
        panel.Children.Add(confirmBox);
        panel.Children.Add(error);

        while (true)
        {
            var dialog = new ContentDialog
            {
                Title = DialogTitle(title),
                FontFamily = appFont,
                Content = panel,
                PrimaryButtonText = "确定",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootLayout.XamlRoot
            };
            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return null;

            if (askOld && !await Vm.VerifyRemoteKeyAsync(oldBox.Password))
            {
                error.Text = "原安全密钥不正确";
                error.Visibility = Visibility.Visible;
                continue;
            }
            if (newBox.Password.Length < RemoteKeyStore.MinLength)
            {
                error.Text = $"新密钥至少 {RemoteKeyStore.MinLength} 位";
                error.Visibility = Visibility.Visible;
                continue;
            }
            if (newBox.Password != confirmBox.Password)
            {
                error.Text = "两次输入的新密钥不一致";
                error.Visibility = Visibility.Visible;
                continue;
            }
            return newBox.Password;
        }
    }

    // ===================== 遥控其它 Easy4K（本机作为客户端） =====================

    /// <summary>由设置页「遥控另一台 Easy4K」调用：在主窗口内切到遥控页（不新开窗口）。</summary>
    public void NavigateToRemoteClient()
    {
        NavigatePage(typeof(Views.Remote.RemoteClientPage));
        ThinProgressBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>遥控页连接成功时调用：在进度条下方显示黄色「已连接至 IP」横幅。</summary>
    public void ShowRemoteConnectedBanner(string address)
    {
        RemoteBannerText.Text = $"已连接至 {address}";
        RemoteBanner.Visibility = Visibility.Visible;
    }

    /// <summary>断开连接时调用：收起黄色横幅。</summary>
    public void HideRemoteConnectedBanner() => RemoteBanner.Visibility = Visibility.Collapsed;

    private async void OnRemoteBannerDisconnect(object sender, RoutedEventArgs e)
    {
        if (RemoteSession.Current is not null)
            await RemoteSession.Current.DisconnectAsync();
        HideRemoteConnectedBanner();
    }

    private async void OnStopRemoteControl(object sender, RoutedEventArgs e) => await ShutdownRemoteAsync();

    private async Task ShutdownRemoteAsync()
    {
        var s = _remote;
        _remote = null;
        if (s is not null)
        {
            try { await s.StopAsync(); } catch { }
            Vm.Logger.Info("远程控制已停止");
        }
        RemoteOverlay.Visibility = Visibility.Collapsed;
    }

    // ===================== 文件 / 目录选择 =====================

    private async void OnOpenVideoMenu(object sender, RoutedEventArgs e) => await PickVideoAsync();
    private async void OnChooseTempMenu(object sender, RoutedEventArgs e) => await PickTempFolderAsync();
    private async void OnChooseOutputMenu(object sender, RoutedEventArgs e) => await PickFolderAsync(p => Vm.SetOutputRoot(p));
    private void OnExitMenu(object sender, RoutedEventArgs e) => Application.Current.Exit();

    private async Task<bool> PickVideoAsync()
    {
        // 遥控远端：从远端电脑的磁盘里挑（本地选择器看不到对方的文件）
        if (RemoteSession.IsActive)
        {
            var picked = await PickRemotePathAsync(folder: false, kind: "video", start: null);
            if (string.IsNullOrWhiteSpace(picked)) return false;
            await Vm.SetInputVideoAsync(picked);
            return true;
        }

        var picker = new FileOpenPicker();
        InitializePicker(picker);
        picker.FileTypeFilter.Add(".mp4");
        picker.FileTypeFilter.Add(".mkv");
        picker.FileTypeFilter.Add(".avi");
        picker.FileTypeFilter.Add(".mov");
        picker.SuggestedStartLocation = PickerLocationId.VideosLibrary;
        var file = await picker.PickSingleFileAsync();
        if (file is null) return false;
        await Vm.SetInputVideoAsync(file.Path);
        return true;
    }

    private async Task PickFolderAsync(Action<string> apply)
    {
        var picker = new FolderPicker();
        InitializePicker(picker);
        picker.FileTypeFilter.Add("*");
        picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;
        picker.ViewMode = PickerViewMode.List;
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null) apply(folder.Path);
    }

    /// <summary>选择临时目录：检测 cache.json——来源视频与当前视频不符则弹三选一，否则直接接受</summary>
    private async Task PickTempFolderAsync()
    {
        var picker = new FolderPicker();
        InitializePicker(picker);
        picker.FileTypeFilter.Add("*");
        picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;
        picker.ViewMode = PickerViewMode.List;

        while (true)
        {
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;

            var (status, source) = Vm.CheckTempCache(folder.Path);
            if (status is ViewModels.MainViewModel.TempCacheStatus.None or ViewModels.MainViewModel.TempCacheStatus.Match)
            {
                Vm.SetTempRoot(folder.Path);
                return;
            }

            var dlg = new ContentDialog
            {
                Title = "检测到旧缓存文件",
                Content = $"该文件夹的缓存来源是：{source}，与当前输入视频不符。\n\n如何处理？",
                PrimaryButtonText = "覆盖老缓存",
                SecondaryButtonText = "更换至其他文件夹",
                CloseButtonText = "取消本次实例",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootFrame.XamlRoot
            };
            var r = await dlg.ShowLocalizedAsync();
            if (r == ContentDialogResult.Primary)
            {
                Vm.AcceptTempRoot(folder.Path);
                return;
            }
            if (r == ContentDialogResult.Secondary) continue;
            return;
        }
    }

    private void InitializePicker(object picker)
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        InitializeWithWindow.Initialize(picker, hwnd);
    }

    // ===================== 供设置页调用的公开入口 =====================

    public async Task OpenVideoAsync() => await PickVideoAsync();

    public async Task ChooseTempFolderAsync() => await PickTempFolderAsync();

    public async Task ChooseOutputFolderAsync()
    {
        // 遥控远端：输出目录也在对方电脑上
        if (RemoteSession.IsActive)
        {
            var picked = await PickRemotePathAsync(folder: true, kind: "video", start: Vm.OutputRoot);
            if (!string.IsNullOrWhiteSpace(picked)) Vm.SetOutputRoot(picked);
            return;
        }
        await PickFolderAsync(p => Vm.SetOutputRoot(p));
    }

    /// <summary>远端目录浏览：盘符 → 目录逐级下钻，选文件（folder=false）或选目录（folder=true）。</summary>
    public async Task<string?> PickRemotePathAsync(bool folder, string kind, string? start)
    {
        var session = RemoteSession.Current;
        if (session is null || !session.IsConnected) return null;

        // start 是**远端电脑**上的路径，本机 Directory.Exists 判断没有意义 —— 直接带着它去问远端，
        // 远端回 error（不存在/无权限）时在下面退回盘符列表重来。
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

            // 远端说这个目录不可用（不存在 / 无权限）→ 退回盘符列表重新开始，而不是弹个空列表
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

            var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 380, MinHeight = 240 };
            var items = new List<string>();
            if (current is not null) items.Add("↩ 返回上级");
            foreach (var it in entries)
            {
                var isDir = RemoteControlClient.GetBool(it, "isDir");
                var name = RemoteControlClient.GetStr(it, "name");
                if (name.Length == 0) continue;
                if (!isDir && folder) continue;                       // 选目录时不列文件
                items.Add(isDir ? $"📁 {name}" : $"🎬 {name}");
            }
            list.ItemsSource = items;

            var dlg = new ContentDialog
            {
                XamlRoot = RootFrame.XamlRoot,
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
                            TextWrapping = TextWrapping.Wrap
                        },
                        list
                    }
                },
                PrimaryButtonText = folder && current is not null ? "选择此目录" : "打开",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };

            var result = await dlg.ShowLocalizedAsync();
            if (result != ContentDialogResult.Primary)
            {
                if (folder && current is not null) return current;
                return null;
            }

            var sel = list.SelectedIndex;
            if (folder && current is not null && sel < 0) return current;
            if (sel < 0) continue;

            if (current is not null && sel == 0)                       // 第一项是「返回上级」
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

    /// <summary>选择 HTML 报告保存目录（供「高级」页调用）</summary>
    public async Task ChooseReportFolderAsync() => await PickFolderAsync(p => Vm.ReportDir = p);

    public async Task CleanTempAsync() => await ConfirmCleanTempAsync();

    /// <summary>底部通知条当前挂起的动作（用户点"动作按钮"时执行；重开/关闭即清空）</summary>
    private Action? _noticeAction;

    /// <summary>弹一条非目标式通知条（窗口底部居中，不遮挡内容、不打断操作）。
    /// 给"点了有动作但界面无反馈"的按钮用：actionText 非空时带一个动作按钮（如"重新选择视频""打开临时目录"），
    /// 点击后执行 action 回到触发处继续操作；不传 actionText 则只有"知道了"。</summary>
    public void ShowNotice(string title, string message, string? actionText = null, Action? action = null)
    {
        NoticeTitle.Text = title;
        NoticeMessage.Text = message;
        NoticeActionButton.Content = actionText;
        NoticeActionButton.Visibility = actionText is null ? Visibility.Collapsed : Visibility.Visible;
        _noticeAction = actionText is null ? null : action;

        _noticeVersion++;   // 作废上一次淡出动画的回调

        if (NoticeBar.Visibility != Visibility.Visible)
        {
            // 已显示时只替换内容（同一时刻只留最新一条）；新弹出才做淡入
            NoticeBar.Visibility = Visibility.Visible;
            NoticeBar.Opacity = 0;
            FadeNotice(0, 1);
        }
        else
        {
            NoticeBar.Opacity = 1;
        }

        RestartNoticeTimer();
    }

    /// <summary>通知条自动隐藏计时器（每次弹出重置；5 秒后淡出收起）</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _noticeTimer;

    /// <summary>通知条显示/隐藏版本号：旧动画结束回调不能关掉新弹出的通知</summary>
    private int _noticeVersion;

    private void RestartNoticeTimer()
    {
        if (_noticeTimer is null)
        {
            _noticeTimer = DispatcherQueue.CreateTimer();
            _noticeTimer.IsRepeating = false;
            _noticeTimer.Tick += (_, _) => HideNotice();
        }

        _noticeTimer.Interval = TimeSpan.FromSeconds(5);
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    /// <summary>淡入/淡出通知条（180ms）。动画结束回调带上版本号，避免误关新通知。</summary>
    private void FadeNotice(double from, double to, Action? done = null)
    {
        var version = _noticeVersion;

        var sb = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, NoticeBar);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(fade);

        if (done is not null)
            sb.Completed += (_, _) => { if (version == _noticeVersion) done(); };

        sb.Begin();
    }

    private void OnNoticeBarAction(object sender, RoutedEventArgs e)
    {
        var action = _noticeAction;
        HideNotice();
        action?.Invoke();
    }

    private void OnNoticeBarClose(object sender, RoutedEventArgs e) => HideNotice();

    private void HideNotice()
    {
        _noticeTimer?.Stop();
        _noticeAction = null;
        _noticeVersion++;   // 作废上一次淡入/淡出的回调
        if (NoticeBar.Visibility != Visibility.Visible) return;

        FadeNotice(NoticeBar.Opacity, 0,
            () => NoticeBar.Visibility = Visibility.Collapsed);
    }

    /// <summary>用资源管理器打开目录（通知条动作按钮用）。</summary>
    private static void OpenFolder(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Directory.Exists(path)) return;
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{path}\"", UseShellExecute = true });
        }
        catch { /* 打不开目录不影响主流程 */ }
    }

    /// <summary>打开 appsettings.json 所在目录（可写根目录）。</summary>
    public void OpenConfigFolder() => OpenFolder(AppPaths.WritableRoot);

    /// <summary>打开临时目录（提取音频等动作的查看入口）。</summary>
    public void OpenTempFolder() => OpenFolder(Vm.TempRoot);

    /// <summary>通用二选一对话框：返回 true = 主按钮，false = 关闭按钮（取消）。</summary>
    public async Task<bool> ShowChoiceDialogAsync(string title, string content, string primaryText, string closeText)
    {
        var dlg = new ContentDialog
        {
            Title = DialogTitle(title),
            Content = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText,
            XamlRoot = RootFrame.XamlRoot,
            DefaultButton = ContentDialogButton.Primary
        };
        return await dlg.ShowLocalizedAsync() == ContentDialogResult.Primary;
    }

    public Task ShowHelpAsync() => ShowInfoDialogAsync("使用说明", HelpText);

    public Task ShowAboutAsync() => ShowInfoDialogAsync($"关于 Easy4K v{Vm.Version}", AboutText);

    /// <summary>按设置页选中的主题串应用主题（light / dark / system / acrylic / image）。</summary>
    public void ApplyThemeFromSettings(string theme)
    {
        switch (theme)
        {
            case "light": SetTheme(ElementTheme.Light); break;
            case "dark": SetTheme(ElementTheme.Dark); break;
            case "acrylic": SetAcrylicTheme(); break;
            case "image": SetImageBackdropTheme(); break;
            default: SetTheme(ElementTheme.Default); break;
        }
    }

    /// <summary>清理临时文件：双重警告确认，全部确认才执行，结果走日志。
    /// 处理进行中禁止清理（主页按钮已禁用，此处兜底拦截菜单等入口）。</summary>
    private async Task ConfirmCleanTempAsync()
    {
        if (Vm.IsProcessing)
        {
            Vm.Logger.Warn("处理进行中，无法清理临时文件");
            return;
        }

        var first = new ContentDialog
        {
            Title = "清理临时文件",
            Content = "确定要删除临时目录中的帧和中间产物吗？删除后无法恢复。",
            PrimaryButtonText = "继续",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootFrame.XamlRoot
        };
        if (await first.ShowLocalizedAsync() != ContentDialogResult.Primary) return;

        var second = new ContentDialog
        {
            Title = "再次确认",
            Content = "再次确认：即将删除临时目录中的全部中间产物（帧、音频、视频缓存），此操作不可撤销。",
            PrimaryButtonText = "确认清理",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close, // 第二次默认取消更安全
            XamlRoot = RootFrame.XamlRoot
        };
        if (await second.ShowLocalizedAsync() != ContentDialogResult.Primary) return;

        var msg = await Vm.CleanTempInAsync(Vm.TempRoot); // 后台清理，主页进度条显示进度
        // 清理后重新评估：cache.json 已删除则解除启动阻断
        Vm.RefreshCacheBlock();
        ShowNotice(msg.Contains("无法删除") ? "清理完成，但有项目未能删除" : "临时文件已清理",
            msg, "打开临时目录", OpenTempFolder);
    }

    /// <summary>使用说明正文</summary>
    private static string HelpText =>
        "1. 选择输入视频\n2. 自动检测分辨率/帧率\n3. 勾选要执行的处理（超分/补帧/合并/音频/HDR）\n" +
        "4. 选择模型与倍率（超分倍率会自动过滤可用模型）\n5. 点击开始处理\n\n" +
        "处理流程：拆帧 → 帧去重 → 超分 → 补帧 → 合并视频 → SDR→HDR → 音频超分 → 嵌入音频\n\n" +
        "【高级】页可开启的额外能力：\n" +
        "· 帧去重：超分/补帧前剔除与上一帧重复的画面，处理完按索引表回填，成品时长、帧率与音频不变；\n" +
        "· 转场优化（默认关闭）：PySceneDetect 检测镜头切换，转场处不插值，消除补帧鬼影；\n" +
        "· 音频超分：AudioSR 把音轨升到 48kHz 高带宽，勾选「将原音频合并进新视频」时替换视频音轨，\n" +
        "  未勾选则单独输出一份 48kHz WAV。";

    /// <summary>关于正文（含免责声明）：关于页面与弹窗共用同一份文本。</summary>
    public string AboutText =>
        $"Easy4K v{Vm.Version} - 一键视频超分补帧工具\n\n基于 WinUI 3 / Windows App SDK\n\n" +
        "本软件完全免费，无任何收费内容。\n\n" +
        "附加能力（「高级」页）：帧去重（自研 SFDP 孪生网络 ONNX，DirectML / CPU 自动降级）、\n" +
        "  转场优化（PySceneDetect 检测镜头切换，转场处不插值）、音频超分（AudioSR，48kHz 高带宽重建）。\n" +
        "性能选项：四段解析线程（解码 / 编码分开）、流水线 GPU 指定（核显机器可强制独显）、\n" +
        "  涡轮多段并行、HDR 由 NVEncC 7.74 完成、FFmpeg 处理失败自动回退 CPU。\n\n" +
        "========== 免责声明 ==========\n\n" +
        "1. 本软件以\"现状\"（AS-IS）提供，开发者不对其正确性、可靠性、完整性及适用性作任何明示或暗示保证。\n\n" +
        "2. 使用本软件及所调用第三方组件（FFmpeg / ncnn / PyTorch / AudioSR / NVEncC 等）产生的一切后果，包括但不限于：\n" +
        "   处理结果错误、文件损坏或丢失、硬件故障或损坏、系统崩溃或不稳定、数据泄露、时间与经济损失，\n" +
        "   均由使用者自行承担，开发者概不负责。\n\n" +
        "3. 软件运行时会调用系统全部 CPU/GPU 资源，可能导致设备高负载、发热、降频甚至崩溃，请自行评估风险。\n\n" +
        "4. 输出的视频/音频内容之版权、合法性与用途由使用者自行负责，请勿用于任何非法用途或侵犯他人权益的场景。\n\n" +
        "5. 所调用的第三方组件受其各自许可证约束，许可与版权见下方「使用的开源项目」，\n" +
        "   使用前请自行查阅并遵守。\n\n" +
        "6. 开发者不承诺修复任何缺陷，不提供任何形式的售后服务与技术支持。\n\n" +
        "7. 使用本软件即表示已阅读并同意以上全部条款；不同意请立即停止使用并删除本软件。\n\n" +
        "========== 使用的开源项目 ==========\n\n" +
        "界面框架：WinUI 3 / Windows App SDK（MIT）、.NET 运行时（MIT）、CommunityToolkit.Mvvm（MIT）\n" +
        "系统信息：System.Management（MIT）、System.Diagnostics.PerformanceCounter（MIT）\n" +
        "数据连接：MySqlConnector（MIT，仅可选的匿名统计上报）\n" +
        "超分引擎：Real-ESRGAN（MIT）、Real-CUGAN（MIT）、RealSR（MIT）、SRMD（MIT）、waifu2x（MIT），\n" +
        "均基于 ncnn（BSD-3-Clause）+ Vulkan 推理\n" +
        "补帧引擎：RIFE / rife-ncnn-vulkan（MIT）、Practical-RIFE（MIT）、DRBA（MIT）、GMFSS（上游未附许可文件）、\n" +
        "GIMM-VFI（S-Lab License 1.0，仅限非商业用途）、softmax-splatting 算子（仅限学术用途）\n" +
        "音频超分：AudioSR（MIT）、AudioSR ONNX 权重（MIT）、ONNX Runtime + DirectML（MIT）、\n" +
        "CUDA / cuDNN（NVIDIA 专有许可）\n" +
        "HDR 重建：HDRTVNet++（MIT License，Copyright © 2023 Hoven Li），SDR→HDR 的 AGCM+LE ONNX 权重\n" +
        "运行环境：Python（PSF）、PyTorch（BSD-3-Clause）、CuPy（MIT）、NumPy / SciPy（BSD-3-Clause）、\n" +
        "OpenCV（Apache-2.0）、timm（Apache-2.0）、WAFT（BSD-3-Clause，随包附带源码）、\n" +
        "omegaconf / einops / loguru / yacs / easydict / tqdm / tensorboard / sympy / mpmath（MIT / Apache-2.0 / BSD-3-Clause）\n" +
        "模型分发：Hugging Face Hub / huggingface_hub（Apache-2.0，部分模型权重的下载与缓存）\n" +
        "多媒体：FFmpeg（GPL v3，含 libx264 / libx265 / libvpx / libaom）、NVEncC（MIT）\n" +
        "转场检测：PySceneDetect（BSD-3-Clause）\n" +
        "界面字体：HarmonyOS Sans SC（Regular / Medium / Bold 三个字面，Huawei Device Co., Ltd.，HarmonyOS Sans 字体许可）；\n" +
        "Segoe UI、Segoe Fluent Icons / Segoe MDL2 Assets、Consolas（微软，随 Windows 提供，不随包分发）\n\n" +
        "以上为摘要，完整清单、版本与许可原文见程序目录《Easy4K 软件安装声明》与各组件随附的 LICENSE 文件。\n\n" +
        "========== 自主研发项目 ==========\n\n" +
        "Easy4K 客户端与界面、超分 / 补帧 / 音频各阶段调度流水线\n" +
        "SFDP 帧去重算法（像素差与分块局部检查 / dHash / QR 分解 / Farnebäck 稠密光流四阶级联判决）\n" +
        "Siamese NET AI 孪生网络及其 FP16 / FP32 ONNX 权重（CC BY-NC 4.0）\n\n" +
        "========== 版权信息 ==========\n\n" +
        $"Copyright © 2025-{DateTime.Now.Year} Wells,Jiang. All rights reserved.\n" +
        "Easy4K 源代码依据 GPL-3.0 发布。\n" +
        "Easy4K 名称、图标及 SFDP 帧去重算法的版权归 Wells,Jiang 所有；Siamese NET AI 模型依据 CC BY-NC 4.0 开源；第三方组件依各自许可使用。\n" +
        "项目主页：https://github.com/Baka-Sky/Easy4K\n" +
        "模型主页：https://huggingface.co/Sudabaka/SFDP-Siamese-NET-AI";

    /// <summary>ContentDialog 模板里的标题(CONTENT 也是)用编译期 StaticResource 的
    /// ContentControlThemeFontFamily，App 级资源覆盖不到；标题改成显式指定内嵌字体的 TextBlock，
    /// 保证弹窗标题也是鸿蒙字体。</summary>
    private static TextBlock DialogTitle(string text) => new()
    {
        Text = text,
        FontFamily = Application.Current.Resources["AppFontFamily"] as FontFamily
    };

    public async Task ShowInfoDialogAsync(string title, string content)
    {
        var dlg = new ContentDialog
        {
            Title = DialogTitle(title),
            // 长文本（如环境/显卡检测结果、帮助、关于）用可滚动区域展示；
            // 字体走全局内嵌字体，与其它弹窗保持一致（原先是 Consolas 等宽，中文会回退成系统字体）
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                Content = new TextBlock
                {
                    Text = content,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    FontSize = 13
                }
            },
            CloseButtonText = "关闭",
            XamlRoot = RootFrame.XamlRoot
        };
        await dlg.ShowLocalizedAsync();
    }

    /// <summary>系统标题栏按钮（— □ ✕）不跟随应用的 ElementTheme，必须按当前实际主题手动上色，
    /// 否则浅色主题下按钮还是白的、看不见，深色主题下又可能出现白底方块。</summary>
    private void UpdateTitleBarColors()
    {
        try
        {
            var bar = AppWindow.TitleBar;
            var dark = RootLayout.ActualTheme == ElementTheme.Dark;
            var fg = dark
                ? Windows.UI.Color.FromArgb(255, 255, 255, 255)
                : Windows.UI.Color.FromArgb(255, 0, 0, 0);

            bar.ButtonForegroundColor = fg;
            bar.ButtonHoverForegroundColor = fg;
            bar.ButtonPressedForegroundColor = fg;
            bar.ButtonInactiveForegroundColor = dark
                ? Windows.UI.Color.FromArgb(255, 160, 160, 160)
                : Windows.UI.Color.FromArgb(255, 100, 100, 100);
            bar.ButtonHoverBackgroundColor = dark
                ? Windows.UI.Color.FromArgb(40, 255, 255, 255)
                : Windows.UI.Color.FromArgb(24, 0, 0, 0);
            bar.ButtonPressedBackgroundColor = dark
                ? Windows.UI.Color.FromArgb(64, 255, 255, 255)
                : Windows.UI.Color.FromArgb(40, 0, 0, 0);
        }
        catch { /* 旧版 Windows 不支持自定义标题栏颜色 */ }
    }

    /// <summary>把自绘标题栏的高度对齐到系统标题栏的真实高度。
    /// Windows 10 不支持 Tall，实际只有 32，若仍按 48 布局，徽标和标题会被顶到偏下的位置，
    /// 看起来就是"标题、徽标跟最小化/关闭按钮没齐平"。徽标尺寸也按高度缩放，保持上下留白一致。</summary>
    private void SyncTitleBarMetrics()
    {
        try
        {
            var raw = AppWindow.TitleBar.Height;
            if (raw <= 0) return;

            // RDP 切换分辨率/DPI 后，系统可能返回物理像素而不是 DIP；
            // 直接赋给 XAML 会被再缩放一次，标题栏就会变得巨大。这里换算后夹到合理范围。
            var scale = RootLayout.XamlRoot?.RasterizationScale ?? 1.0;
            double height = raw;
            if (scale > 1.0 && raw > 60) height = raw / scale;
            height = Math.Clamp(height, 32.0, 56.0);

            AppTitleBar.Height = height;
            var icon = height >= 44 ? 24 : 20;
            TitleBarIcon.Width = icon;
            TitleBarIcon.Height = icon;

            // 标题栏高度变了，内容区可用高度也要重算（标题栏不参与界面缩放）
            UpdateZoomLayout();
        }
        catch { /* 取不到标题栏高度时保持 XAML 里的默认值 */ }
    }

    private bool _debugOverlayWired;

    /// <summary>「关闭测试模式」标签只出现在已开启测试模式的发行版；开发版默认全功能，不显示。</summary>
    private void UpdateTestModeNavItem()
        => ExitTestModeNavItem.Visibility = App.IsDeveloperOrTestMode && !App.IsDeveloperBuild
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>开发或测试模式下显示调试信息与指针所指控件名；关闭测试模式时立即隐藏。</summary>
    private void InitDebugOverlay()
    {
        UpdateTestModeNavItem();
        if (!App.IsDeveloperOrTestMode)
        {
            DebugHoverText.Text = "";
            DebugHoverText.Visibility = Visibility.Collapsed;
            DebugInfoText.Visibility = Visibility.Collapsed;
            CompositionTarget.Rendering -= OnDebugRendering;
            return;
        }
        DebugHoverText.Visibility = Visibility.Visible;
        DebugInfoText.Visibility = Visibility.Visible;
        if (_debugOverlayWired)
        {
            RefreshDebugInfo();
            return;
        }
        _debugOverlayWired = true;

        // UI 刷新时间：界面（运行中的这棵树）最后一次动的时刻，
        // 任何操作（点击/滚轮/按键/拖动）、切页、切主题、重绘都会刷新
        RefreshDebugInfo();

        RootLayout.PointerMoved += OnDebugPointerMoved;
        RootLayout.PointerExited += (_, _) => DebugHoverText.Text = "";

        // 「任何操作都算」：输入事件直接打点（handledEventsToo=true，被内层控件吃掉的也算）
        RootLayout.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) => MarkUiUpdated()), true);
        RootLayout.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler((_, _) => MarkUiUpdated()), true);
        RootLayout.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler((_, _) => MarkUiUpdated()), true);
        RootLayout.AddHandler(UIElement.KeyDownEvent,
            new KeyEventHandler((_, _) => MarkUiUpdated()), true);

        // 界面自己在动（进度条、动画、页面切换）也由渲染帧兜底
        CompositionTarget.Rendering += OnDebugRendering;

        // 只认本窗口：窗口失活（切到别的程序）期间不再统计，切回来也不算"界面刷新"
        Activated += (_, e) => _isActivated = e.WindowActivationState != WindowActivationState.Deactivated;
    }

    /// <summary>界面最后一次动的时刻（运行期，不是源文件时间）</summary>
    private DateTime _uiUpdateAt = DateTime.Now;

    /// <summary>上一次真正写过左下角文本的时刻（用于节流与自激抑制）</summary>
    private DateTime _lastDebugTextAt = DateTime.MinValue;

    /// <summary>Easy4K 窗口当前是否处于激活状态</summary>
    private bool _isActivated = true;

    /// <summary>界面有任何动作/刷新时调用，更新左下角时间。</summary>
    private void MarkUiUpdated()
    {
        _uiUpdateAt = DateTime.Now;
        RefreshDebugInfo();
    }

    /// <summary>渲染帧回调：界面真有变化才打点；写文本自身产生的帧要忽略，否则会自己刷自己。</summary>
    private void OnDebugRendering(object? sender, object e)
    {
        try
        {
            // 只统计 Easy4K 自己的界面，窗口失活时不打点
            if (!_isActivated) return;
            if (!AppWindow.IsVisible) return;

            // 刚写过文本 → 紧随其后的几帧是这次写入引起的，跳过
            if ((DateTime.Now - _lastDebugTextAt).TotalMilliseconds < 400) return;
            MarkUiUpdated();
        }
        catch
        {
            // 关窗/自动测试子进程退出期间 AppWindow 可能已释放，这里不能抛（会刷爆 crash.log）
        }
    }

    private void RefreshDebugInfo()
    {
        // 节流：400ms 内不重复改文本，否则渲染帧回调会把自己卷成每帧重绘
        if ((DateTime.Now - _lastDebugTextAt).TotalMilliseconds < 400) return;
        _lastDebugTextAt = DateTime.Now;

        var buildTime = "unknown";
        try { buildTime = File.GetLastWriteTime(typeof(App).Assembly.Location).ToString("yyyy:MM:dd:HH:mm:ss"); }
        catch { }

        DebugInfoText.Text =
            "Run -> Easy4K Devcode:Hikari Future -> Easy4K Devcode:Imagination" +
            $"    UI Update on {_uiUpdateAt:yyyy:MM:dd:HH:mm:ss}\n" +
            $"BuildTime {buildTime} Do not distribute";
    }

    /// <summary>把指针下最上层的元素往上找一层带 x:Name 的控件，显示「类型 · 名称」。</summary>
    private void OnDebugPointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!App.IsDeveloperOrTestMode) return;
        try
        {
            var p = e.GetCurrentPoint(null).Position;
            var hit = VisualTreeHelper
                .FindElementsInHostCoordinates(new Windows.Foundation.Point(p.X, p.Y), RootLayout)
                .FirstOrDefault();
            if (hit is null) return;

            var text = DescribeElement(hit);
            if (DebugHoverText.Text != text) DebugHoverText.Text = text;
        }
        catch { /* 指针位置异常时忽略 */ }
    }

    private static string DescribeElement(DependencyObject element)
    {
        // 格式「类别: 名字」：有 x:Name 就用 x:Name；XAML 里没写名字的按钮/文本
        // 用它们自己的可见文字（Content / Text）代替，实在没有就只显示类别。
        var typeName = element.GetType().Name;

        if (element is FrameworkElement { Name.Length: > 0 } named)
            return $"{typeName}: {named.Name}";

        var label = element switch
        {
            ContentControl { Content: string content } when content.Length > 0 => $"\"{content}\"",
            TextBlock { Text.Length: > 0 } text => $"\"{text.Text}\"",
            ContentControl { Content: UIElement child } => child.GetType().Name,
            _ => null
        };

        if (label is null && element is FrameworkElement fe)
        {
            var tip = ToolTipService.GetToolTip(fe) as string;
            if (!string.IsNullOrEmpty(tip)) label = $"(提示) \"{tip}\"";
        }

        return label is null ? typeName : $"{typeName}: {label}";
    }

    /// <summary>把主题同时落到窗口根内容、根布局与 Frame。
    /// ContentDialog / ComboBox 弹出层挂在 XamlRoot 上，只继承 XamlRoot 根元素（ZoomHost）的主题；
    /// 只设置 RootLayout 时，切换主题后这些弹出层里的文字颜色不会跟着变。</summary>
    private void ApplyRequestedTheme(ElementTheme theme)
    {
        ZoomHost.RequestedTheme = theme;
        RootLayout.RequestedTheme = theme;
        RootFrame.RequestedTheme = theme;
    }

    /// <summary>普通主题显示窗口底色层，亚克力/图片主题隐藏（露出背景材质）。
    /// 底色本身是 XAML 里的 {ThemeResource ApplicationPageBackgroundThemeBrush}：
    /// 用 ThemeResource 才能跟随系统主题实时变（浅色/深色切换无需重启），
    /// 代码里塞一个静态 SolidColorBrush 反而会把"跟随系统"钉死成启动时的那个颜色。</summary>
    private void ShowThemeBackdrop(bool show) =>
        ThemeBackdrop.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>普通主题：移除亚克力材质，恢复纯色主题背景，并持久化主题选择。</summary>
    private void SetTheme(ElementTheme theme)
    {
        SystemBackdrop = null; // 亚克力是独立主题选项，切回普通主题时移除
        HideBackdropLayers();  // 图片背景层只在图片主题显示
        SetNavPaneTransparent(false);
        // 主题必须同时落在窗口根内容上：RootFrame 只管页面内容，NavigationView / 标题栏在它外面，
        // 只设 RootFrame 会出现"浅色内容 + 深色导航栏/黑底"的严重错色；
        // 而 ContentDialog / Popup 这些弹出层只认 XamlRoot 根元素（ZoomHost）的主题，
        // 不设 ZoomHost 时切换主题后弹窗里的文字颜色不会跟着变。
        ApplyRequestedTheme(theme);
        ShowThemeBackdrop(true);
        SetGlassCards(theme == ElementTheme.Default); // 浅色/深色用不透明卡片保证文字清晰，跟随系统算玻璃主题
        Vm.SetThemeMode(theme switch
        {
            ElementTheme.Light => "light",
            ElementTheme.Dark => "dark",
            _ => "system"
        });
        Vm.Logger.Info($"主题切换为: {theme}");
        if (App.IsDeveloperOrTestMode) MarkUiUpdated();
    }

    /// <summary>亚克力主题：半透明毛玻璃背景，颜色/透明度跟随系统主题，并持久化主题选择。</summary>
    private void SetAcrylicTheme()
    {
        _acrylic ??= new DesktopAcrylicBackdrop();
        SystemBackdrop = _acrylic;
        HideBackdropLayers();
        SetNavPaneTransparent(true);
        // 亚克力颜色跟随系统主题，内容也切回跟随系统保持一致
        ApplyRequestedTheme(ElementTheme.Default);
        ShowThemeBackdrop(false);   // 隐藏底色层，露出亚克力
        SetGlassCards(true);        // 亚克力主题：卡片半透明，透出毛玻璃
        Vm.SetThemeMode("acrylic");
        // 系统关闭"透明度效果"时所有亚克力/云母材质都会回退为纯色背景
        if (!new Windows.UI.ViewManagement.UISettings().AdvancedEffectsEnabled)
            Vm.Logger.Warn("系统已关闭「透明度效果」，亚克力回退为纯色背景。请到 设置→个性化→颜色→透明度效果 开启后重新选择亚克力。");
        Vm.Logger.Info("主题切换为: 亚克力");
    }

    /// <summary>图片背景主题：在亚克力之上再铺一层背景图，图片上覆盖应用内亚克力（模糊+着色）。
    /// 内容固定用深色主题，保证图片再怎么亮，卡片与文字都有足够对比度。</summary>
    private void SetImageBackdropTheme()
    {
        // 未选图时整窗只剩这层系统亚克力，不会出现"空背景"
        _acrylic ??= new DesktopAcrylicBackdrop();
        SystemBackdrop = _acrylic;
        // 先设透明资源、再切主题：主题切换会让模板重新解析 ThemeResource，
        // 顺序反了就会解析到旧的灰底，内容区留下一块灰面板
        SetNavPaneTransparent(true); // 去掉 NavigationView 自带的内容层灰色底，否则导航栏下方会多出一块灰面板
        ApplyRequestedTheme(ElementTheme.Dark); // 图片主题固定深色，避免亮图下白字看不清
        ShowThemeBackdrop(false);   // 图片/亚克力层要在根布局之下才看得见
        SetGlassCards(true);        // 图片主题：卡片半透明，图片与亚克力遮罩透出来
        Vm.SetThemeMode("image");
        ApplyBackdropOpacity();
        ApplyBackdropImage();
        Vm.Logger.Info(string.IsNullOrWhiteSpace(Vm.BackgroundImage)
            ? "主题切换为: 图片背景（尚未选择背景图，当前等同亚克力）"
            : $"主题切换为: 图片背景（{Vm.BackgroundImage}）");
    }

    /// <summary>刷新背景图层：图片存在才显示图片（不存在则只有亚克力遮罩），遮罩始终显示保证文字可读。
    /// 路径是边输入边同步的，读不到就当没选图，不刷日志。</summary>
    private void ApplyBackdropImage()
    {
        var path = Vm.BackgroundImage;
        var loaded = false;
        if (!string.IsNullOrWhiteSpace(path) && System.IO.File.Exists(path))
        {
            try
            {
                BackdropImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path));
                loaded = true;
            }
            catch (Exception ex)
            {
                Vm.Logger.Warn($"背景图片加载失败: {ex.Message}");
            }
        }

        BackdropImage.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
        BackdropOverlay.Visibility = Visibility.Visible;
    }

    private bool _transparentNavPane;

    /// <summary>亚克力和图片主题清除导航内容层底色，普通主题恢复默认背景。</summary>
    private void SetNavPaneTransparent(bool on)
    {
        _transparentNavPane = on;
        if (on) RootNav.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        else RootNav.ClearValue(Control.BackgroundProperty);

        string[] keys =
        {
            "NavigationViewContentBackground",
            "NavigationViewTopPaneBackground",
            "NavigationViewDefaultPaneBackground",
            "NavigationViewExpandedPaneBackground",
            "NavigationViewContentGridBorderThickness"
        };
        foreach (var key in keys)
        {
            if (on) RootNav.Resources[key] = key.EndsWith("Thickness", StringComparison.Ordinal)
                ? new Thickness(0)
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            else RootNav.Resources.Remove(key);
        }

        // 运行期切主题时，模板里已经解析过的 ThemeResource 不会因为往 Resources 里补键就重新求值，
        // 内容区仍保留那层半透明灰（LayerFillColorDefaultBrush）。这里从内容页往上，
        // 把 NavigationView 内部内容层的背景直接压成透明；离开图片主题时清掉本地值恢复模板笔刷。
        DependencyObject? cur = RootFrame;
        while (cur is not null && !ReferenceEquals(cur, RootNav))
        {
            if (cur is FrameworkElement fe)
            {
                if (on) SetTransparentBackground(fe);
                else ClearBackground(fe);
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
    }

    private static void SetTransparentBackground(FrameworkElement element)
    {
        var brush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        switch (element)
        {
            case Panel panel: panel.Background = brush; break;
            case Border border: border.Background = brush; break;
            case ContentPresenter presenter: presenter.Background = brush; break;
            case Control control: control.Background = brush; break;
        }
    }

    private static void ClearBackground(FrameworkElement element)
    {
        switch (element)
        {
            case Panel panel: panel.ClearValue(Panel.BackgroundProperty); break;
            case Border border: border.ClearValue(Border.BackgroundProperty); break;
            case ContentPresenter presenter: presenter.ClearValue(ContentPresenter.BackgroundProperty); break;
            case Control control: control.ClearValue(Control.BackgroundProperty); break;
        }
    }

    /// <summary>把"亚克力浓度"拖动条的值（0-100）应用到覆盖层的 AcrylicBrush：
    /// TintOpacity = 浓度，FallbackColor 用同浓度 alpha（系统关闭透明度效果时按纯色半透明着色）。</summary>
    private void ApplyBackdropOpacity()
    {
        if (BackdropOverlay.Background is not AcrylicBrush brush) return;
        var percent = Math.Clamp(Vm.BackdropAcrylicPercent, 0, 100);
        brush.TintOpacity = percent / 100.0;
        brush.FallbackColor = Windows.UI.Color.FromArgb((byte)(percent * 255 / 100), 0x1C, 0x1C, 0x1C);
    }

    /// <summary>隐藏图片背景层（切到其它主题时调用）。</summary>
    private void HideBackdropLayers()
    {
        BackdropImage.Visibility = Visibility.Collapsed;
        BackdropOverlay.Visibility = Visibility.Collapsed;
    }

    // ===================== 玻璃主题的卡片底色 =====================

    /// <summary>浅色玻璃卡片：40% 白（亚克力/图片/跟随系统下透出背景材质）</summary>
    private static readonly SolidColorBrush GlassCardLightBrush =
        new(Windows.UI.Color.FromArgb(0x66, 0xF5, 0xF5, 0xF5));

    /// <summary>深色玻璃卡片：40% 深灰</summary>
    private static readonly SolidColorBrush GlassCardDarkBrush =
        new(Windows.UI.Color.FromArgb(0x66, 0x2A, 0x2A, 0x2A));

    /// <summary>当前是否处于玻璃主题（卡片半透明）</summary>
    private bool _glassCards;

    /// <summary>按主题决定卡片底色：玻璃主题用半透明（透出亚克力/图片），
    /// 普通浅色/深色保持不透明（卡片内文字才能拿到 ClearType）。</summary>
    private void SetGlassCards(bool on)
    {
        _glassCards = on;
        RefreshCardGlass();
    }

    /// <summary>把当前页面的卡片（CardBorder 样式，Tag=Card）刷成玻璃或不透明。
    /// 卡片底色写在 Page 资源的样式里，运行期换主题时 ThemeResource 已经解析过，
    /// 这里直接落本地值；离开玻璃主题时清掉本地值恢复样式里的不透明画笔。</summary>
    private void RefreshCardGlass()
    {
        // 启动时导航模板尚未加载，页面加载后补清一次内容层背景。
        if (_transparentNavPane) SetNavPaneTransparent(true);
        if (RootFrame.Content is not DependencyObject page) return;
        var dark = RootLayout.ActualTheme == ElementTheme.Dark;
        ApplyCardGlass(page, dark);
    }

    private void ApplyCardGlass(DependencyObject node, bool dark)
    {
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is Border { Tag: "Card" } card)
            {
                if (_glassCards) card.Background = dark ? GlassCardDarkBrush : GlassCardLightBrush;
                else card.ClearValue(Border.BackgroundProperty);
            }
            ApplyCardGlass(child, dark);
        }
    }

    // ===================== 版本检查 / 更新提示（微软商店） =====================

    /// <summary>Easy4K 在微软商店的商品 ID（用于打开商店详情页）。</summary>
    private const string StoreProductId = "9N67FBZQ4SGD";

    /// <summary>商店商品接口：返回商品详情，其中 Payload.Notes 就是「此版本的新增功能」。</summary>
    private const string StoreProductUrl =
        "https://storeedgefd.dsx.mp.microsoft.com/v9.0/products/" + StoreProductId +
        "?market=CN&locale=zh-CN&deviceFamily=Windows.Desktop";

    /// <summary>启动后异步检查微软商店更新：商店里已有新版本时弹窗提示，确认后跳转商店。
    /// 只有带包标识（从商店安装 / MSIX 安装）时商店接口可用；开发用的未打包版本直接跳过。
    /// 调试可用环境变量 EASY4K_FAKE_STORE_VERSION 伪装一个商店版本，直接验证更新弹窗。</summary>
    private async Task CheckStoreUpdateAsync()
    {
        try
        {
            // 自测/自动化模式不弹更新提示，避免弹窗卡住自动化流程
            if (Environment.GetCommandLineArgs().Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
                return;

            // 调试伪装：未打包的开发版没有包标识、商店接口用不了，
            // 这里按环境变量给一个"商店版本"，仅用于验证更新提示的界面与跳转。
            var fake = Environment.GetEnvironmentVariable("EASY4K_FAKE_STORE_VERSION");
            if (!string.IsNullOrWhiteSpace(fake))
            {
                if (TryParseVersion(fake, out var fakeVersion) &&
                    TryParseVersion(Vm.Version, out var localVersion) &&
                    fakeVersion > localVersion)
                {
                    await ShowStoreUpdateDialogAsync(null, localVersion, fakeVersion);
                }
                return;
            }

            if (!TryGetInstalledVersion(out var installed))
            {
                Vm.Logger.Info("未打包运行（无包标识），跳过微软商店更新检查");
                return;
            }

            var context = Windows.Services.Store.StoreContext.GetDefault();
            var updates = await context.GetAppAndOptionalStorePackageUpdatesAsync();
            if (updates.Count == 0)
            {
                Vm.Logger.Info("微软商店：当前已是最新版本");
                return;
            }

            var package = updates[0].Package.Id.Version;
            var available = new Version(package.Major, package.Minor, package.Build, package.Revision);
            // 商店回退/同版本（例如已装 2.1.3、商店最新 2.1.2）不提示，避免"越更新越旧"
            if (available <= installed)
            {
                Vm.Logger.Info($"微软商店版本 {available} 不高于当前安装版本 {installed}，不提示更新");
                return;
            }
            await ShowStoreUpdateDialogAsync(context, installed, available);
        }
        catch (Exception ex)
        {
            Vm.Logger.Warn($"检查微软商店更新失败: {ex.Message}");
        }
    }

    /// <summary>取当前已安装包的版本；未打包运行时没有包标识，返回 false。</summary>
    private static bool TryGetInstalledVersion(out Version version)
    {
        try
        {
            var v = Windows.ApplicationModel.Package.Current.Id.Version;
            version = new Version(v.Major, v.Minor, v.Build, v.Revision);
            return true;
        }
        catch
        {
            version = new Version(0, 0);
            return false;
        }
    }

    /// <summary>宽松解析版本号：允许只写主版本（如 "1" → 1.0），其余不足两位时补 .0。</summary>
    private static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = text.Trim();
        if (!normalized.Contains('.')) normalized += ".0";
        return Version.TryParse(normalized, out version);
    }

    /// <summary>从微软商店商品接口取「此版本的新增功能」（Payload.Notes 第一段）。失败返回 null。</summary>
    private static async Task<string?> FetchStoreReleaseNotesAsync()
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            await using var stream = await client.GetStreamAsync(StoreProductUrl);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("Payload", out var payload) ||
                !payload.TryGetProperty("Notes", out var notes) ||
                notes.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var item in notes.EnumerateArray())
            {
                var text = item.GetString();
                if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
            }
        }
        catch { /* 取不到更新内容时只显示版本号，不阻塞更新提示 */ }
        return null;
    }

    /// <summary>商店有新版本时的提示：给出该版本的更新内容，确认后打开本应用的商店页面。</summary>
    private async Task ShowStoreUpdateDialogAsync(
        Windows.Services.Store.StoreContext? context, Version installed, Version available)
    {
        // 构造期就开始检查时界面可能还没挂到 XamlRoot 上，等根布局加载完再弹
        if (RootFrame.XamlRoot is null)
        {
            var ready = new TaskCompletionSource();
            void OnLoaded(object sender, RoutedEventArgs e)
            {
                RootFrame.Loaded -= OnLoaded;
                ready.TrySetResult();
            }
            RootFrame.Loaded += OnLoaded;
            await ready.Task;
        }

        var notes = await FetchStoreReleaseNotesAsync();
        // 商店的更新内容自带一行「Easy4K x.y.z 更新日志」，版本号上方已经有了，去掉这行更干净
        if (notes is not null)
        {
            var firstBreak = notes.IndexOf('\n');
            if (firstBreak > 0 && notes[..firstBreak].Contains("更新日志"))
                notes = notes[(firstBreak + 1)..].TrimStart();
        }

        var notesBlock = new ScrollViewer
        {
            MaxHeight = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(notes) ? "（暂时无法获取更新内容，可前往微软商店查看）" : notes,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontSize = 13
            }
        };

        var dlg = new ContentDialog
        {
            Title = "发现新版本",
            Content = new StackPanel
            {
                Spacing = 8,
                MinWidth = 760,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"当前版本: v{installed.Major}.{installed.Minor}.{installed.Build}    商店版本: v{available.Major}.{available.Minor}.{available.Build}",
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = "此版本的更新如下:",
                        FontSize = 13,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                    },
                    notesBlock
                }
            },
            PrimaryButtonText = "前往微软商店",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootFrame.XamlRoot
        };
        // 默认弹窗最大宽度只有 548，撑成横向长条才放得下更新内容
        dlg.Resources["ContentDialogMaxWidth"] = 860.0;
        dlg.Resources["ContentDialogMinWidth"] = 760.0;

        if (await dlg.ShowLocalizedAsync() != ContentDialogResult.Primary) return;

        var storeId = StoreProductId;
        if (context is not null)
        {
            try
            {
                var product = await context.GetStoreProductForCurrentAppAsync();
                if (!string.IsNullOrWhiteSpace(product.Product?.StoreId))
                    storeId = product.Product.StoreId;
            }
            catch { /* 取不到商品 ID 时用内置 ID */ }
        }
        var uri = new Uri($"ms-windows-store://pdp/?productid={storeId}");

        try
        {
            if (!await Windows.System.Launcher.LaunchUriAsync(uri))
                Vm.Logger.Warn("打开微软商店失败：系统未处理商店链接");
        }
        catch (Exception ex)
        {
            Vm.Logger.Warn($"打开微软商店失败: {ex.Message}");
        }
    }
}

internal static class NativeMethods
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern int GetDpiForWindow(System.IntPtr hwnd);
}

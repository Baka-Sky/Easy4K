using System.Diagnostics;
using System.IO;
using Easy4K.Models;
using Easy4K.LuminolEngine;
using Easy4K.ViewModels;
using Microsoft.UI.Xaml;

namespace Easy4K;

/// <summary>应用程序入口。在此装配所有服务并创建主窗口。</summary>
public partial class App : Application
{
    private Window? _window;
    private static AppSettings? _settings;
    private static SettingsService _settingsService = null!;
    private static ToolPathConfig _toolPathConfig = null!;

#if DEBUG
    internal static bool IsDeveloperBuild => true;
#else
    internal static bool IsDeveloperBuild => false;
#endif
    public static bool IsDeveloperOrTestMode => IsDeveloperBuild || _settings?.TestModeEnabled == true;
    public static event Action? DeveloperOrTestModeChanged;

    internal static bool TryEnableTestMode()
    {
        if (IsDeveloperOrTestMode) return true;
        if (_settings is null) return false;

        _settings.TestModeEnabled = true;
        if (!_settingsService.TrySave(_settings, _toolPathConfig))
        {
            _settings.TestModeEnabled = false;
            return false;
        }

        Services.Logger.Info("已启用测试模式");
        DeveloperOrTestModeChanged?.Invoke();
        return true;
    }

    internal static bool TryDisableTestMode()
    {
        if (IsDeveloperBuild || _settings?.TestModeEnabled != true) return false;

        _settings.TestModeEnabled = false;
        if (!_settingsService.TrySave(_settings, _toolPathConfig))
        {
            _settings.TestModeEnabled = true;
            return false;
        }

        Services.Logger.Info("已关闭测试模式");
        DeveloperOrTestModeChanged?.Invoke();
        return true;
    }

    /// <summary>调试开关（--hold-splash）：自检完成后停留在启动画面，不进入主界面，方便查看启动图效果。</summary>
    private static bool HoldSplashForTesting;

    // 简易服务定位器：MainPage 通过 App.Services 访问 ViewModel
    public static MainViewModel Services { get; private set; } = null!;
    public static MainWindow MainWindow { get; private set; } = null!;

    /// <summary>启动崩溃日志路径（可写根目录：便携版为 exe 旁，MSIX 安装版为 %LOCALAPPDATA%\Easy4K）</summary>
    public static string CrashLogPath => Path.Combine(AppPaths.WritableRoot, "crash.log");

    public App()
    {
        // 先装最基础的兜底：AppDomain 级未处理异常落盘
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            File.AppendAllText(CrashLogPath, $"[AppDomain UnhandledException @ {DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{e.ExceptionObject}\n\n");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        { File.AppendAllText(CrashLogPath, $"[TaskScheduler Unobserved @ {DateTime.Now}]\n{e.Exception}\n\n"); e.SetObserved(); };

        try
        {
            InitializeComponent();
        }
        catch (Exception ex)
        {
            File.AppendAllText(CrashLogPath, $"[InitializeComponent @ {DateTime.Now}]\n{ex}\n\n");
            throw;
        }

        // InitializeComponent 之后再订阅 WinUI XAML 层的未处理异常
        Microsoft.UI.Xaml.Application.Current.UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(CrashLogPath, $"[Xaml Unhandled @ {DateTime.Now}]\n{e.Exception}\n\n"); } catch { }
            e.Handled = true;
        };

        // x:Bind 绑定失败追踪（Debug 构建下提供精确绑定信息，用于定位"找不到元素"类崩溃）
        var dbg = Microsoft.UI.Xaml.Application.Current.DebugSettings;
        dbg.IsBindingTracingEnabled = true;
        dbg.BindingFailed += (_, e) =>
        {
            try { File.AppendAllText(CrashLogPath, $"[BindingFailed @ {DateTime.Now}] {e.Message}\n\n"); } catch { }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            LaunchInternal();
        }
        catch (Exception ex)
        {
            File.AppendAllText(CrashLogPath, $"[OnLaunched @ {DateTime.Now}]\n{ex}\n\n");
            // 启动期失败也尝试显示一个简易错误对话框（无 XAML 依赖）
            try { Microsoft.UI.Xaml.Controls.ContentDialog? _ = null; } catch { }
        }
    }

    private void LaunchInternal()
    {
        // 测试开关：--force-dlss 允许在 A 卡上走 DLSS 流程，验证命令构造与真实失败信息
        ProcessingOrchestrator.ForceDlssForTesting = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--force-dlss", StringComparison.OrdinalIgnoreCase));
        // 测试开关：--hold-splash 自检后停在启动画面，方便查看/截图启动图
        HoldSplashForTesting = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--hold-splash", StringComparison.OrdinalIgnoreCase));

        // 装配服务链
        var settingsSvc = new SettingsService();

        // 孤儿执行（Easy4K.exe --orphan-run <任务id>，由守护进程到点拉起）：
        // 必须在构建 ViewModel 之前处理——用任务里的选项快照替代 appsettings.json，
        // 并禁止任何回写，否则会把用户后来改过的设置覆盖掉。
        // Take 会顺手把任务从 orphans.json 移除：即使本次处理中途崩了也不会被守护进程反复重跑。
        var orphanTask = TakeOrphanTaskFromCli();

        var (app, toolCfg) = settingsSvc.Load();
        if (orphanTask is not null)
        {
            app = orphanTask.Settings;
            settingsSvc.SuppressWrites = true;
        }
        _settings = app;
        _settingsService = settingsSvc;
        _toolPathConfig = toolCfg;
        // 多语言入口暂时隐藏：固定简体中文（词表 Loc/strings.json 与 Loc 服务都保留，
        // 需要恢复"按配置切换语言"时把下面一行换回 Loc.Set(app.Language, notify: false) 即可）
        Loc.Set("zh-CN", notify: false);
        var tools = ToolPathResolver.Resolve(app, toolCfg);

        var logger = new Logger();
        var gpu = new GpuDetector();
        // TensorRT 需要 NVIDIA 显卡与驱动：非 N 卡机器上强制关闭并回写配置，
        // 否则自检会因 torch_tensorrt 导入失败（No NVIDIA driver）阻止启动
        if (app.UseTensorRt && !gpu.Detect().IsNvidia && orphanTask is null)
        {
            app.UseTensorRt = false;
            settingsSvc.Save(app, toolCfg);
        }
        var env = new EnvironmentDetector(tools, gpu);
        var videoDet = new VideoInfoDetector(tools);
        var runner = new ProcessRunner(logger);
        var orch = new ProcessingOrchestrator(runner, logger);

        Services = new MainViewModel(logger, settingsSvc, tools, env, videoDet, orch, runner, app, toolCfg);

        // 软件内自测命令行模式（不弹 OOBE、不自动跑处理前测试/自动测试）
        var cmdLine = Environment.GetCommandLineArgs();
        var selftestCli = false;
        var autoTestCli = false;
        var autoTestFull = false;
        var autoTestApi = false;
        string? apiCaseJson = null;
        var dedupOnly = false;
        var remoteCli = false;
        for (int i = 0; i < cmdLine.Length; i++)
        {
            // 远程控制直启: Easy4K.exe --remote（跳过 OOBE，直接进入等待客户端连接）
            if (cmdLine[i].Equals("--remote", StringComparison.OrdinalIgnoreCase))
            {
                remoteCli = true;
                continue;
            }

            if (cmdLine[i].Equals("--selftest", StringComparison.OrdinalIgnoreCase) && i + 2 < cmdLine.Length)
            {
                selftestCli = true;
                var video = cmdLine[i + 1];
                var report = cmdLine[i + 2];
                int stages = 15;
                if (i + 3 < cmdLine.Length && int.TryParse(cmdLine[i + 3], out var s))
                    stages = s;
                _ = RunSelfTestDelayedAsync(video, report, stages);
                break;
            }

            // 清理自测模式: Easy4K.exe --selftest-clean <tempDir> <reportPath>
            if (cmdLine[i].Equals("--selftest-clean", StringComparison.OrdinalIgnoreCase) && i + 2 < cmdLine.Length)
            {
                var dir = cmdLine[i + 1];
                var report = cmdLine[i + 2];
                _ = RunSelfCleanAsync(dir, report);
                break;
            }

            // GUI 全面自动测试: Easy4K.exe --autotest-all [full]（全模型×2；full 时全部模型×2~5 全矩阵）
            if (cmdLine[i].Equals("--autotest-all", StringComparison.OrdinalIgnoreCase))
            {
                autoTestCli = true;
                if (i + 1 < cmdLine.Length
                    && (cmdLine[i + 1].Equals("full", StringComparison.OrdinalIgnoreCase)
                        || cmdLine[i + 1].Equals("matrix", StringComparison.OrdinalIgnoreCase)))
                    autoTestFull = true;
                break;
            }

            // 单例 API 测试用例（子进程）：Easy4K.exe --api-case <用例json>
            // 与孤儿模式一致：单独进程里用 StartAsync() 跑一例，跑完写结果文件并退出
            if (cmdLine[i].Equals("--api-case", StringComparison.OrdinalIgnoreCase) && i + 1 < cmdLine.Length)
            {
                autoTestCli = true;
                autoTestApi = true;
                apiCaseJson = cmdLine[i + 1];
                break;
            }

            // API 模式全组合自动测试（父进程）：逐例拉起 --api-case 子进程，结束关闭再启动下一例
            // Easy4K.exe --autotest-api [full]
            if (cmdLine[i].Equals("--autotest-api", StringComparison.OrdinalIgnoreCase)
                || cmdLine[i].Equals("--autotest-headless", StringComparison.OrdinalIgnoreCase))
            {
                autoTestCli = true;
                autoTestApi = true;
                if (i + 1 < cmdLine.Length
                    && (cmdLine[i + 1].Equals("full", StringComparison.OrdinalIgnoreCase)
                        || cmdLine[i + 1].Equals("matrix", StringComparison.OrdinalIgnoreCase)))
                    autoTestFull = true;
                break;
            }

            // 帧去重专项测试: Easy4K.exe --dedup-test（不加载超分模型，补帧只用最轻 lite，几十秒跑完）
            if (cmdLine[i].Equals("--dedup-test", StringComparison.OrdinalIgnoreCase))
            {
                autoTestCli = true;
                dedupOnly = true;
                break;
            }
        }

        // ---- API 自动测试（孤儿模式那套：单独进程、单独目录、跑完关闭再起下一例）----
        // 父进程：不开主窗口，逐例拉起 --api-case 子进程
        if (autoTestApi && apiCaseJson is null)
        {
            _ = RunApiOrchestratorDelayedAsync(autoTestFull);
            return;
        }

        // 普通启动（非自测 / 自动测试 / 远程 / 孤儿）：先显示启动画面，检查必要组件后再进主界面
        if (!selftestCli && !autoTestCli && !remoteCli && orphanTask is null)
        {
            StartWithSplash(tools, app);
            return;
        }

        OpenMainWindow();

        // 子进程：只跑一例（窗口照常显示，方便观察），跑完写结果并退出
        if (apiCaseJson is not null)
        {
            _ = RunApiCaseDelayedAsync(apiCaseJson);
            return;
        }

        // 孤儿执行：界面起来后立刻按任务里的选项开跑，跑完自动退出进程
        if (orphanTask is not null)
            _ = RunOrphanTaskDelayedAsync(orphanTask);
        if (autoTestCli)
            _ = RunAutoTestDelayedAsync(autoTestFull, dedupOnly, autoTestApi);
        // 远程连接模式：--remote 命令行直启，或用户开了「每次启动自动进入远程连接模式」
        if (remoteCli || Services.AutoRemoteOnStartup)
            _ = MainWindow.StartRemoteControlAsync();
    }

    /// <summary>命令行里是否带 --orphan-run &lt;任务id&gt;。带的话取走该任务（并从队列移除）返回，否则返回 null。</summary>
    private static OrphanTask? TakeOrphanTaskFromCli()
    {
        var args = Environment.GetCommandLineArgs();
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--orphan-run", StringComparison.OrdinalIgnoreCase))
                return new OrphanTaskStore().Take(args[i + 1]);
        }
        return null;
    }

    /// <summary>延迟到主窗口/页面加载完成后再跑孤儿任务（等 UI 线程就绪，与自测同款）。</summary>
    private static async Task RunOrphanTaskDelayedAsync(OrphanTask task)
    {
        try
        {
            await Task.Delay(1500);
            await Services.RunOrphanTaskAsync(task);
        }
        catch (Exception ex)
        {
            File.AppendAllText(CrashLogPath, $"[OrphanRun @ {DateTime.Now}]\n{ex}\n\n");
            Environment.Exit(1); // 兜底：异常也不能让进程留在这里不退出
        }
    }

    /// <summary>创建并显示正式主窗口。
    /// 处理前测试不再在启动时执行：只在用户点击"开始处理"且未勾选"跳过测试"时，用 1 秒测试视频验证勾选流程。</summary>
    private void OpenMainWindow()
    {
        if (_window is MainWindow) return; // 已打开
        MainWindow = new MainWindow();
        _window = MainWindow;
        MainWindow.Activate();
    }

    // ===================== 启动画面 =====================

    /// <summary>显示启动画面并检查必要文件/模型：齐全 → 进主界面；缺失 → 主界面弹出警告。
    /// 检测很快时也至少停留 2 秒，避免"闪一下"。</summary>
    private async void StartWithSplash(ToolPaths tools, AppSettings app)
    {
        SplashWindow? splash = null;
        try
        {
            splash = new SplashWindow();
            _window = splash;
            splash.Activate();

            var sw = Stopwatch.StartNew();
            File.AppendAllText(CrashLogPath,
                $"[Startup @ {DateTime.Now:yyyy-MM-dd HH:mm:ss}] ToolsRoot={tools.ToolsRoot} " +
                $"FFmpeg={tools.FFmpegExe}({tools.FFmpegExists}) FFprobe={tools.FFprobeExe}({tools.FFprobeExists})\n");
            var problem = await Task.Run(() => CheckStartupAssets(tools, app));

            if (problem is not null)
            {
                // 必要文件缺失：不进入主界面，直接在启动画面上弹窗；关掉后退出程序
                await splash.ShowStartupProblemAsync(problem);
                Application.Current.Exit();
                return;
            }

            var remain = TimeSpan.FromSeconds(2) - sw.Elapsed;
            if (remain > TimeSpan.Zero) await Task.Delay(remain);

            // 调试：--hold-splash 时自检通过也停在启动画面，不打开主界面（点右上角 ✕ 退出）
            if (HoldSplashForTesting) return;

            OpenMainWindow();
            try { splash.Close(); } catch { }
            splash = null;
        }
        catch (Exception ex)
        {
            File.AppendAllText(CrashLogPath, $"[Splash @ {DateTime.Now}]\n{ex}\n\n");
            OpenMainWindow();
            try { splash?.Close(); } catch { }
        }
    }

    /// <summary>启动前检查必要组件与模型：齐全返回 null，否则返回缺失说明。</summary>
    private static string? CheckStartupAssets(ToolPaths tools, AppSettings app)
    {
        var missing = new List<string>();

        if (!tools.FFmpegExists) missing.Add($"FFmpeg（找不到 {tools.FFmpegExe}）");
        if (!tools.FFprobeExists) missing.Add($"FFprobe（找不到 {tools.FFprobeExe}）");
        if (!tools.RealEsrganExists) missing.Add("Real-ESRGAN 超分引擎");
        if (!tools.RifeExists) missing.Add("RIFE 补帧引擎");

        // FSR 3.1：exe + 三个官方运行库缺一不可，逐文件报出具体路径
        if (!File.Exists(tools.Fsr3UpscalerExe))
            missing.Add($"FSR 3.1：缺少 {tools.Fsr3UpscalerExe}");
        else
        {
            if (!File.Exists(tools.Fsr3LoaderDll))
                missing.Add($"FSR 3.1：缺少 {tools.Fsr3LoaderDll}");
            if (!File.Exists(tools.Fsr3UpscalerDll))
                missing.Add($"FSR 3.1：缺少 {tools.Fsr3UpscalerDll}");
            if (!File.Exists(tools.Fsr3FrameGenDll))
                missing.Add($"FSR 3.1：缺少 {tools.Fsr3FrameGenDll}");
        }

        // TensorRT 开启后必须能在 python-torch 里导入 torch-tensorrt；缺文件/缺包都不通过自检
        if (app.UseTensorRt)
        {
            if (!File.Exists(tools.TorchPythonExe))
                missing.Add($"TensorRT：缺少 {tools.TorchPythonExe}");
            else if (!File.Exists(tools.VfiDriverScript))
                missing.Add($"TensorRT：缺少 {tools.VfiDriverScript}");
            else if (!IsPythonModuleInstalled(tools, "torch"))
                missing.Add("TensorRT：Tools\\python-torch 中缺少 torch");
            else if (!IsPythonModuleInstalled(tools, "tensorrt"))
                missing.Add("TensorRT：Tools\\python-torch 中缺少 TensorRT 运行库（tensorrt）");
            else
            {
                var trtError = GetPythonModuleImportError(tools, "torch_tensorrt");
                if (trtError is not null)
                    missing.Add($"TensorRT：torch_tensorrt 导入失败：{trtError}");
            }
        }

        // 全部超分模型（模型 × 倍率）、全部补帧模型（含常用白名单）、SFDP 两个去重模型：
        // 缺任何一个都直接阻止进入，并逐项列出缺失的具体模型。
        missing.AddRange(EnvironmentDetector.MissingRequiredModels(tools));

        if (missing.Count == 0) return null;

        return "检测到以下必需文件/模型缺失（缺一个都无法启动）：\n\n"
             + string.Join("\n", missing.Select(m => "· " + m))
             + "\n\n请补齐 Tools 目录后重新启动 Easy4K。";
    }

    /// <summary>探测 python-torch 里是否安装了指定模块（自检用；最长等 30 秒）。</summary>
    private static bool IsPythonModuleInstalled(ToolPaths tools, string module)
        => GetPythonModuleImportError(tools, module) is null;

    /// <summary>尝试 import 指定模块；成功返回 null，失败返回最后一行错误（用于自检明确展示缺少什么）。</summary>
    private static string? GetPythonModuleImportError(ToolPaths tools, string module)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = tools.TorchPythonExe,
                Arguments = $"-c \"import {module}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return "无法启动 python";
            p.StandardOutput.ReadToEnd();
            var err = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(30000)) return "导入超时";
            if (p.ExitCode == 0) return null;
            var last = err.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                          .LastOrDefault()?.Trim();
            return string.IsNullOrEmpty(last) ? $"退出码 {p.ExitCode}" : last;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>API 自动测试父进程：逐例拉起 --api-case 子进程（跑完关闭再启动下一例），最后写桌面报告并退出。</summary>
    private static async Task RunApiOrchestratorDelayedAsync(bool fullMatrix)
    {
        try
        {
            await Task.Delay(1200);
            await Services.RunApiOrchestratorAsync(fullMatrix);
        }
        catch (Exception ex)
        {
            File.AppendAllText(CrashLogPath, $"[ApiOrchestrator @ {DateTime.Now}]\n{ex}\n\n");
        }
        finally
        {
            try { Application.Current.Exit(); } catch { }
        }
    }

    /// <summary>API 自动测试子进程：只跑一例（StartAsync 入口），写结果文件后退出进程。</summary>
    private static async Task RunApiCaseDelayedAsync(string caseJson)
    {
        try
        {
            await Task.Delay(1200);
            await Services.RunSingleApiCaseAsync(caseJson);
        }
        catch (Exception ex)
        {
            File.AppendAllText(CrashLogPath, $"[ApiCase @ {DateTime.Now}]\n{ex}\n\n");
        }
        finally
        {
            try { Application.Current.Exit(); } catch { }
        }
    }

    /// <summary>GUI 模式自动测试（--autotest-all / --dedup-test）：在同一个进程里逐例直接调 Orchestrator。</summary>
    private static async Task RunAutoTestDelayedAsync(bool fullMatrix, bool dedupOnly = false, bool apiMode = false)
    {
        try
        {
            await Task.Delay(1500);
            if (apiMode)
            {
                // 每例都走 StartAsync()（用户点「开始处理」的同一入口）；窗口保留可见，方便观察进度
                await Services.RunAutoTestViaStartAsyncAsync(fullMatrix, desktopReport: true);
            }
            else
            {
                await Services.RunAutoTestAllAsync(fullMatrix, dedupOnly, false);
            }
        }
        catch (Exception ex)
        {
            File.AppendAllText(CrashLogPath, $"[AutoTest @ {DateTime.Now}]\n{ex}\n\n");
        }
        finally
        {
            if (apiMode)
            {
                try { Application.Current.Exit(); } catch { }
            }
        }
    }

    /// <summary>自测清理：延迟执行清理逻辑，把结果写报告文件后退出。</summary>
    private static async Task RunSelfCleanAsync(string dir, string report)
    {
        try
        {
            await Task.Delay(1500);
            var result = await Services.CleanTempInAsync(dir);
            var gone = !Directory.Exists(dir) || !Directory.EnumerateFileSystemEntries(dir).Any();
            await File.WriteAllTextAsync(report,
                $"RESULT: {result}\r\nDIR_EMPTY_OR_GONE: {gone}\r\nDONE");
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(report, $"EXCEPTION: {ex}");
        }
        Application.Current.Exit();
    }

    /// <summary>延迟启动自测，等窗口/页面加载完成，确保 UI 线程就绪。</summary>
    private static async Task RunSelfTestDelayedAsync(string video, string report, int stages)
    {
        try
        {
            await Task.Delay(1500);
            await Services.RunSelfTestAsync(video, report, stages);
        }
        catch (Exception ex)
        {
            File.AppendAllText(CrashLogPath, $"[SelfTest @ {DateTime.Now}]\n{ex}\n\n");
        }
        finally
        {
            // 自测是自动化模式：报告写完即退出，方便远程循环回归测试
            try { Application.Current.Exit(); } catch { }
        }
    }
}


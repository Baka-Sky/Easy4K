using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Easy4K.LuminolEngine;
using Easy4K.Models;
using Easy4K.ViewModels;
using Easy4K.Imagination.Views;

namespace Easy4K.Imagination;

public partial class App : Application
{
    /// <summary>服务定位器：页面通过 App.Services 访问同一份 ViewModel（与主程序一致）。</summary>
    public static MainViewModel Services { get; private set; } = null!;

    /// <summary>主窗口（页面/对话框通过它拿 Owner 与窗口级操作）。</summary>
    public static MainWindow MainWindow { get; private set; } = null!;

    public static string CrashLogPath => Path.Combine(AppPaths.WritableRoot, "crash.imagination.log");

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            TryLog("AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            TryLog("TaskScheduler", e.Exception);
            e.SetObserved();
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
        {
            AssembleServices();
            _ = StartAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>装配服务链（与主程序 App.xaml.cs 的 LaunchInternal 前半段保持一致）。</summary>
    private void AssembleServices()
    {
        var settingsSvc = new SettingsService();
        var orphanTask = TakeOrphanTaskFromCli();
        var (app, toolCfg) = settingsSvc.Load();
        if (orphanTask is not null)
        {
            app = orphanTask.Settings;
            settingsSvc.SuppressWrites = true;
        }

#if DEBUG
        Easy4K.App.IsDeveloperOrTestMode = true;
#else
        Easy4K.App.IsDeveloperOrTestMode = app.TestModeEnabled;
#endif
        Loc.Set("zh-CN", notify: false);
        var tools = ToolPathResolver.Resolve(app, toolCfg);

        var logger = new Logger();
        var gpu = new GpuDetector();
        var env = new EnvironmentDetector(tools, gpu);
        var videoDet = new VideoInfoDetector(tools);
        var runner = new ProcessRunner(logger);
        var orch = new ProcessingOrchestrator(runner, logger);

        Services = new MainViewModel(logger, settingsSvc, tools, env, videoDet, orch, runner, app, toolCfg);

        _startupOrphanTask = orphanTask;
    }

    private OrphanTask? _startupOrphanTask;

    private async Task StartAsync()
    {
        try
        {
            var splash = new SplashWindow();
            splash.Show();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            TryLog("Startup", null,
                $"ToolsRoot={Services.Tools.ToolsRoot} FFmpeg={Services.Tools.FFmpegExe}({Services.Tools.FFmpegExists}) " +
                $"FFprobe={Services.Tools.FFprobeExe}({Services.Tools.FFprobeExists})");

            var problem = await Task.Run(() => CheckStartupAssets(Services.Tools));
            if (problem is not null)
            {
                // 迁移测试版：缺组件时允许"仍然进入"，方便只验证界面；正式主程序这里是直接退出。
                var proceed = await splash.ShowStartupProblemAsync(problem);
                if (!proceed)
                {
                    Shutdown();
                    return;
                }
            }

            var remain = TimeSpan.FromSeconds(2) - sw.Elapsed;
            if (remain > TimeSpan.Zero) await Task.Delay(remain);

            MainWindow = new MainWindow();
            MainWindow.Show();
            try { splash.Close(); } catch { }

            RunCommandLine();
        }
        catch (Exception ex)
        {
            TryLog("Start", ex);
            if (MainWindow is null)
            {
                MainWindow = new MainWindow();
                MainWindow.Show();
            }
        }
    }

    /// <summary>启动必要组件检查（与主程序一致）：齐全返回 null，否则返回缺失清单。</summary>
    private static string? CheckStartupAssets(ToolPaths tools)
    {
        var missing = new List<string>();
        if (!tools.FFmpegExists) missing.Add($"FFmpeg（找不到 {tools.FFmpegExe}）");
        if (!tools.FFprobeExists) missing.Add($"FFprobe（找不到 {tools.FFprobeExe}）");
        if (!tools.RealEsrganExists) missing.Add("Real-ESRGAN 超分引擎");
        if (!tools.RifeExists) missing.Add("RIFE 补帧引擎");
        missing.AddRange(EnvironmentDetector.MissingRequiredModels(tools));

        if (missing.Count == 0) return null;

        return "检测到以下必需文件/模型缺失：\n\n"
             + string.Join("\n", missing.Select(m => "· " + m))
             + "\n\n迁移测试版可以选择「仍然进入」只查看界面；正式版会直接退出。";
    }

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

    /// <summary>命令行模式（孤儿执行 / 远程直启 / 自测）——与主程序同名参数保持兼容。</summary>
    private void RunCommandLine()
    {
        var args = Environment.GetCommandLineArgs();
        var remote = args.Any(a => a.Equals("--remote", StringComparison.OrdinalIgnoreCase));

        if (_startupOrphanTask is not null)
        {
            var task = _startupOrphanTask;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500);
                    await Services.RunOrphanTaskAsync(task);
                }
                catch (Exception ex)
                {
                    TryLog("OrphanRun", ex);
                    Shutdown();
                }
            });
        }

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--selftest", StringComparison.OrdinalIgnoreCase) && i + 2 < args.Length)
            {
                var video = args[i + 1];
                var report = args[i + 2];
                var stages = 15;
                if (i + 3 < args.Length && int.TryParse(args[i + 3], out var s)) stages = s;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500);
                    try { await Services.RunSelfTestAsync(video, report, stages); }
                    catch (Exception ex) { TryLog("SelfTest", ex); }
                });
                break;
            }
            if (args[i].Equals("--selftest-clean", StringComparison.OrdinalIgnoreCase) && i + 2 < args.Length)
            {
                var dir = args[i + 1];
                var report = args[i + 2];
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500);
                    try
                    {
                        var result = await Services.CleanTempInAsync(dir);
                        var gone = !Directory.Exists(dir) || !Directory.EnumerateFileSystemEntries(dir).Any();
                        await File.WriteAllTextAsync(report, $"RESULT: {result}\r\nDIR_EMPTY_OR_GONE: {gone}\r\nDONE");
                    }
                    catch (Exception ex)
                    {
                        await File.WriteAllTextAsync(report, $"EXCEPTION: {ex}");
                    }
                    Shutdown();
                });
                break;
            }
            if (args[i].Equals("--autotest-all", StringComparison.OrdinalIgnoreCase))
            {
                var full = i + 1 < args.Length && (args[i + 1].Equals("full", StringComparison.OrdinalIgnoreCase)
                    || args[i + 1].Equals("matrix", StringComparison.OrdinalIgnoreCase));
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500);
                    try { await Services.RunAutoTestAllAsync(full, false, false); }
                    catch (Exception ex) { TryLog("AutoTest", ex); }
                });
                break;
            }
            if (args[i].Equals("--dedup-test", StringComparison.OrdinalIgnoreCase))
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500);
                    try { await Services.RunAutoTestAllAsync(false, true, false); }
                    catch (Exception ex) { TryLog("DedupTest", ex); }
                });
                break;
            }
        }

        if (remote || Services.AutoRemoteOnStartup)
            _ = MainWindow.StartRemoteControlAsync();
    }

    public static void Shutdown()
    {
        try
        {
            if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                lifetime.Shutdown();
        }
        catch { }
    }

    private static void TryLog(string tag, Exception? ex, string? extra = null)
    {
        try
        {
            File.AppendAllText(CrashLogPath,
                $"[{tag} @ {DateTime.Now:yyyy-MM-dd HH:mm:ss}] {extra}\n{ex}\n\n");
        }
        catch { }
    }
}

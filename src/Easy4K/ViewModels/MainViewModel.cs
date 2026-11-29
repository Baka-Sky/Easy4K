using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Easy4K.Models;
using Easy4K.LuminolEngine;
using Easy4K.LuminolEngine.CommandBuilders;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.ApplicationModel.DataTransfer;

namespace Easy4K.ViewModels;

/// <summary>主界面状态与逻辑中枢。CommunityToolkit.Mvvm [ObservableProperty] 生成属性。
/// 维护勾选联动、模型按 scale 过滤、显存警告、输出分辨率/帧率自动计算。</summary>
public partial class MainViewModel : ObservableObject
{
    private readonly Logger _logger;
    private readonly SettingsService _settings;
    public ToolPaths Tools { get; }
    private readonly EnvironmentDetector _env;
    private readonly VideoInfoDetector _videoDetector;
    private readonly ProcessingOrchestrator _orchestratorAssigned;
    private readonly ProcessRunner _runner;
    private CancellationTokenSource? _cts;
    /// <summary>启动确认弹窗（临时目录冲突 / CPU 最终警告）的等待器：UI 弹窗处理完成后调 DialogResult 唤醒</summary>
    private TaskCompletionSource<bool>? _dialogTcs;
    private AppSettings _app;
    private readonly ToolPathConfig _pathConfig;
    private readonly CpuGpuMonitor _monitor = new();
    private DateTime _startTime;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcherQueue;

    public Logger Logger => _logger;
    public ObservableCollection<LogEntry> Logs => _logger.LogEntries;

    /// <summary>进度推送事件（后台线程触发，UI 层需自行调度回 UI 线程）</summary>
    public event Action<ProcessProgress>? ProgressChanged;
    /// <summary>处理开始（用于自动切到"进行中"页）</summary>
    public event Action? ProcessingStarted;
    /// <summary>单文件超分结束（true=成功）。单文件不走主管线，需要单独通知 UI 收起/保留"进行中"页</summary>
    public event Action<bool>? SingleFileFinished;
    /// <summary>处理结束（含结果，用于弹完成窗体）</summary>
    public event Action<ProcessingResult>? ProcessingCompleted;
    /// <summary>失败报告已写到本地（参数为报告完整路径）。远程控制模式用它把报告路径推给客户端。</summary>
    public event Action<string>? FailureReportSaved;
    /// <summary>临时目录缓存与当前视频不符（UI 弹窗引导重新选择/清理）。
    /// 参数 true = 点击"开始处理"时触发（累计愤怒警告计数）；false = 选视频/换目录时触发（只弹普通提示）。</summary>
    public event Action<bool>? TempCacheMismatchDetected;
    /// <summary>点击开始处理时检测到动态帧率（VFR）：UI 先提示改用 PR / 剪映转成静态帧率，用户确认后继续。</summary>
    public event Action? VariableFrameRateDetected;
    /// <summary>选择/检测视频时发现动态帧率：UI 用底部通知条提示（不打断操作，启动时另有一次确认）。</summary>
    public event Action? VariableFrameRateNoticed;
    /// <summary>清理临时文件时请求 UI 释放预览帧句柄（Image.Source 不清空会锁住帧文件删不掉）</summary>
    public event Action? CleanRequested;
    /// <summary>启动前 CPU 最终警告（UI 弹窗确认"不建议开启 CPU 处理"；确认后调 DialogResult(true) 继续）</summary>
    public event Action? CpuFinalWarningRequired;
    /// <summary>开始处理被前置校验拦截（如目录不可写）：主页没有日志区，只写日志会表现为"点了没反应"，需弹窗告知原因</summary>
    public event Action<string>? StartFailed;

    /// <summary>涡轮模式因临时目录在机械硬盘而未生效：必须明确弹窗告知，不能静默关闭</summary>
    public event Action<string>? TurboDisabledRequired;

    /// <summary>自测/自动化模式下抑制完成弹窗（true 时不弹）</summary>
    public bool SuppressCompletionDialog { get; set; }

    /// <summary>API/无界面自动测试模式：超分 CPU 不兼容时不弹询问框（按历史无人值守行为自动升级 GPU），
    /// 否则隐藏的窗口会一直等用户点按钮，整条流水线卡死。</summary>
    public bool HeadlessAutoTest { get; set; }

    public MainViewModel(Logger logger, SettingsService settings, ToolPaths tools,
        EnvironmentDetector env, VideoInfoDetector videoDetector, ProcessingOrchestrator orchestrator,
        ProcessRunner runner, AppSettings app, ToolPathConfig toolCfg)
    {
        _logger = logger;
        _settings = settings;
        Tools = tools;
        _env = env;
        _videoDetector = videoDetector;
        _orchestratorAssigned = orchestrator;
        _runner = runner;
        _app = app;
        _pathConfig = toolCfg;
        _dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        // 日志追加调度到 UI 线程，保证 ObservableCollection 只在 UI 线程修改
        _logger.UiDispatcher = action => _dispatcherQueue.TryEnqueue(() => action());

        // 默认路径：可写根目录（便携版=exe 旁；MSIX 安装版=%LOCALAPPDATA%\Easy4K，安装目录只读）
        var rootDir = AppPaths.WritableRoot;
        _tempRoot = EnsureWritableDir(Path.Combine(rootDir, app.TempRoot), Path.Combine(rootDir, "Temp"), "临时");
        _outputRoot = EnsureWritableDir(Path.Combine(rootDir, app.OutputRoot), Path.Combine(rootDir, "Output"), "输出");

        // 默认模型/倍率
        _srScale = app.DefaultSrScale;
        _ifMultiplier = app.DefaultIfMultiplier;
        _targetFps = app.TargetFps;
        // 旧配置可能存着中文模型名（如「DLSS 5 超分」），统一迁移到新的英文名
        _srModel = SrCatalog.NormalizeName(app.DefaultSrModel);
        _ifModel = VfiCatalog.NormalizeName(app.DefaultIfModel);
        _useSafeFrameRate = app.UseSafeFrameRate;
        _retryUhdOnCrash = app.RetryUhdOnCrash;
        _lowerQualityForVram = app.LowerQualityForVram;
        _useGpuAcceleration = app.UseGpuAcceleration;
        _useTensorRt = app.UseTensorRt;
        _useCpuProcessing = app.UseCpuProcessing;
        _sceneGuardEnabled = app.SceneGuardEnabled;
        _reverseSrIfOrder = app.ReverseSrIfOrder;
        _noReport = !app.ReportEnabled;
        _reportAutoOpen = app.ReportAutoOpen;
        _skipStartupSelfTest = !app.StartupSelfTest;
        _skipVideoReview = app.SkipVideoReview;
        _threadCount = Math.Clamp(app.ThreadCount, 1, 32);
        // 四段线程：解码/编码分开。旧配置没有新字段时，编码沿用 ThreadCount、解码保持 1（等价旧的 1:N:N）
        _srEncodeThreads = Math.Clamp(app.SrEncodeThreads > 0 ? app.SrEncodeThreads : app.ThreadCount, 1, 32);
        _srDecodeThreads = Math.Clamp(app.SrDecodeThreads > 0 ? app.SrDecodeThreads : 1, 1, 32);
        _ifEncodeThreads = Math.Clamp(app.IfEncodeThreads > 0 ? app.IfEncodeThreads : app.ThreadCount, 1, 32);
        _ifDecodeThreads = Math.Clamp(app.IfDecodeThreads > 0 ? app.IfDecodeThreads : 1, 1, 32);
        _pipelineGpuIndex = Math.Clamp(app.PipelineGpuIndex, 0, 8);
        PipelineGpuOptions = BuildPipelineGpuOptions();
        // 编码质量（高级页）：CRF / CQ-QP / 保留字幕
        _crf = Math.Clamp(app.Crf, 0, 51);
        _hwQuality = Math.Clamp(app.HwQuality, 0, 51);
        _hwQualityMode = app.HwQualityMode ?? "";
        // 这三项取决于视频本身有没有字幕/元数据/封面：启动时还没选视频，一律不勾，
        // 避免出现「选项已禁用却显示打勾」的误导状态（选中带对应内容的视频后用户再勾）
        _keepSubtitles = false;
        _embedMetadata = false;
        _embedCover = false;
        _hdrSaturation = Math.Clamp(app.HdrSaturation, 0, 200);
        _hdrAiStrength = Math.Clamp(app.HdrAiStrength, 50, 150);
        _hdrContrast = Math.Clamp(app.HdrContrast, 0, 200);
        _suppressRedWarning = app.SuppressRedWarning;
        _hasRemoteKey = !string.IsNullOrEmpty(app.RemoteAccessKeyProtected);
        _backgroundImage = app.BackgroundImage ?? "";
        _backdropAcrylicPercent = Math.Clamp(app.BackdropAcrylicPercent, 0, 100);
        // 界面缩放档位：直接写字段（不触发 setter），窗口创建后再由 MainWindow 读取应用
        _uiZoomIndex = IndexForZoom(app.UiZoom);

        // 显卡信息先就绪：下面刷新模型列表要用到 DLSS 可用性（NVIDIA RTX / --force-dlss）
        _gpu = _env.Gpu;

        // 「算法」下拉框要对齐到配置里保存的模型，否则启动后算法显示 Real-ESRGAN、模型却是别的引擎的
        _srEngineIndex = SrCatalog.FamilyIndexOf(_srModel);
        // 开启 TensorRT 且还没选超分模型：算法也不预选（与补帧一致）
        if (_useTensorRt && string.IsNullOrEmpty(_srModel)) _srEngineIndex = -1;
        // 保存的倍率可能不被这个算法支持（如 RealSR 只有 4x）→ 先夹到合法档位再建列表
        var initScales = SupportedSrScales();
        if (initScales.Count > 0 && !initScales.Contains(_srScale))
            _srScale = initScales.OrderBy(x => Math.Abs(x - _srScale)).First();
        // 单文件卡片：恢复上次的种类 / 图片倍率与模型 / 音频精度
        _sfKindIndex = Math.Clamp(app.SfKindIndex, 0, 3);
        _sfImageScale = Math.Clamp(app.SfImageScale, 2, 4);
        _sfImageModel = SrCatalog.NormalizeName(app.SfImageModel);
        _sfAudioPrecision = string.Equals(app.SfAudioPrecision, "fp32", StringComparison.OrdinalIgnoreCase) ? "fp32" : "fp16";

        RefreshSrModels();
        RefreshSfImageModels();

        // HDR 可用：NVIDIA RTX 走 NVEncC 的 NGX TrueHDR；其它显卡有 AI 模型时走 HDRTVNet++ 重建
        _isHdrEnabled = (_gpu.SupportsHdr && Tools.NvEncExists) || Tools.HdrAiExists;
        if (!_isHdrEnabled)
        {
            _sdrToHdr = false;
            if (!_gpu.IsRtx)
                _logger?.Warn($"当前显卡 {_gpu.Name} 非 RTX 系列，且未安装 AI HDR 模型，HDR 转换已自动禁用");
            else if (!Tools.NvEncExists)
                _logger?.Warn("NVEncC64 未安装，HDR 转换已禁用");
        }
        UpdateWarnings();

        // CPU/GPU 采样：回调在后台线程，调度回 UI 线程更新属性（供圆形进度条绑定）
        _monitor.Sampled += (cpu, gpu) =>
        {
            _dispatcherQueue.TryEnqueue(() => { CpuUsage = cpu; GpuUsage = gpu; });
        };

        // 恢复"保存的默认步骤"（向导或主界面"保存当前设置为默认"后，下次启动即恢复勾选）
        RestoreDefaultStepsFromConfig();

        // 电源策略：配置里开启了「启动时禁止自动休眠」就立即生效（主 UI 线程长期存活，请求不会随临时线程结束）
        SleepGuard.SetEnabled(_preventAutoSleep);

        // 孤儿任务：把上次排的队列读回来，并按需重新拉起守护进程（上次关机时还有任务没跑完的情况）
        ReloadOrphanTasks();
    }

    /// <summary>确保目录可用。配置里可能写了目标机上不存在的盘符（如 H:\SR），
    /// Directory.CreateDirectory 会抛 DirectoryNotFoundException 让程序直接起不来 ——
    /// 这里改为回退到默认目录并记录警告，至少让用户能进界面自己改路径。</summary>
    private string EnsureWritableDir(string dir, string fallback, string what)
    {
        try
        {
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return dir;
        }
        catch (Exception ex)
        {
            _logger?.Warn($"{what}目录不可用（{dir}）：{ex.Message}；本次改用默认目录 {fallback}");
            try
            {
                if (!Directory.Exists(fallback)) Directory.CreateDirectory(fallback);
            }
            catch { }
            return fallback;
        }
    }

    /// <summary>用 appsettings 里的默认步骤恢复主界面勾选状态（直接写字段，构造期不触发联动逻辑/日志）。</summary>
#pragma warning disable MVVMTK0034
    private void RestoreDefaultStepsFromConfig()
    {
        _splitFrames = _app.DefaultSplitFrames;
        _reportDir = string.IsNullOrWhiteSpace(_app.ReportDir) ? "Reports" : _app.ReportDir;
        _dedupEnabled = _app.DedupEnabled;
        _dedupMode = _app.DedupMode;
        _audioSrEnabled = _app.AudioSrEnabled;
        _audioSrPrecision = string.Equals(_app.AudioSrPrecision, "fp32", StringComparison.OrdinalIgnoreCase) ? "fp32" : "fp16";
        // 配置里残留「CPU 处理 + FP16」的非法组合时，启动即纠正（FP16 权重包只能在 GPU 上跑）
        if (_useCpuProcessing)
        {
            _audioSrPrecision = "fp32";
            _sfAudioPrecision = "fp32";
        }
        _turboMode = _app.TurboMode;
        _turboBlockFrames = Math.Clamp(_app.TurboBlockFrames, 32, 4000);
        _turboSegments = Math.Clamp(_app.TurboSegments, 1, 5);
        // DLSS 是合并后的整段视频级处理，涡轮无法并行：配置里残留的组合启动即关闭
        if (_turboMode && (SrCatalog.IsDlss(_srModel) || VfiCatalog.IsDlssModel(_ifModel)))
        {
            _turboMode = false;
            _app.TurboMode = false;
        }
        // 涡轮模式下线程固定 1:1:1（记住用户原本的四段线程数，关闭涡轮时恢复）
        _srDecBeforeTurbo = _srDecodeThreads;
        _srEncBeforeTurbo = _srEncodeThreads;
        _ifDecBeforeTurbo = _ifDecodeThreads;
        _ifEncBeforeTurbo = _ifEncodeThreads;
        if (_turboMode) _threadCount = 1;
        _autoRemoteOnStartup = _app.AutoRemoteOnStartup;
        _preventAutoSleep = _app.PreventAutoSleep;
        _superResolution = _app.DefaultSuperResolution;
        _interpolation = _app.DefaultInterpolation;
        _mergeVideo = _app.DefaultMergeVideo;
        _mergeAudio = _app.DefaultMergeAudio;
        _sdrToHdr = _app.DefaultSdrToHdr;
    }
#pragma warning restore MVVMTK0034

    // ===================== 路径 =====================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutputResolutionText))]
    [NotifyPropertyChangedFor(nameof(TargetFpsText))]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    [NotifyPropertyChangedFor(nameof(HasInputVideo))]
    [NotifyPropertyChangedFor(nameof(ImportFramesEnabled))]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStartReason))]
    [NotifyPropertyChangedFor(nameof(StartBlockReasonVis))]
    private string _inputVideo = "";

    /// <summary>是否已选择输入视频（用于互斥与清除按钮可用性）</summary>
    public bool HasInputVideo => !string.IsNullOrEmpty(InputVideo);

    /// <summary>手动导入的外部帧文件夹（非空时跳过拆帧，直接用它作为输入帧）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExternalFrames))]
    [NotifyPropertyChangedFor(nameof(BrowseInputEnabled))]
    [NotifyPropertyChangedFor(nameof(SplitFramesLocked))]
    [NotifyPropertyChangedFor(nameof(MergeAudioEnabled))]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStartReason))]
    [NotifyPropertyChangedFor(nameof(StartBlockReasonVis))]
    private string _externalFramesDir = "";

    public bool HasExternalFrames => !string.IsNullOrEmpty(ExternalFramesDir);

    /// <summary>已选帧文件夹时输入视频不可再浏览（二选一）</summary>
    public bool BrowseInputEnabled => !HasExternalFrames;

    /// <summary>已选输入视频时帧文件夹不可再导入（二选一）</summary>
    public bool ImportFramesEnabled => !HasInputVideo;

    /// <summary>帧文件夹模式下拆分帧环节由外部帧替代，拆帧开关禁用（仅置灰，保持勾选表示沿用外部帧）</summary>
    public bool SplitFramesLocked => !HasExternalFrames;

    /// <summary>帧文件夹模式下合并原音频无意义，开关禁用（仅置灰，不改变勾选状态）</summary>
    public bool MergeAudioEnabled => !HasExternalFrames;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExtractedAudioPath))]
    private string _tempRoot = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStartReason))]
    [NotifyPropertyChangedFor(nameof(StartBlockReasonVis))]
    [NotifyPropertyChangedFor(nameof(SfOutputText))]
    private string _outputRoot = "";

    /// <summary>临时目录缓存与当前视频不符且用户未处理（点了取消）→ 阻断启动按钮。
    /// 清理缓存或更换匹配目录后由 RefreshCacheBlock 重新评估解除。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStartReason))]
    [NotifyPropertyChangedFor(nameof(StartBlockReasonVis))]
    [NotifyPropertyChangedFor(nameof(ExtractAudioEnabled))]
    private bool _cacheBlocked;

    // ===================== 处理选项 =====================
    // 拆分帧：可独立勾选，但其他选项勾选时自动强制勾选它
    [ObservableProperty]
    private bool _splitFrames = true;
    /// <summary>导入帧文件夹前的拆分帧勾选状态（清除帧文件夹时恢复）</summary>
    private bool _splitFramesBeforeFrames = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutputResolutionText))]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    private bool _superResolution = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetFpsText))]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStartReason))]
    [NotifyPropertyChangedFor(nameof(StartBlockReasonVis))]
    private bool _interpolation = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    private bool _mergeVideo = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    [NotifyPropertyChangedFor(nameof(SdrToHdrVis))]
    private bool _sdrToHdr = false;

    // ===================== 超分设置 =====================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutputResolutionText))]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    [NotifyPropertyChangedFor(nameof(SrSceneText))]
    private int _srScale = 2;

    /// <summary>超分「算法」索引（取值见 SrCatalog.Families）。
    /// 「算法」选引擎，「模型」选该引擎下的具体权重（含倍率与降噪档）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SrFamilyScene))]
    [NotifyPropertyChangedFor(nameof(SrSceneText))]
    [NotifyPropertyChangedFor(nameof(SrScaleEnabled))]
    [NotifyPropertyChangedFor(nameof(SrScaleHint))]
    private int _srEngineIndex;

    /// <summary>超分算法名称（UI「算法」下拉框用）</summary>
    public IReadOnlyList<string> SrEngines => SrCatalog.FamilyLabels;

    /// <summary>开启 TensorRT 时禁用超分（TensorRT 只加速 PyTorch 轨补帧）</summary>
    public bool SrEnabledByTensorRt => !UseTensorRt;

    /// <summary>开启 TensorRT 时超分设置面板整体变灰（配合 SrEnabledByTensorRt 禁用交互）</summary>
    public double SrPanelOpacity => UseTensorRt ? 0.45 : 1.0;

    /// <summary>当前超分或补帧是否选了 DLSS（DLSS 是合并后的整段视频级处理，无法按帧并行涡轮）</summary>
    public bool DlssSelected => SrCatalog.IsDlss(SrModel) || VfiCatalog.IsDlssModel(IfModel);

    /// <summary>涡轮模式是否可用：开启 TensorRT 或选了 DLSS 时关闭并禁用</summary>
    public bool TurboEnabled => !UseTensorRt && !DlssSelected;

    /// <summary>涡轮卡片整体变灰（不可用时变灰并禁用交互）</summary>
    public double TurboPanelOpacity => TurboEnabled ? 1.0 : 0.45;

    /// <summary>当前算法的整体说明（面板右下角兜底文案）</summary>
    public string SrFamilyScene => SrCatalog.At(SrEngineIndex)?.Scene ?? "";

    /// <summary>当前所选超分模型适合的场景 + 推荐星级，显示在超分设置面板右下角。
    /// 模型自己有说明就用模型的，否则回落到该算法的整体说明与星级。
    /// 末尾固定带上当前生效倍率：CUGAN / waifu2x / SRMD 这些一个变体覆盖多档倍率的模型，
    /// 切倍率时模型不变、说明也不变，看不出实际按几倍跑；带上倍率后这行总能反映当前设置。</summary>
    public string SrSceneText
    {
        get
        {
            var scene = SrCatalog.SceneOf(SrModel) ?? SrFamilyScene;
            var stars = SrCatalog.StarsOf(SrModel);
            if (stars == 0) stars = SrCatalog.At(SrEngineIndex)?.Stars ?? 0;
            if (string.IsNullOrEmpty(scene)) return "";
            var head = stars > 0 ? $"{scene} · {ModelRating.Stars(stars)}" : scene;
            return $"{head} · 当前 ×{SrScale}";
        }
    }

    /// <summary>当前超分模型（属于当前算法，取值见 SrCatalog）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SrSceneText))]
    private string _srModel = "";

    public ObservableCollection<string> SrModels { get; } = new();

    /// <summary>切换超分算法：该算法不支持当前倍率时自动落到它支持的第一个倍率，再重建模型列表。
    /// 由 MainPage 的下拉框事件调用（不在 OnSrEngineIndexChanged 里做，避免改倍率时重复刷新）。</summary>
    public void SwitchSrEngine(int index)
    {
        SrEngineIndex = index;
        var scales = SupportedSrScales();
        if (scales.Count > 0 && !scales.Contains(SrScale))
            SrScale = scales[0];   // 赋值会触发 OnSrScaleChanged → RefreshSrModels
        else
            RefreshSrModels();

        // 算法/模型/倍率可能只是"看起来没变"，但输出分辨率与成片名依赖它们，这里统一再通知一次
        OnPropertyChanged(nameof(OutputResolutionText));
        OnPropertyChanged(nameof(FinalOutputName));
        OnPropertyChanged(nameof(SrSceneText));
        OnPropertyChanged(nameof(SrScaleEnabled));
        OnPropertyChanged(nameof(SrScaleHint));
    }

    /// <summary>当前算法支持的倍率档（升序）。RealSR 只有 4x、waifu2x 只有 2x。</summary>
    private IReadOnlyList<int> SupportedSrScales() =>
        (SrCatalog.At(SrEngineIndex)?.Variants.SelectMany(v => v.Scales) ?? Enumerable.Empty<int>())
        .Distinct().OrderBy(x => x).ToList();

    /// <summary>倍率下拉框是否可用：只有一档倍率的算法（waifu2x 仅 ×2、RealSR 仅 ×4）直接禁用，
    /// 避免用户在一个"改不动的倍率"上来回点却没有任何变化。</summary>
    public bool SrScaleEnabled => SupportedSrScales().Count > 1;

    /// <summary>倍率不可用时的提示文案（显示在禁用状态下，说明为什么改不了）</summary>
    public string SrScaleHint => SrScaleEnabled
        ? ""
        : $"该算法只支持 ×{SupportedSrScales().FirstOrDefault()}，倍率已锁定";

    // ===================== 补帧设置 =====================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetFpsText))]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    private int _ifMultiplier = 2;

    /// <summary>补帧倍率是否锁定（v2/v3 老模型与 FSR 3.1 仅支持 ×2 时禁用倍率下拉框）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IfMultiplierEnabled))]
    [NotifyPropertyChangedFor(nameof(TargetFpsEnabled))]
    [NotifyPropertyChangedFor(nameof(TargetFpsActive))]
    [NotifyPropertyChangedFor(nameof(TargetFpsText))]
    [NotifyPropertyChangedFor(nameof(TargetFpsRowVis))]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    private bool _ifMultiplierLocked;

    /// <summary>补帧目标帧率（&gt;0 时优先于倍率：成片 fps 精确等于该值，总帧数 = 源帧数 × 目标/源 四舍五入）。
    /// 用于避免 23.976×2=47.952 这种带小数的成片帧率；填 0 = 回到按倍率补帧。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetFpsActive))]
    [NotifyPropertyChangedFor(nameof(IfMultiplierEnabled))]
    [NotifyPropertyChangedFor(nameof(TargetFpsText))]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    private double _targetFps;

    /// <summary>目标帧率是否生效（FSR 3.1 只按 ×2/×4 倍率补帧，填了目标帧率也不生效）</summary>
    public bool TargetFpsActive => TargetFps > 0 && !IfMultiplierLocked && !IsFsrIfModel;

    /// <summary>目标帧率输入框是否可用（v2/v3 老模型与 FSR 3.1 不支持自定义帧率，禁用）</summary>
    public bool TargetFpsEnabled => !IfMultiplierLocked && !IsFsrIfModel;

    /// <summary>当前补帧模型是否是 FSR 3.1（只支持 ×2/×4）</summary>
    public bool IsFsrIfModel => VfiCatalog.IsFsrModel(IfModel);

    /// <summary>倍率下拉选项：FSR 3.1 只有 ×2/×4，其他模型 ×2/×3/×4/×5</summary>
    public IReadOnlyList<int> IfMultiplierOptions => IsFsrIfModel ? new[] { 2, 4 } : new[] { 2, 3, 4, 5 };

    /// <summary>「目标帧率」输入行是否显示：未选模型、v2/v3 老模型与 FSR 3.1 不支持手动帧率，整行隐藏</summary>
    public Microsoft.UI.Xaml.Visibility TargetFpsRowVis =>
        string.IsNullOrEmpty(IfModel) || IfMultiplierLocked || IsFsrIfModel
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>实际补帧比例：填了目标帧率就用 目标/源（可为小数），否则用整数倍率</summary>
    public double EffectiveRatio
    {
        get
        {
            if (TargetFpsActive && Video is { IsValid: true } v && v.FrameRate > 0)
                return TargetFps / v.FrameRate;
            return IfMultiplier;
        }
    }

    /// <summary>成片帧率：填了目标帧率就是它本身，否则 源帧率 × 倍率</summary>
    public double EffectiveOutFps
    {
        get
        {
            if (Video is null || !Video.IsValid) return 0;
            return Interpolation ? (TargetFpsActive ? TargetFps : Video.FrameRate * IfMultiplier) : Video.FrameRate;
        }
    }

    /// <summary>换算出的补帧输出总帧数（目标帧率模式按比例四舍五入）</summary>
    public long ExpectedIfFrames
    {
        get
        {
            if (Video is null || !Video.IsValid) return 0;
            return (long)Math.Round(Video.TotalFrames * EffectiveRatio);
        }
    }

    /// <summary>倍率下拉框是否可用（锁定 v2/v3 时禁用；填了目标帧率时也禁用——两者互斥）</summary>
    public bool IfMultiplierEnabled => !IfMultiplierLocked && !TargetFpsActive;

    /// <summary>补帧模型（当前「种类」下的某个版本，取值见 VfiCatalog）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IfSceneText))]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStartReason))]
    [NotifyPropertyChangedFor(nameof(StartBlockReasonVis))]
    private string _ifModel = "";

    // ===================== 音频设置 =====================
    // 不再选外部音频文件：改为从原视频提取音频（拆分音频按钮）+ 合并原音频进新视频（勾选）
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    private bool _mergeAudio = true;
    /// <summary>导入帧文件夹前的合并音频勾选状态（清除帧文件夹时恢复，避免"禁用但仍打勾"）</summary>
    private bool _mergeAudioBeforeFrames = true;
    // 拆分后音频文件的临时路径
    public string ExtractedAudioPath => System.IO.Path.Combine(TempRoot, "audio.flac").Replace('\\', '/');

    // ===================== HDR 设置 =====================
    [ObservableProperty] private int _hdrSaturation = 200;
    [ObservableProperty] private int _hdrContrast = 200;
    /// <summary>AI HDR 亮度强度（50~150%，100 = 模型原始映射）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HdrAiStrengthText))]
    private int _hdrAiStrength = 100;

    public string HdrAiStrengthText => $"{HdrAiStrength}%";

    // HDR 是否可用（非 RTX 自动禁用）
    [ObservableProperty] private bool _isHdrEnabled = true;

    // ===================== HTML 报告目录 =====================
    /// <summary>处理完成后生成的 HTML 报告保存目录（相对运行根或绝对路径，空时按 Reports）</summary>
    [ObservableProperty] private string _reportDir = "Reports";

    // ===================== 图片背景主题 =====================
    /// <summary>图片背景主题（theme=image）使用的背景图路径（设置页选择，改动即持久化并由窗口立即刷新）</summary>
    [ObservableProperty] private string _backgroundImage = "";

    /// <summary>背景图上那层亚克力的浓度 0-100（设置页拖动条，越大越糊/越暗、文字越清晰）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackdropOpacityText))]
    private int _backdropAcrylicPercent = 45;

    /// <summary>浓度百分比文案</summary>
    public string BackdropOpacityText => $"{BackdropAcrylicPercent}%";

    partial void OnBackgroundImageChanged(string value)
    {
        _app.BackgroundImage = value;
        _settings.Save(_app, _pathConfig);
    }

    partial void OnBackdropAcrylicPercentChanged(int value)
    {
        _app.BackdropAcrylicPercent = Math.Clamp(value, 0, 100);
        _settings.Save(_app, _pathConfig);
    }

    partial void OnReportDirChanged(string value)
    {
        _app.ReportDir = value;
        _settings.Save(_app, _pathConfig);
    }

    // ===================== 帧去重（高级模式） =====================
    /// <summary>相邻帧去重开关（超分/补帧前剔除重复帧，处理完回填，时长与音频不变）</summary>
    [ObservableProperty] private bool _dedupEnabled;

    /// <summary>去重模式：performance=性能模式（FP16 半精度模型，阈值 0.60）；uhd=完美模式（FP32 单精度模型，阈值 0.50）</summary>
    [ObservableProperty] private string _dedupMode = "performance";

    partial void OnDedupEnabledChanged(bool value)
    {
        _app.DedupEnabled = value;
        _settings.Save(_app, _pathConfig);
    }

    partial void OnDedupModeChanged(string value)
    {
        _app.DedupMode = value;
        _settings.Save(_app, _pathConfig);
    }

    // ===================== 音频超分 AudioSR（高级模式） =====================
    /// <summary>音频超分开关（开启后音频改由 AudioSR 升到 48kHz，不再走 ffmpeg 重采样）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AudioPipelineLabel))]
    private bool _audioSrEnabled;

    /// <summary>精度档：fp16=低精度性能模式（仅 GPU，禁 CPU）；fp32=高精度完美模式（CPU/GPU 均可）</summary>
    [ObservableProperty] private string _audioSrPrecision = "fp16";

    /// <summary>涡轮模式：帧序列按块切分，超分与补帧两条 GPU 流水经有界队列同时推进（CPU 侧准备块输入）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TurboBlockVis))]
    [NotifyPropertyChangedFor(nameof(ThreadsEditable))]
    [NotifyPropertyChangedFor(nameof(SrThreadsEnabled))]
    [NotifyPropertyChangedFor(nameof(IfThreadsEnabled))]
    [NotifyPropertyChangedFor(nameof(ThreadHintText))]
    [NotifyPropertyChangedFor(nameof(TurboSegmentsVis))]
    private bool _turboMode;

    /// <summary>涡轮模式每块帧数（用户可调）：太小会反复加载模型，太大会降低并行度</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TurboBlockLabel))]
    private int _turboBlockFrames = 240;

    /// <summary>涡轮分段数（1 ~ 5）：分段并行流水，每段处理一段连续的帧，跑完按顺序汇总再合并</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TurboSegmentsLabel))]
    private int _turboSegments = 2;

    /// <summary>块大小滑块只在涡轮模式开启时出现（关闭时整块收起，不占位）</summary>
    public Microsoft.UI.Xaml.Visibility TurboBlockVis =>
        TurboMode ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>分段数只在涡轮模式开启时出现</summary>
    public Microsoft.UI.Xaml.Visibility TurboSegmentsVis => TurboBlockVis;

    /// <summary>块大小右侧的数值文本</summary>
    public string TurboBlockLabel => $"{TurboBlockFrames} 帧";

    /// <summary>分段数右侧的数值文本</summary>
    public string TurboSegmentsLabel => $"{TurboSegments} 段";

    /// <summary>涡轮模式强制线程 1:1:1：开启期间线程滑块不可修改</summary>
    public bool ThreadsEditable => !TurboMode;

    /// <summary>线程说明文字（涡轮模式下改为固定 1:1:1 的说明）</summary>
    public string ThreadHintText => TurboMode
        ? "涡轮模式固定使用 1:1:1 线程（开启涡轮期间不可修改）"
        : "处理线程（NCNN: -j 1:x:x），范围 1 ~ 32，默认 2";

    partial void OnAudioSrEnabledChanged(bool value)
    {
        _app.AudioSrEnabled = value;
        _settings.Save(_app, _pathConfig);
    }

    partial void OnTurboModeChanged(bool value)
    {
        _app.TurboMode = value;

        // 涡轮模式强制 1:1:1：多条流水线同时跑，每条再用多线程会互相抢 CPU/显存，
        // 反而拖慢整体；开启期间线程数锁定，关闭后恢复用户自己的设置。
        if (value)
        {
            // 记住开启前的四段线程，关闭涡轮时原样恢复
            _srDecBeforeTurbo = SrDecodeThreads;
            _srEncBeforeTurbo = SrEncodeThreads;
            _ifDecBeforeTurbo = IfDecodeThreads;
            _ifEncBeforeTurbo = IfEncodeThreads;
            _threadAutoLink = true;
            SrDecodeThreads = 1; SrEncodeThreads = 1;
            IfDecodeThreads = 1; IfEncodeThreads = 1;
            _threadAutoLink = false;
        }
        else if (Math.Max(SrEncodeThreads, IfEncodeThreads) <= 1)
        {
            // 关闭涡轮：恢复开启前的线程数，不把用户原来的设置悄悄改成 1:1:1
            _threadAutoLink = true;
            SrDecodeThreads = Math.Clamp(_srDecBeforeTurbo, 1, 32);
            SrEncodeThreads = Math.Clamp(_srEncBeforeTurbo, 1, 32);
            IfDecodeThreads = Math.Clamp(_ifDecBeforeTurbo, 1, 32);
            IfEncodeThreads = Math.Clamp(_ifEncBeforeTurbo, 1, 32);
            _threadAutoLink = false;
        }

        _settings.Save(_app, _pathConfig);
        _logger.Info(value
            ? $"涡轮模式已开启：把视频切成 {Math.Clamp(TurboSegments, 1, 5)} 段并行处理，线程固定 1:1:1；请确保临时目录位于固态硬盘"
            : "涡轮模式已关闭：恢复逐阶段串行处理");
    }

    partial void OnTurboBlockFramesChanged(int value)
    {
        _app.TurboBlockFrames = value;
        _settings.Save(_app, _pathConfig);
    }

    partial void OnTurboSegmentsChanged(int value)
    {
        var normalized = Math.Clamp(value, 1, 5);
        if (normalized != value)
        {
            TurboSegments = normalized;
            return;
        }
        _app.TurboSegments = normalized;
        _settings.Save(_app, _pathConfig);
        _logger.Info(normalized <= 1
            ? "涡轮分段数：1 段（不分段，按单条流水线处理）"
            : $"涡轮分段数：{normalized} 段（并行流水线，每段处理连续的帧）");
    }

    // ===================== 电源（高级模式） =====================
    /// <summary>启动时禁止 Windows 自动休眠：开启后运行期间持续向系统申请唤醒，避免长时间处理被睡眠打断</summary>
    [ObservableProperty] private bool _preventAutoSleep;

    partial void OnPreventAutoSleepChanged(bool value)
    {
        _app.PreventAutoSleep = value;
        _settings.Save(_app, _pathConfig);
        SleepGuard.SetEnabled(value);
        _logger?.Info(value
            ? "已开启：Easy4K 运行期间禁止 Windows 自动休眠"
            : "已关闭：恢复系统默认自动休眠策略");
    }

    // ===================== 远程控制 =====================
    /// <summary>每次启动自动进入远程连接模式（等价于启动参数 --remote）：启动后直接监听 11451 等待手机端连接</summary>
    [ObservableProperty] private bool _autoRemoteOnStartup;

    partial void OnAutoRemoteOnStartupChanged(bool value)
    {
        _app.AutoRemoteOnStartup = value;
        _settings.Save(_app, _pathConfig);
        _logger?.Info(value ? "已开启：每次启动 Easy4K 自动进入远程连接模式" : "已关闭：启动时不再自动进入远程连接模式");
    }

    partial void OnAudioSrPrecisionChanged(string value)
    {
        _app.AudioSrPrecision = value;
        _settings.Save(_app, _pathConfig);
    }

    /// <summary>主页「音频设置」右侧的链路说明：未开音频超分走 ffmpeg 重采样到 96kHz；开了则由 AudioSR 直出 48kHz。</summary>
    public string AudioPipelineLabel => AudioSrEnabled
        ? "FLAC -> AudioSR 48kHz -> PCM 24bit 48kHz"
        : "FLAC -> PCM 24bit 96kHz";

    /// <summary>HDR 参数区可见性（bool → Visibility，供 x:Bind 绑定）</summary>
    public Microsoft.UI.Xaml.Visibility SdrToHdrVis
        => SdrToHdr ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>走 AI 重建（HDRTVNet++）而不是 NVEncC 的 NGX TrueHDR</summary>
    public bool HdrAiPath => !(Gpu.SupportsHdr && Tools.NvEncExists);

    /// <summary>主管线 HDR 参数里的「AI 强度」只在 AI 路径出现</summary>
    public Microsoft.UI.Xaml.Visibility HdrAiStrengthVis
        => SdrToHdr && HdrAiPath ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>主管线 HDR 参数里的「饱和度 / 对比度」只在 NVEncC 路径出现</summary>
    public Microsoft.UI.Xaml.Visibility HdrNvEncVis
        => SdrToHdr && !HdrAiPath ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>单文件视频 HDR 的「AI 强度」</summary>
    public Microsoft.UI.Xaml.Visibility SfHdrAiVis
        => SfIsVideoHdr && HdrAiPath ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    // ===================== 运行状态 =====================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStartReason))]
    [NotifyPropertyChangedFor(nameof(StartBlockReasonVis))]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    [NotifyPropertyChangedFor(nameof(CanPause))]
    [NotifyPropertyChangedFor(nameof(CanClean))]
    [NotifyPropertyChangedFor(nameof(CanStartSingle))]
    private bool _isProcessing;

    /// <summary>当前处理是否处于暂停状态（工具进程已挂起）</summary>
    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CrashUhdOptionVis))]
    private bool _useSafeFrameRate;

    /// <summary>崩溃降级时尝试启用 UHD 模式：关闭安全帧率后补帧崩溃，重试时加 -u 省显存。
    /// 不勾选则只把线程降为 1:1:1（保持原画质）。</summary>
    [ObservableProperty]
    private bool _retryUhdOnCrash;

    /// <summary>「崩溃降级时尝试启用 UHD 模式」选项是否显示：只在「未开安全帧率且不是 CPU 模式」时才有意义</summary>
    public Microsoft.UI.Xaml.Visibility CrashUhdOptionVis
        => !UseSafeFrameRate && !UseCpuProcessing
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>降低部分画质以降低显存占用（-u UHD 模式，realesrgan/rife 均生效，可与安全帧率共存）</summary>
    [ObservableProperty]
    private bool _lowerQualityForVram;

    /// <summary>使 FFmpeg 尝试使用 GPU 加速（拆帧 -hwaccel / 合并帧 GPU 编码器，失败自动回退 CPU）</summary>
    [ObservableProperty]
    private bool _useGpuAcceleration = true;

    /// <summary>使用 TensorRT 加速 PyTorch 轨补帧（vfi_driver --tensorrt；仅 NVIDIA 可用，首次编译较慢）</summary>
    [ObservableProperty]
    private bool _useTensorRt;

    public string TensorRtHint =>
        "开启后会在流水线第一步用 torch-tensorrt 编译模型；缺少 python-torch / torch-tensorrt 时启动自检不通过；编译失败会直接停止本次处理（不回退普通推理）。";

    /// <summary>使用 CPU 处理所有模型（超分/补帧 NCNN -g -1），速度慢</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CrashUhdOptionVis))]
    private bool _useCpuProcessing;

    /// <summary>转场保护：PySceneDetect 检测剪切点，转场处不插值（消除补帧鬼影）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStartReason))]
    [NotifyPropertyChangedFor(nameof(StartBlockReasonVis))]
    private bool _sceneGuardEnabled;

    /// <summary>倒转超分/补帧流水线：开启后先补帧后超分（仅超分与补帧都走帧级处理时生效）</summary>
    [ObservableProperty]
    private bool _reverseSrIfOrder;

    /// <summary>勾选=处理完成后不生成 HTML 配置文件(报告)（反相存入配置 ReportEnabled，与向导第4/5步同一开关）</summary>
    [ObservableProperty]
    private bool _noReport;

    /// <summary>报告生成后是否自动用浏览器打开（关掉后报告照旧生成，只是不弹浏览器）</summary>
    [ObservableProperty]
    private bool _reportAutoOpen = true;

    partial void OnReportAutoOpenChanged(bool value)
    {
        _app.ReportAutoOpen = value;
        _settings.Save(_app, _pathConfig);
        _logger.Info(value ? "已开启：报告生成后自动用浏览器打开" : "已关闭：报告生成后不再自动打开浏览器");
    }

    /// <summary>勾选=跳过处理前测试（反相存入配置 StartupSelfTest；勾选后点开始处理不再先跑测试视频验证）</summary>
    [ObservableProperty]
    private bool _skipStartupSelfTest;

    /// <summary>勾选=跳过视频审查（合并完成后不再比对成品帧数与帧目录帧数）</summary>
    [ObservableProperty]
    private bool _skipVideoReview;

    /// <summary>是否显示图片预览（处理中可随时开关）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewHintText))]
    private bool _showPreview = true;

    /// <summary>合并/HDR/音频阶段不产生新帧，自动关闭预览并禁用预览开关（避免预览停在旧画面）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPreviewToggleEnabled))]
    private bool _previewBlocked;

    /// <summary>预览开关是否可操作（阻断阶段禁用）</summary>
    public bool IsPreviewToggleEnabled => !PreviewBlocked;

    public string PreviewHintText => ShowPreview
        ? "预览区：处理开始后实时显示最新帧"
        : "图片预览已关闭";

    /// <summary>旧版统一线程数（滑块 1-32），保留用于兼容旧配置；实际命令由四段线程控制</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SrThreadLabel))]
    [NotifyPropertyChangedFor(nameof(IfThreadLabel))]
    [NotifyPropertyChangedFor(nameof(ThreadWarnText))]
    [NotifyPropertyChangedFor(nameof(ThreadWarnVis))]
    private int _threadCount = 2;

    /// <summary>开启涡轮前的线程数（关闭涡轮时恢复，避免用户的设置被永久改成 1:1:1）</summary>
    private int _srDecBeforeTurbo = 1, _srEncBeforeTurbo = 2, _ifDecBeforeTurbo = 1, _ifEncBeforeTurbo = 2;

    partial void OnUseSafeFrameRateChanged(bool value)
    {
        _app.UseSafeFrameRate = value;
        _settings.Save(_app, _pathConfig);
    }

    partial void OnRetryUhdOnCrashChanged(bool value)
    {
        _app.RetryUhdOnCrash = value;
        _settings.Save(_app, _pathConfig);
        _logger.Info(value
            ? "已勾选崩溃降级时尝试启用 UHD 模式：补帧崩溃后的 1:1:1 重试会加 -u 省显存"
            : "已取消崩溃降级时启用 UHD 模式：补帧崩溃后只把线程降为 1:1:1 重试");
    }

    partial void OnLowerQualityForVramChanged(bool value)
    {
        _app.LowerQualityForVram = value;
        _settings.Save(_app, _pathConfig);
    }

    partial void OnUseGpuAccelerationChanged(bool value)
    {
        _app.UseGpuAcceleration = value;
        _settings.Save(_app, _pathConfig);
    }

    partial void OnUseTensorRtChanged(bool value)
    {
        _app.UseTensorRt = value;
        _settings.Save(_app, _pathConfig);
        _logger.Info(value
            ? "已开启 TensorRT 加速：仅保留 PyTorch 轨补帧；模型编译失败会直接停止"
            : "已关闭 TensorRT 加速：PyTorch 轨补帧使用普通推理");
        // 开启 TensorRT：先恢复初始状态（关掉超分/涡轮），再禁用这两个选项
        if (value)
        {
            SuperResolution = false;
            TurboMode = false;
            // 开启后默认不预选补帧/超分的种类与模型：可加速的只有 PyTorch 轨，先让用户自己选
            IfEngineIndex = -1;
            IfModel = "";
            SrEngineIndex = -1;
            SrModel = "";
        }
        else
        {
            // 关闭 TensorRT：种类/算法按配置里的默认模型恢复，模型由重建下拉框时选中
            if (IfEngineIndex < 0)
                IfEngineIndex = VfiCatalog.FamilyIndexOf(_app.DefaultIfModel);
            if (SrEngineIndex < 0)
            {
                SrEngineIndex = SrCatalog.FamilyIndexOf(_app.DefaultSrModel);
                SrModel = _app.DefaultSrModel;
            }
        }
        OnPropertyChanged(nameof(SrEnabledByTensorRt));
        OnPropertyChanged(nameof(SrPanelOpacity));
        OnPropertyChanged(nameof(TurboEnabled));
        OnPropertyChanged(nameof(TurboPanelOpacity));
        OnPropertyChanged(nameof(IfEngines));
        RefreshSrModels();
    }

    partial void OnUseCpuProcessingChanged(bool value)
    {
        _app.UseCpuProcessing = value;
        _settings.Save(_app, _pathConfig);
        _logger.Info(value ? "已开启 CPU 处理模式：超分/补帧模型将全部使用 CPU 推理" : "已关闭 CPU 处理模式");
        // CPU 模式下安全帧率/降低画质/GPU加速无效：先取消勾选再禁用（UI 监听本属性禁用），避免"勾着却灰显"的别扭状态
        if (value)
        {
            UseSafeFrameRate = false;
            LowerQualityForVram = false;
            UseGpuAcceleration = false;
            UseTensorRt = false;
            // 音频超分的 FP16 权重包只能在 GPU 上跑：主管线与单文件都拉回 FP32
            if (string.Equals(AudioSrPrecision, "fp16", StringComparison.OrdinalIgnoreCase)) AudioSrPrecision = "fp32";
            if (string.Equals(SfAudioPrecision, "fp16", StringComparison.OrdinalIgnoreCase)) SfAudioPrecision = "fp32";
        }
    }

    partial void OnSceneGuardEnabledChanged(bool value)
    {
        _app.SceneGuardEnabled = value;
        _settings.Save(_app, _pathConfig);
        _logger.Info(value
            ? "已开启转场保护：补帧前用 PySceneDetect 检测镜头切换，转场处不插值"
            : "已关闭转场保护：转场帧照常插值（可能出现跨镜头鬼影）");
    }

    partial void OnReverseSrIfOrderChanged(bool value)
    {
        _app.ReverseSrIfOrder = value;
        _settings.Save(_app, _pathConfig);
        _logger.Info(value
            ? "已开启倒转流水线：先补帧后超分（补帧在原分辨率跑，超分在补帧产物上跑）"
            : "已关闭倒转流水线：恢复先超分后补帧");
    }

    partial void OnNoReportChanged(bool value)
    {
        _app.ReportEnabled = !value; // 不生成报告 = 关掉 ReportEnabled；向导开关与此共享同一字段
        _settings.Save(_app, _pathConfig);
        _logger.Info(value ? "已勾选不生成配置文件：本次及后续处理完成不再生成 HTML 报告"
                           : "已取消：处理完成将自动生成 HTML 报告");
    }

    partial void OnSkipStartupSelfTestChanged(bool value)
    {
        _app.StartupSelfTest = !value; // 跳过测试 = 关掉 StartupSelfTest；向导第4步开关与此共享同一字段
        _settings.Save(_app, _pathConfig);
        _logger.Info(value ? "已勾选跳过测试：开始处理时不再先用 1 秒测试视频验证流程，直接处理"
                           : "已取消：每次开始处理前先用 1 秒测试视频验证勾选流程，通过后再处理正式视频");
    }

    partial void OnSkipVideoReviewChanged(bool value)
    {
        _app.SkipVideoReview = value;
        _settings.Save(_app, _pathConfig);
        _logger.Info(value ? "已勾选跳过视频审查：合并完成后不再比对成品帧数与帧目录帧数"
                           : "已取消：合并完成后照常比对成品帧数与帧目录帧数");
    }

    partial void OnThreadCountChanged(int value)
    {
        _app.ThreadCount = Math.Clamp(value, 1, 32);
        _settings.Save(_app, _pathConfig);
    }

    // ===================== 四段线程（超分 / 补帧 各自的解码、编码） =====================

    /// <summary>超分解码线程（-j 的 load 段）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SrThreadLabel))]
    [NotifyPropertyChangedFor(nameof(ThreadRatioText))]
    [NotifyPropertyChangedFor(nameof(SrDecodeThreadsSlide))]
    [NotifyPropertyChangedFor(nameof(SrDecodeText))]
    private int _srDecodeThreads = 1;
    /// <summary>超分推理+编码线程（-j 的 proc:save 段）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SrThreadLabel))]
    [NotifyPropertyChangedFor(nameof(ThreadRatioText))]
    [NotifyPropertyChangedFor(nameof(ThreadWarnText))]
    [NotifyPropertyChangedFor(nameof(ThreadWarnVis))]
    [NotifyPropertyChangedFor(nameof(SrEncodeThreadsSlide))]
    [NotifyPropertyChangedFor(nameof(SrEncodeText))]
    private int _srEncodeThreads = 2;
    /// <summary>补帧解码线程</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IfThreadLabel))]
    [NotifyPropertyChangedFor(nameof(ThreadRatioText))]
    [NotifyPropertyChangedFor(nameof(IfDecodeThreadsSlide))]
    [NotifyPropertyChangedFor(nameof(IfDecodeText))]
    private int _ifDecodeThreads = 1;
    /// <summary>补帧推理+编码线程</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IfThreadLabel))]
    [NotifyPropertyChangedFor(nameof(ThreadRatioText))]
    [NotifyPropertyChangedFor(nameof(ThreadWarnText))]
    [NotifyPropertyChangedFor(nameof(ThreadWarnVis))]
    [NotifyPropertyChangedFor(nameof(IfEncodeThreadsSlide))]
    [NotifyPropertyChangedFor(nameof(IfEncodeText))]
    private int _ifEncodeThreads = 2;
    /// <summary>流水线 Vulkan 设备序号（0=自动，1/2=指定设备）</summary>
    [ObservableProperty] private int _pipelineGpuIndex;

    /// <summary>「流水线 GPU」下拉项：自动 + 系统枚举到的每块显卡（带显卡名字）</summary>
    public IReadOnlyList<string> PipelineGpuOptions { get; }

    /// <summary>滑块绑定用 double 代理（WinUI Slider.Value 是 double，x:Bind 不能直接绑 int）。
    /// 模型不支持线程参数时返回 0，与数值文本的「0」保持一致（同时 Minimum 会切到 0）；
    /// 此时 setter 直接忽略写回，避免把用户原来的线程数改成 0/1。</summary>
    public double SrDecodeThreadsSlide { get => SrUsesExternalEngine ? 0 : SrDecodeThreads; set { if (!SrUsesExternalEngine) SrDecodeThreads = Math.Clamp((int)Math.Round(value), 1, 32); } }
    public double SrEncodeThreadsSlide { get => SrUsesExternalEngine ? 0 : SrEncodeThreads; set { if (!SrUsesExternalEngine) SrEncodeThreads = Math.Clamp((int)Math.Round(value), 1, 32); } }
    public double IfDecodeThreadsSlide { get => IfUsesExternalEngine ? 0 : IfDecodeThreads; set { if (!IfUsesExternalEngine) IfDecodeThreads = Math.Clamp((int)Math.Round(value), 1, 32); } }
    public double IfEncodeThreadsSlide { get => IfUsesExternalEngine ? 0 : IfEncodeThreads; set { if (!IfUsesExternalEngine) IfEncodeThreads = Math.Clamp((int)Math.Round(value), 1, 32); } }

    /// <summary>滑块最小值：不支持线程参数时为 0，让滑块停在最左端与数值 0 对齐</summary>
    public double SrThreadsSliderMin => SrUsesExternalEngine ? 0 : 1;
    public double IfThreadsSliderMin => IfUsesExternalEngine ? 0 : 1;

    /// <summary>当前超分模型是否走外部工具（FSR / DLSS），这类模型不用 NCNN 的 -j 线程参数</summary>
    public bool SrUsesExternalEngine => SrCatalog.IsFsr(SrModel) || SrCatalog.IsDlss(SrModel);

    /// <summary>当前补帧模型是否走外部工具（FSR / DLSS），不用 NCNN / PyTorch 的线程参数</summary>
    public bool IfUsesExternalEngine => VfiCatalog.IsFsrModel(IfModel) || VfiCatalog.IsDlssModel(IfModel);

    /// <summary>超分线程滑块是否可用：涡轮锁定时不可用；FSR / DLSS 不支持线程参数时整组禁用</summary>
    public bool SrThreadsEnabled => ThreadsEditable && !SrUsesExternalEngine;

    /// <summary>补帧线程滑块是否可用：涡轮锁定时不可用；FSR / DLSS 不支持线程参数时整组禁用</summary>
    public bool IfThreadsEnabled => ThreadsEditable && !IfUsesExternalEngine;

    /// <summary>线程数值显示：模型不支持线程参数时显示 0（滑块同时禁用）</summary>
    public string SrDecodeText => SrUsesExternalEngine ? "0" : SrDecodeThreads.ToString();
    public string SrEncodeText => SrUsesExternalEngine ? "0" : SrEncodeThreads.ToString();
    public string IfDecodeText => IfUsesExternalEngine ? "0" : IfDecodeThreads.ToString();
    public string IfEncodeText => IfUsesExternalEngine ? "0" : IfEncodeThreads.ToString();

    /// <summary>不支持线程参数时整行变灰，让「已禁用」更明显</summary>
    public double SrThreadsOpacity => SrUsesExternalEngine ? 0.4 : 1.0;
    public double IfThreadsOpacity => IfUsesExternalEngine ? 0.4 : 1.0;

    private bool _threadAutoLink;

    partial void OnSrEncodeThreadsChanged(int value)
    {
        var v = Math.Clamp(value, 1, 32);
        if (v != value) { SrEncodeThreads = v; return; }
        _app.SrEncodeThreads = v;
        // 编码 → 解码：每增加 2 个编码线程就加 1 个解码线程（解码 = 编码 ÷ 2，不足 1 取 1）；
        // 程序自动回写触发的事件不再反向联动
        if (!_threadAutoLink)
        {
            _threadAutoLink = true;
            SrDecodeThreads = Math.Max(1, v / 2);
            _threadAutoLink = false;
        }
        _settings.Save(_app, _pathConfig);
    }

    partial void OnSrDecodeThreadsChanged(int value)
    {
        var v = Math.Clamp(value, 1, 32);
        if (v != value) { SrDecodeThreads = v; return; }
        _app.SrDecodeThreads = v;
        // 只手动调解码时不联动编码（编码保持不变）
        _settings.Save(_app, _pathConfig);
    }

    partial void OnIfEncodeThreadsChanged(int value)
    {
        var v = Math.Clamp(value, 1, 32);
        if (v != value) { IfEncodeThreads = v; return; }
        _app.IfEncodeThreads = v;
        if (!_threadAutoLink)
        {
            _threadAutoLink = true;
            IfDecodeThreads = Math.Max(1, v / 2);
            _threadAutoLink = false;
        }
        _settings.Save(_app, _pathConfig);
    }

    partial void OnIfDecodeThreadsChanged(int value)
    {
        var v = Math.Clamp(value, 1, 32);
        if (v != value) { IfDecodeThreads = v; return; }
        _app.IfDecodeThreads = v;
        // 只手动调解码时不联动编码
        _settings.Save(_app, _pathConfig);
    }

    partial void OnPipelineGpuIndexChanged(int value)
    {
        var v = Math.Clamp(value, 0, 8);
        if (v != value) { PipelineGpuIndex = v; return; }
        _app.PipelineGpuIndex = v;
        _settings.Save(_app, _pathConfig);
    }

    /// <summary>下拉项：第 0 项「自动（设备 0）」即 -g 0；之后按 DXGI 枚举顺序列出每块显卡名字，
    /// 选中哪项就把该项下标作为 -g 传给 ncnn（下标 1 = 第二块卡）。</summary>
    private static IReadOnlyList<string> BuildPipelineGpuOptions()
    {
        var names = DxgiMemoryQuery.ReadAdapterNames();
        var list = new List<string>
        {
            names.Count > 0 ? $"自动（设备 0：{names[0]}）" : "自动（默认设备 0）"
        };
        for (var i = 1; i < names.Count; i++) list.Add($"设备 {i}：{names[i]}");
        if (names.Count == 0)
        {
            // 枚举失败（极少数驱动）时保留手动指定入口
            list.Add("设备 1");
            list.Add("设备 2");
        }
        return list;
    }

    /// <summary>超分线程串（解码:推理:编码），如 1:2:2</summary>
    public string SrThreadLabel => $"{SrDecodeThreads}:{SrEncodeThreads}:{SrEncodeThreads}";

    /// <summary>补帧线程串（解码:推理:编码），如 1:2:2</summary>
    public string IfThreadLabel => $"{IfDecodeThreads}:{IfEncodeThreads}:{IfEncodeThreads}";

    /// <summary>倍率提示：两路当前的 -j 线程串（解码:推理:编码）</summary>
    public string ThreadRatioText => $"线程倍率　超分 {SrThreadLabel}　·　补帧 {IfThreadLabel}";

    /// <summary>超过 1:8:8 时的警告文案</summary>
    public string ThreadWarnText => Math.Max(SrEncodeThreads, IfEncodeThreads) > 8
        ? "警告：编码线程超过 8，高并发提交可能引发 Vulkan 设备丢失或显存溢出，请谨慎使用"
        : "";

    /// <summary>警告可见性（超过 1:8:8 才显示）</summary>
    public Microsoft.UI.Xaml.Visibility ThreadWarnVis
        => Math.Max(SrEncodeThreads, IfEncodeThreads) > 8 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnHdrSaturationChanged(int value)
    {
        _app.HdrSaturation = Math.Clamp(value, 0, 200);
        _settings.Save(_app, _pathConfig);
    }

    partial void OnHdrContrastChanged(int value)
    {
        _app.HdrContrast = Math.Clamp(value, 0, 200);
        _settings.Save(_app, _pathConfig);
    }

    partial void OnHdrAiStrengthChanged(int value)
    {
        var v = Math.Clamp(value, 50, 150);
        if (v != value) HdrAiStrength = v;
        _app.HdrAiStrength = v;
        _settings.Save(_app, _pathConfig);
    }

    // ===================== 编码质量（高级页） =====================

    /// <summary>CPU 编码（libx265）CRF 0~51：越小越不压缩，画质越好但成片体积越大</summary>
    [ObservableProperty] private int _crf = 18;

    partial void OnCrfChanged(int value)
    {
        _app.Crf = Math.Clamp(value, 0, 51);
        _settings.Save(_app, _pathConfig);
    }

    /// <summary>硬件编码质量模式："" 默认档 / "cq" 恒定质量 / "qp" 固定量化参数（二者互斥）</summary>
    [ObservableProperty] private string _hwQualityMode = "";

    /// <summary>硬件编码 CQ / QP 取值 0~51：越小画质越好、码率越高</summary>
    [ObservableProperty] private int _hwQuality = 18;

    partial void OnHwQualityChanged(int value)
    {
        _app.HwQuality = Math.Clamp(value, 0, 51);
        _settings.Save(_app, _pathConfig);
    }

    partial void OnHwQualityModeChanged(string value)
    {
        _app.HwQualityMode = value ?? "";
        _settings.Save(_app, _pathConfig);
        // 互斥：模式一变，两个勾选框的选中态都要重算（开一个另一个自动弹起）
        OnPropertyChanged(nameof(HwCqEnabled));
        OnPropertyChanged(nameof(HwQpEnabled));
    }

    /// <summary>CQ 恒定质量模式：硬件按画面复杂度动态调整量化参数，画质更稳定</summary>
    public bool HwCqEnabled
    {
        get => HwQualityMode == "cq";
        set => HwQualityMode = value ? "cq" : (HwQualityMode == "cq" ? "" : HwQualityMode);
    }

    /// <summary>QP 固定量化参数：直接指定压缩力度</summary>
    public bool HwQpEnabled
    {
        get => HwQualityMode == "qp";
        set => HwQualityMode = value ? "qp" : (HwQualityMode == "qp" ? "" : HwQualityMode);
    }

    /// <summary>保留原视频内嵌字幕（仅检测到字幕时可勾）</summary>
    [ObservableProperty] private bool _keepSubtitles;

    partial void OnKeepSubtitlesChanged(bool value)
    {
        _app.KeepSubtitles = value;
        _settings.Save(_app, _pathConfig);
    }

    /// <summary>当前输入视频是否有字幕流：没有就禁用「保留原视频内嵌字幕」</summary>
    public bool HasSubtitles => Video?.HasSubtitles == true;

    /// <summary>字幕复选框是否可用（有字幕才能勾；勾选项在没字幕时自动取消）</summary>
    public bool KeepSubtitlesEnabled => HasSubtitles;

    /// <summary>嵌入原视频元数据（标题/艺人/注释等格式标签，仅检测到元数据时可勾）</summary>
    [ObservableProperty] private bool _embedMetadata;

    partial void OnEmbedMetadataChanged(bool value)
    {
        _app.EmbedMetadata = value;
        _settings.Save(_app, _pathConfig);
    }

    /// <summary>嵌入原视频封面（仅检测到封面图时可勾）</summary>
    [ObservableProperty] private bool _embedCover;

    partial void OnEmbedCoverChanged(bool value)
    {
        _app.EmbedCover = value;
        _settings.Save(_app, _pathConfig);
    }

    /// <summary>当前输入视频是否带用户元数据：没有就禁用「嵌入原视频元数据」</summary>
    public bool HasMetadata => Video?.HasMetadata == true;

    /// <summary>当前输入视频是否带封面图：没有就禁用「嵌入原视频封面」</summary>
    public bool HasCover => Video?.HasCover == true;

    /// <summary>元数据复选框是否可用</summary>
    public bool EmbedMetadataEnabled => HasMetadata;

    /// <summary>封面复选框是否可用</summary>
    public bool EmbedCoverEnabled => HasCover;

    /// <summary>安全帧率降级状态（供 ProgressPage 显示降级横幅）</summary>
    [ObservableProperty]
    private bool _isDegraded;

    /// <summary>是否正在清理临时文件（主页进度条显示）</summary>
    [ObservableProperty]
    private bool _isCleaning;

    /// <summary>清理临时文件进度 0-100（主页进度条）</summary>
    [ObservableProperty]
    private double _cleanProgressPercent;

    /// <summary>降级提示文本</summary>
    [ObservableProperty]
    private string _degradeNotice = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText))]
    private double _progressPercent;
    /// <summary>进度百分比文字：从 0% 起就显示（不再等进度 > 0 才出现）</summary>
    public string ProgressText => $"{ProgressPercent:0.#}%";
    [ObservableProperty] private string _progressDetail = "";
    /// <summary>正在做「动态帧率 → 静态帧率」的预处理转换。
    /// 这段发生在流水线启动之前，没有 ProcessProgress 事件，远端要靠这个标记单独推进度。</summary>
    [ObservableProperty] private bool _cfrConverting;
    /// <summary>预计剩余时间 / 预计完成时刻。进度百分比是"本阶段"的，所以按本阶段已用时间线性外推。</summary>
    [ObservableProperty] private string _etaText = "";
    private ProcessStage _etaStage = ProcessStage.Idle;
    private DateTime _etaStageStarted = DateTime.Now;
    /// <summary>进入暂停的时刻（恢复时把暂停时长补回阶段起点，避免预估被暂停时间拉长）</summary>
    private DateTime? _pausedAt;
    /// <summary>阶段时间线（阶段文字 + 起止 + 耗时），失败报告会整段带出去</summary>
    private readonly List<string> _stageTimeline = new();
    /// <summary>最近一次进度推送里的阶段文字（阶段切换时用来补全时间线）</summary>
    private string _lastStageText = "";
    [ObservableProperty] private ProcessStage _stage = ProcessStage.Idle;

    /// <summary>最新产出帧路径（预览图实时刷新）</summary>
    [ObservableProperty] private string _latestFramePath = "";
    /// <summary>CPU 使用率 0-100（圆形进度条）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CpuUsageText))]
    private double _cpuUsage;
    /// <summary>GPU 使用率 0-100（圆形进度条）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GpuUsageText))]
    private double _gpuUsage;

    public string CpuUsageText => $"{CpuUsage:0}%";
    public string GpuUsageText => $"{GpuUsage:0}%";

    // ===================== 检测信息 =====================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutputResolutionText))]
    [NotifyPropertyChangedFor(nameof(TargetFpsText))]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    [NotifyPropertyChangedFor(nameof(HasValidVideo))]
    [NotifyPropertyChangedFor(nameof(CustomOutputNameBoxEnabled))]
    [NotifyPropertyChangedFor(nameof(VideoInfoText))]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanStartReason))]
    [NotifyPropertyChangedFor(nameof(StartBlockReasonVis))]
    [NotifyPropertyChangedFor(nameof(HasSubtitles))]
    [NotifyPropertyChangedFor(nameof(KeepSubtitlesEnabled))]
    [NotifyPropertyChangedFor(nameof(HasMetadata))]
    [NotifyPropertyChangedFor(nameof(HasCover))]
    [NotifyPropertyChangedFor(nameof(EmbedMetadataEnabled))]
    [NotifyPropertyChangedFor(nameof(EmbedCoverEnabled))]
    private VideoInfo? _video;

    /// <summary>换视频后重算「保留内嵌字幕 / 嵌入元数据 / 嵌入封面」：新视频没有对应内容就把勾去掉，
    /// 避免勾着一个不可能生效的选项；清空视频（检测中/清空输入）时也一律取消勾选。</summary>
    partial void OnVideoChanged(VideoInfo? value)
    {
        // 自定义文件名只在选中有效视频时可用：一旦不可用就同时取消勾选，不留"灰着却还勾着"的状态
        if (value is null || !value.IsValid) CustomOutputNameEnabled = false;
        if (value is null)
        {
            KeepSubtitles = false;
            EmbedMetadata = false;
            EmbedCover = false;
            return;
        }
        if (KeepSubtitles && value.HasSubtitles != true) KeepSubtitles = false;
        if (EmbedMetadata && value.HasMetadata != true) EmbedMetadata = false;
        if (EmbedCover && value.HasCover != true) EmbedCover = false;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VramWarning))]
    [NotifyPropertyChangedFor(nameof(GpuAccelerationLabel))]
    private GpuInfo _gpu = new();

    /// <summary>「使 FFmpeg 尝试使用 GPU 加速」勾选项的文案：按当前显卡厂商显示对应的硬件加速器，
    /// 不再笼统写成"GPU 加速"——用户看到自己显卡对应的名字才知道这条路走的是 AMF / NVEncC / QSV。</summary>
    public string GpuAccelerationLabel
    {
        get
        {
            var gpu = Gpu;
            var (name, detail) = gpu.IsAmd
                ? ("AMD AMF", "合并帧优先使用 AMF 硬件编码")
                : gpu.IsNvidia
                    ? ("NVEncC", "合并帧优先使用 NVENC 硬件编码")
                    : IsIntel(gpu.Name)
                        ? ("QSV", "合并帧优先使用 QSV 硬件编码")
                        : ("GPU", "合并帧优先使用本机可用硬件编码器");
            return $"使FFmpeg尝试使用{name}硬件加速 (拆帧解码 -hwaccel / {detail}；失败自动回退 CPU)";
        }
    }

    private static bool IsIntel(string gpuName) =>
        gpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
        gpuName.Contains("Arc", StringComparison.OrdinalIgnoreCase) ||
        gpuName.Contains("UHD Graphics", StringComparison.OrdinalIgnoreCase) ||
        gpuName.Contains("Iris", StringComparison.OrdinalIgnoreCase);

    /// <summary>切换界面显示的显卡来源：遥控时灌入远端显卡，断开时传 null 恢复本机显卡。
    /// 显存状态条与警告文本都由 Gpu 推导，换完必须重算，否则会出现「本机 6G 卡却按远端的提示」这类错判。</summary>
    public void ApplyGpu(GpuInfo? gpu)
    {
        Gpu = gpu ?? _env.Gpu;
        UpdateWarnings();
    }

    [ObservableProperty] private string _vramWarning = "";
    [ObservableProperty] private string _warnings = "";

    // ===================== 派生属性 =====================
    /// <summary>主页「输入视频信息」：一行一项，未选视频时显示占位提示。</summary>
    public string VideoInfoText
    {
        get
        {
            if (Video is null || !Video.IsValid)
                return "尚未选择视频\n选择后自动检测编码 / 画面 / 时长 / 色彩 / 音频 / 字幕 / 容器 / 元数据 / 封面";

            var v = Video;
            var videoBitRate = v.VideoBitRate > 0 ? v.VideoBitRate : v.BitRate;
            var res = string.IsNullOrEmpty(v.AspectText) ? v.ResolutionText : $"{v.ResolutionText} ({v.AspectText})";
            var colorParts = new List<string> { v.ColorText };
            if (!string.IsNullOrEmpty(v.ColorRangeText)) colorParts.Add(v.ColorRangeText);
            if (!string.IsNullOrEmpty(v.ScanText)) colorParts.Add(v.ScanText);

            return
                $"编码：{v.CodecText} · {v.VideoStreamText}\n" +
                $"画面：{res} · {v.FpsText} · {v.FrameRateKindText}\n" +
                $"帧数：总 {v.TotalFrames} 帧\n" +
                $"时长：{v.DurationText} · {v.FileSizeText} · 视频 {videoBitRate / 1000} kbps\n" +
                $"色彩：{string.Join(" · ", colorParts)}\n" +
                $"音频：{v.AudioText}\n" +
                $"字幕：{v.SubtitleDetailText} · 章节 {v.ChapterCount} · 附件 {v.AttachmentCount}\n" +
                $"容器：{v.ContainerText} · 元数据 {v.MetadataText} · 封面 {v.CoverText}" +
                (string.IsNullOrEmpty(v.EncoderTag) ? "" : $"\n编码器：{v.EncoderTag}");
        }
    }

    public string OutputResolutionText
    {
        get
        {
            if (Video is null || !Video.IsValid) return "选择视频后自动计算";
            var w = SuperResolution ? Video.Width * SrScale : Video.Width;
            var h = SuperResolution ? Video.Height * SrScale : Video.Height;
            return $"{w} x {h} ({VideoInfo.ResolutionName(w, h)})";
        }
    }

    public string TargetFpsText
    {
        get
        {
            if (Video is null || !Video.IsValid) return "选择视频后自动计算";
            if (!Interpolation) return $"{Video.FrameRate:0.00} fps";
            if (TargetFpsActive)
                return $"目标 {TargetFps:0.##} fps ≈ {EffectiveRatio:0.###}×（共 {ExpectedIfFrames} 帧，源 {Video.FrameRate:0.##} fps）";
            if (TargetFps > 0 && IfMultiplierLocked)
                return $"该模型仅支持 ×2（{Video.FrameRate * 2:0.00} fps），已忽略目标帧率 {TargetFps:0.##}";
            if (TargetFps > 0 && IsFsrIfModel)
                return $"FSR 3.1 只支持 ×2/×4（{Video.FrameRate * IfMultiplier:0.00} fps），已忽略目标帧率 {TargetFps:0.##}";
            return $"{Video.FrameRate * IfMultiplier:0.00} fps（×{IfMultiplier}，共 {ExpectedIfFrames} 帧）";
        }
    }

    /// <summary>是否已选中有效视频（自定义输出文件名的启用条件）</summary>
    public bool HasValidVideo => Video is { IsValid: true };

    /// <summary>勾选「自定义输出文件名」：关闭时沿用 Easy4K 自动生成的名称</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    [NotifyPropertyChangedFor(nameof(CustomOutputNameBoxEnabled))]
    private bool _customOutputNameEnabled;

    /// <summary>用户填写的成品文件名（不含扩展名也可，落盘时统一补 .mkv）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FinalOutputName))]
    private string _customOutputName = "";

    /// <summary>自定义文件名输入框是否可用：必须已勾选且已选中有效视频（需求：仅在选择了视频时才启用）</summary>
    public bool CustomOutputNameBoxEnabled => CustomOutputNameEnabled && HasValidVideo;

    /// <summary>实际生效的自定义成品文件名：未勾选、没选视频或为空时返回空串（表示用自动命名）</summary>
    public string CustomOutputFileName
    {
        get
        {
            if (!CustomOutputNameEnabled || !HasValidVideo) return "";
            var name = (CustomOutputName ?? "").Trim();
            if (name.Length == 0) return "";
            foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
            name = name.TrimEnd('.', ' ');
            if (name.Length == 0) return "";
            return name.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ? name : name + ".mkv";
        }
    }

    public string FinalOutputName
    {
        get
        {
            if (Video is null || !Video.IsValid || string.IsNullOrEmpty(InputVideo)) return "选择视频后自动生成";
            var custom = CustomOutputFileName;
            if (custom.Length > 0) return custom;
            if (CustomOutputNameEnabled)
                return string.IsNullOrWhiteSpace(CustomOutputName)
                    ? "请填写自定义输出文件名"
                    : "自定义文件名包含无效字符";
            var w = SuperResolution ? Video.Width * SrScale : Video.Width;
            var h = SuperResolution ? Video.Height * SrScale : Video.Height;
            return OutputNamer.Build(InputVideo, SuperResolution, Interpolation, SdrToHdr, w, h, EffectiveOutFps, MergeAudio);
        }
    }

    /// <summary>输入+输出均配置完整才可启动：输出目录与临时目录非空，且（有外部帧文件夹 或 已检测到有效输入视频文件）。
    /// 临时目录缓存不符不再禁用按钮——改为点击启动时弹窗引导（清理/更换/取消），避免"按钮灰了但不知道为什么"。</summary>
    public bool CanStart => LuminolEngine.RemoteControl.RemoteSession.IsActive
        ? LuminolEngine.RemoteControl.RemoteSession.Current!.CanStart
        : (!IsProcessing
            && !SfRunning
            && !string.IsNullOrWhiteSpace(OutputRoot)
            && !string.IsNullOrWhiteSpace(TempRoot)
            && SceneGuardToolsReady
            && (!Interpolation || !string.IsNullOrEmpty(IfModel))
            && (HasExternalFrames || (Video is not null && Video.IsValid && File.Exists(InputVideo))));

    /// <summary>开启转场保护且勾选补帧时，必须已有 scene_detect.py 与 python-torch，否则不允许开始</summary>
    public bool SceneGuardToolsReady => !(Interpolation && SceneGuardEnabled) || Tools.SceneDetectReady;

    /// <summary>不能开始处理的原因（可开始时为空串）。主页按钮旁显示，避免"按钮灰了点着没反应却不知道为什么"。</summary>
    public string CanStartReason
    {
        get
        {
            // 遥控远端时，能否开始由远端决定
            if (LuminolEngine.RemoteControl.RemoteSession.IsActive) return LuminolEngine.RemoteControl.RemoteSession.Current!.CanStartReason;
            if (IsProcessing) return "";
            // 开启 TensorRT 后默认不预选补帧模型：未选模型不允许开始
            if (Interpolation && string.IsNullOrEmpty(IfModel)) return "补帧已勾选，请先选择补帧模型";
            if (string.IsNullOrWhiteSpace(TempRoot)) return "请先选择临时目录";
            if (string.IsNullOrWhiteSpace(OutputRoot)) return "请先选择输出目录";
            if (!SceneGuardToolsReady)
                return "转场保护已开启，但缺少 Tools/SceneDetect/scene_detect.py 或 python-torch，无法开始处理";
            if (HasExternalFrames) return "";
            if (string.IsNullOrEmpty(InputVideo)) return "请先点「浏览」选择输入视频（帧文件夹则点「导入帧文件夹」）";
            if (Video is null) return "正在检测视频信息…";
            if (!Video.IsValid) return "视频信息检测失败：请确认文件可读、FFprobe 可用";
            if (!File.Exists(InputVideo)) return "输入视频文件不存在";
            return "";
        }
    }

    /// <summary>启动阻断提示可见性（供 x:Bind）</summary>
    public Microsoft.UI.Xaml.Visibility StartBlockReasonVis
        => string.IsNullOrEmpty(CanStartReason) ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>拆分音频需基于真实输入视频，帧文件夹模式（无视频文件）时禁用</summary>
    public bool ExtractAudioEnabled => CanStart && !HasExternalFrames;
    /// <summary>「进行中」页的停止按钮：主管线与单文件任务都算运行中</summary>
    public bool CanStop => IsProcessing || SfRunning;
    /// <summary>「进行中」页的暂停/继续按钮：两者共用同一个 ProcessRunner，挂起的是当前工具进程</summary>
    public bool CanPause => IsProcessing || SfRunning;
    /// <summary>处理进行中禁止清理临时文件（避免清理与工具进程抢文件/误删中间产物）；单文件任务同理</summary>
    public bool CanClean => !IsProcessing && !SfRunning;

    // ===================== 显卡状态（绿=可运行 / 黄=勉强 / 红=不行） =====================
    public enum GpuStatusGrade { None, Green, Yellow, Red }

    private static readonly SolidColorBrush GreenBrush = new(Color.FromArgb(255, 46, 125, 50));
    private static readonly SolidColorBrush YellowBrush = new(Color.FromArgb(255, 249, 168, 37));
    private static readonly SolidColorBrush RedBrush = new(Color.FromArgb(255, 198, 40, 40));
    private static readonly SolidColorBrush GrayBrush = new(Color.FromArgb(255, 128, 128, 128));
    private static readonly SolidColorBrush WhiteBrush = new(Color.FromArgb(255, 255, 255, 255));
    private static readonly SolidColorBrush BlackBrush = new(Color.FromArgb(255, 0, 0, 0));
    /// <summary>黄色文字（"不再爆红"时替代红色提示，对应 XAML 里原来的 Orange）</summary>
    private static readonly SolidColorBrush OrangeWarnBrush = new(Color.FromArgb(255, 255, 165, 0));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GpuStatusText))]
    [NotifyPropertyChangedFor(nameof(GpuStatusBrush))]
    [NotifyPropertyChangedFor(nameof(GpuStatusForeground))]
    [NotifyPropertyChangedFor(nameof(GpuStatusVis))]
    [NotifyPropertyChangedFor(nameof(VramWarningBrush))]
    private GpuStatusGrade _gpuStatusLevel = GpuStatusGrade.None;

    [ObservableProperty] private string _gpuStatusText = "";

    /// <summary>以后不再爆红：勾选后红色级警告以黄色代替显示（未勾选保持红色）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GpuStatusBrush))]
    [NotifyPropertyChangedFor(nameof(GpuStatusForeground))]
    [NotifyPropertyChangedFor(nameof(GpuStatusVis))]
    [NotifyPropertyChangedFor(nameof(VramWarningBrush))]
    private bool _suppressRedWarning;

    partial void OnSuppressRedWarningChanged(bool value)
    {
        _app.SuppressRedWarning = value;
        _settings.Save(_app, _pathConfig);
        UpdateWarnings();
    }

    /// <summary>显卡状态是否以黄色显示（红色级 + "不再爆红" 时变黄）</summary>
    private bool IsRedSuppressed => GpuStatusLevel == GpuStatusGrade.Red && SuppressRedWarning;

    public SolidColorBrush GpuStatusBrush => IsRedSuppressed ? YellowBrush : GpuStatusLevel switch
    {
        GpuStatusGrade.Red => RedBrush,
        GpuStatusGrade.Yellow => YellowBrush,
        GpuStatusGrade.Green => GreenBrush,
        _ => GrayBrush
    };

    public SolidColorBrush GpuStatusForeground => (GpuStatusLevel == GpuStatusGrade.Yellow || IsRedSuppressed) ? BlackBrush : WhiteBrush;

    public Microsoft.UI.Xaml.Visibility GpuStatusVis
        => GpuStatusLevel == GpuStatusGrade.None
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>补帧卡片状态小字颜色：红色级未勾选"不再爆红"时显示红色，勾选后显示黄色，其余保持黄色。</summary>
    public SolidColorBrush VramWarningBrush => IsRedSuppressed
        ? OrangeWarnBrush
        : GpuStatusLevel == GpuStatusGrade.Red ? RedBrush : OrangeWarnBrush;

    /// <summary>计算显卡状态等级与描述文字（绿=可运行 / 黄=勉强 / 红=不行）</summary>
    private (GpuStatusGrade Level, string Text) ComputeGpuStatus()
    {
        if (Gpu.VramMB == 0) return (GpuStatusGrade.None, "");
        if (!Interpolation) return (GpuStatusGrade.Green, "显卡满足要求，可以运行");
        var needs8 = GpuInfo.Requires8Gb(IfModel);
        if (needs8 && Gpu.VramMB < 6144)
            return (GpuStatusGrade.Red, $"模型 {IfModel} 需要 6GB+ 显存，当前 {(int)Math.Round(Gpu.VramMB / 1024.0)}GB 不足，可能爆显存导致崩溃");
        if (needs8 && Gpu.VramMB < 8192)
            return (GpuStatusGrade.Yellow, $"模型 {IfModel} 推荐 8GB+ 显存，当前 {(int)Math.Round(Gpu.VramMB / 1024.0)}GB 可能运行缓慢");
        return (GpuStatusGrade.Green, "显卡满足要求，可以运行");
    }

    // ===================== 命令（由 code-behind 直接调用） =====================

    /// <summary>设置输入视频并触发检测（浏览/菜单/启动恢复用）</summary>
    public async Task SetInputVideoAsync(string path)
    {
        // 遥控远端时：路径是远端电脑上的文件，交给远端探测（本地 ffprobe 看不到）
        if (LuminolEngine.RemoteControl.RemoteSession.IsActive)
        {
            await LuminolEngine.RemoteControl.RemoteSession.Current!.SetInputAsync(path?.Trim() ?? "");
            return;
        }
        InputVideo = path?.Trim() ?? "";
        await DetectVideoAsync(InputVideo);
    }

    /// <summary>手填输入视频路径时，InputVideo 已由输入框 TwoWay 绑定实时更新，这里只做检测、不写回，
    /// 避免每次输入都被回写覆盖导致输入框无法正常输入。</summary>
    public async Task DetectVideoAsync(string path)
    {
        // 遥控远端：远端路径本地 ffprobe 看不到，检测交给远端（SetInputAsync 里已做）
        if (LuminolEngine.RemoteControl.RemoteSession.IsActive) return;
        path = path?.Trim() ?? "";
        Video = null;
        OnPropertyChanged(nameof(VideoInfoText));
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        await Task.Run(() =>
        {
            var info = _videoDetector.Detect(path);
            return info;
        }).ContinueWith(t =>
        {
            if (t.Result is not null)
            {
                Video = t.Result;
                UpdateWarnings();
                _logger.Info($"已检测视频: {t.Result.ResolutionText}  {t.Result.FpsText}  时长 {t.Result.DurationText}  {t.Result.TotalFrames} 帧");
            }
            else
            {
                _logger.Error("视频信息检测失败，请确认文件可读且 FFprobe 可用");
            }

            // 换视频后立即检查临时目录缓存是否来自其他视频，是则提醒用户处理
            // （不等点"开始"才提示，避免"无法启动"的困惑）
            var (cstatus, csource) = CheckTempCache(TempRoot);
            // 缓存匹配/无缓存 → 放行；不匹配 → 阻断（点弹窗取消后启动按钮保持禁用）
            CacheBlocked = cstatus == TempCacheStatus.Mismatch;
            if (cstatus == TempCacheStatus.Mismatch)
            {
                _logger.Warn($"临时目录缓存来自其他视频（{csource}），处理当前视频前请更换临时目录或清理缓存");
                TempCacheMismatchDetected?.Invoke(false); // 选视频触发：只弹普通提示，不计入愤怒计数
            }

            // 选视频时就提示动态帧率（放在缓存提示之后：WinUI 同一时刻只允许一个 ContentDialog）
            if (t.Result is { IsVariableFrameRate: true })
            {
                _logger.Warn("检测到动态帧率（VFR）：帧间隔不固定，建议先用 PR / 剪映导出为静态帧率（CFR）后再处理");
                VariableFrameRateNoticed?.Invoke();
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>清除输入视频（输入视频与帧文件夹二选一，清除后可改选帧文件夹）</summary>
    public void ClearInputVideo()
    {
        InputVideo = "";
        Video = null;
        _logger.Info("已清除输入视频");
    }

    /// <summary>使用帧文件夹（无输入视频文件）时手动设置视频参数，替代 FFprobe 检测。</summary>
    public void SetManualVideoInfo(int width, int height, long totalFrames, double fps)
    {
        // 遥控远端：这些参数属于远端电脑上的帧文件夹，必须发到远端（远端算完会回灌回来同步显示）
        if (LuminolEngine.RemoteControl.RemoteSession.IsActive)
        {
            _ = LuminolEngine.RemoteControl.RemoteSession.Current!.SetManualVideoInfoAsync(width, height, totalFrames, fps);
            return;
        }
        Video = new VideoInfo
        {
            Width = width,
            Height = height,
            FrameRate = fps,
            FrameRateRaw = fps.ToString("0.###"),
            TotalFrames = totalFrames,
            Duration = fps > 0 ? TimeSpan.FromSeconds(totalFrames / fps) : TimeSpan.Zero,
            AudioCodec = "" // 手动参数默认无音频（帧文件夹时合并音频本就禁用）
        };
        UpdateWarnings();
        _logger.Info($"已设置帧文件夹参数: {width} x {height}, {totalFrames} 帧, {fps:0.##} fps");
    }

    public void SetTempRoot(string path)
    {
        TempRoot = path;
    }

    /// <summary>临时目录文本框改动即持久化到配置文件（否则重启后丢失，清理会错误地指向默认 Temp 目录）。
    /// 空值不持久化（清空输入框只是临时禁用启动，重启后仍恢复上次有效目录）。</summary>
    partial void OnTempRootChanged(string value)
    {
        // 遥控远端时这里显示的是**对方电脑**上的路径，不能写进本机配置（否则断开后本机就指向了不存在的目录）
        if (LuminolEngine.RemoteControl.RemoteSession.IsActive) return;
        if (!string.IsNullOrWhiteSpace(value))
        {
            _app.TempRoot = value;
            _settings.Save(_app, _pathConfig);
        }
        // 换了新目录后重新评估是否仍阻断启动（新目录无缓存/匹配 → 立即放行）
        RefreshCacheBlock();
    }

    /// <summary>重新评估临时目录缓存阻断状态：缓存匹配/无缓存/已清理 → 放行；
    /// 仍与当前视频不符 → 保持阻断（启动按钮禁用）。</summary>
    public void RefreshCacheBlock()
    {
        var (s, _) = CheckTempCache(TempRoot);
        CacheBlocked = s == TempCacheStatus.Mismatch;
    }

    public void SetOutputRoot(string path) => OutputRoot = path;

    /// <summary>输出目录改动即持久化到配置文件（否则重启后丢失，输出会错误地回到默认 Output 目录）。
    /// 空值不持久化（清空输入框只是临时禁用启动，重启后仍恢复上次有效目录）。</summary>
    partial void OnOutputRootChanged(string value)
    {
        // 遥控远端时这里显示的是**对方电脑**上的路径，不能写进本机配置
        if (LuminolEngine.RemoteControl.RemoteSession.IsActive) return;
        if (!string.IsNullOrWhiteSpace(value))
        {
            _app.OutputRoot = value;
            _settings.Save(_app, _pathConfig);
        }
    }

    /// <summary>手动导入外部帧文件夹（跳过拆帧）。校验目录存在且有 PNG 帧，否则拒绝。
    /// 帧数统计放后台线程：目录里可能有好几万张 PNG（网络盘更慢），同步统计会卡住界面。</summary>
    public async Task ImportFrameFolderAsync(string dir)
    {
        // 遥控远端：帧文件夹在对方电脑上，目录校验与 PNG 张数统计都只能由远端做
        if (LuminolEngine.RemoteControl.RemoteSession.IsActive)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            await LuminolEngine.RemoteControl.RemoteSession.Current!.SetFramesDirAsync(dir);
            return;
        }
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            _logger.Error("帧文件夹不存在，导入失败");
            return;
        }
        var pngCount = await Task.Run(() => Directory.GetFiles(dir, "*.png").Length);
        if (pngCount == 0)
        {
            _logger.Error("所选文件夹内没有 PNG 帧文件，导入失败");
            return;
        }
        ExternalFramesDir = dir;
        // 帧文件夹没有原视频可提取音频：记录原勾选状态并取消勾选（该开关在帧文件夹模式下同时被禁用）
        _mergeAudioBeforeFrames = MergeAudio;
        MergeAudio = false;
        // 帧文件夹已提供帧：拆帧环节被替代，记录原勾选状态并取消勾选，避免"禁用但仍打勾"
        _splitFramesBeforeFrames = SplitFrames;
        SplitFrames = false;
        _logger.Info($"已导入外部帧文件夹: {dir}（{pngCount} 帧），处理时将跳过拆帧");
    }

    /// <summary>遥控远端时把页面上的帧文件夹状态同步成远端的实际值（路径是对方电脑上的路径，
    /// 本机既不能也无法校验；目录与 PNG 数量的校验由远端 ImportFrameFolderAsync 完成）。</summary>
    public void SetExternalFramesFromRemote(string dir)
    {
        dir ??= "";
        if (ExternalFramesDir == dir) return;
        if (dir.Length == 0) { ExternalFramesDir = ""; return; } // 远端已清除，只同步显示，不动勾选项
        ExternalFramesDir = dir;
        _mergeAudioBeforeFrames = MergeAudio;
        MergeAudio = false;
        _splitFramesBeforeFrames = SplitFrames;
        SplitFrames = false;
        _logger.Info($"已使用远端电脑上的帧文件夹: {dir}");
    }

    /// <summary>清除外部帧文件夹，恢复默认先拆帧。若仍有依赖项勾选而拆分帧未勾选，强制勾选拆分帧保证流程完整。</summary>
    public void ClearExternalFrames()
    {
        ExternalFramesDir = "";
        MergeAudio = _mergeAudioBeforeFrames; // 恢复导入帧文件夹前的勾选状态
        SplitFrames = _splitFramesBeforeFrames; // 恢复导入帧文件夹前的勾选状态
        // 恢复强捆绑：清除外部帧后，若仍勾选了依赖项但拆分帧未勾选，强制勾选拆分帧
        if (!SplitFrames && (SuperResolution || Interpolation || MergeVideo || MergeAudio))
            SplitFrames = true;
        _logger.Info("已取消外部帧文件夹，将按默认流程先拆帧");
    }

    /// <summary>从输入视频拆分音频到 {TempRoot}/audio.flac（按钮调用）</summary>
    public async Task ExtractAudioAsync()
    {
        if (string.IsNullOrEmpty(InputVideo) || !File.Exists(InputVideo))
        {
            _logger.Error("请先选择有效的输入视频");
            return;
        }
        if (Video is null || !Video.HasAudio)
        {
            _logger.Warn("输入视频无音频流，无需提取");
            return;
        }
        Directory.CreateDirectory(TempRoot);
        var outPath = ExtractedAudioPath;
        _logger.Info($"开始提取音频: {Path.GetFileName(InputVideo)} → {Path.GetFileName(outPath)}");
        var args = FFmpegCommandBuilder.ExtractAudio(InputVideo, outPath);
        _logger.Command($"ffmpeg {args}");
        using var cts = new CancellationTokenSource();
        var exit = await _runner.RunAsync(Tools.FFmpegExe, args, ct: cts.Token);
        if (exit == 0 && File.Exists(outPath))
            _logger.Success($"音频提取完成: {outPath}");
        else
            _logger.Error("音频提取失败");
    }

    // ===================== 单文件超分（图片 / 音频，不走完整流水线） =====================
    // 用途：只挑一张图片做超分，或只挑一个音频文件做 AudioSR 超分，不拆帧/不补帧/不合并。
    // 与主管线完全隔离：不读写帧目录与 cache.json，只读 Tools、只写输出目录；
    // 与主管线互斥（共用同一个 ProcessRunner），跑的时候主管线按钮禁用。

    /// <summary>单文件类型：0 = 图片，1 = 音频，2 = 视频音频超分，3 = 视频 HDR</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SfIsImage))]
    [NotifyPropertyChangedFor(nameof(SfIsAudio))]
    [NotifyPropertyChangedFor(nameof(SfIsVideoAudio))]
    [NotifyPropertyChangedFor(nameof(SfIsVideoHdr))]
    [NotifyPropertyChangedFor(nameof(SfOutputText))]
    [NotifyPropertyChangedFor(nameof(SfImageRowVis))]
    [NotifyPropertyChangedFor(nameof(SfAudioRowVis))]
    [NotifyPropertyChangedFor(nameof(SfHdrRowVis))]
    [NotifyPropertyChangedFor(nameof(SfHdrAiVis))]
    [NotifyPropertyChangedFor(nameof(SfStartButtonText))]
    [NotifyPropertyChangedFor(nameof(CanStartSingle))]
    private int _sfKindIndex;

    /// <summary>单文件输入路径（图片或音频，按 <see cref="SfKindIndex"/> 解释）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SfOutputText))]
    [NotifyPropertyChangedFor(nameof(CanStartSingle))]
    private string _sfInput = "";

    /// <summary>图片超分倍率（2/3/4，与超分模型文件名里的 xN 对应）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SfOutputText))]
    private int _sfImageScale = 2;

    /// <summary>图片超分模型（如 realesr-animevideov3-x2）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SfOutputText))]
    [NotifyPropertyChangedFor(nameof(CanStartSingle))]
    private string _sfImageModel = "";

    /// <summary>单文件模式可用的图片模型（按 SfImageScale 过滤，与主管线的 SrModels 互不影响）</summary>
    public ObservableCollection<string> SfImageModels { get; } = new();

    /// <summary>音频超分精度档：fp16（仅 GPU）/ fp32（CPU 也行）</summary>
    [ObservableProperty] private string _sfAudioPrecision = "fp16";

    /// <summary>统一成小写（界面下拉框、手机端遥控、配置里都按 fp16/fp32 比对）</summary>
    partial void OnSfAudioPrecisionChanged(string value)
    {
        var canonical = string.Equals(value, "fp32", StringComparison.OrdinalIgnoreCase) ? "fp32" : "fp16";
        if (!string.Equals(canonical, value, StringComparison.Ordinal)) { SfAudioPrecision = canonical; return; }
        _app.SfAudioPrecision = canonical;
        _settings.Save(_app, _pathConfig);
    }

    partial void OnSfKindIndexChanged(int value)
    {
        _app.SfKindIndex = Math.Clamp(value, 0, 3);
        _settings.Save(_app, _pathConfig);
    }

    partial void OnSfImageModelChanged(string value)
    {
        _app.SfImageModel = value ?? "";
        _settings.Save(_app, _pathConfig);
    }

    /// <summary>单文件任务状态文案（显示在卡片里；详细输出在「进行中」页日志）</summary>
    [ObservableProperty] private string _sfStatus = "";

    /// <summary>单文件任务是否在跑（跑的时候主管线按钮一并禁用，两者共用 ProcessRunner）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    [NotifyPropertyChangedFor(nameof(CanClean))]
    [NotifyPropertyChangedFor(nameof(CanStartSingle))]
    [NotifyPropertyChangedFor(nameof(CanStopSingle))]
    [NotifyPropertyChangedFor(nameof(CanStop))]
    [NotifyPropertyChangedFor(nameof(CanPause))]
    [NotifyPropertyChangedFor(nameof(SfIdle))]
    private bool _sfRunning;

    private CancellationTokenSource? _sfCts;

    /// <summary>AudioSR 进度行里的百分比（形如 "进度 37%"）</summary>
    private static readonly System.Text.RegularExpressions.Regex SfPercentRe =
        new(@"进度\s*(\d+)\s*%", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>NVEncC 进度行里的百分比（形如 "[59.8%] 1000 frames: ..."）</summary>
    private static readonly System.Text.RegularExpressions.Regex SfHdrPercentRe =
        new(@"\[\s*(\d+(?:\.\d+)?)\s*%\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    public bool SfIsImage => SfKindIndex == 0;
    public bool SfIsAudio => SfKindIndex == 1;
    /// <summary>单文件视频音频超分：把视频里的音轨做 AudioSR，再原样封装回视频（视频流不重编码）</summary>
    public bool SfIsVideoAudio => SfKindIndex == 2;
    /// <summary>单文件 HDR：把一个视频整体做 SDR→HDR（NVEncC --vpp-ngx-truehdr）</summary>
    public bool SfIsVideoHdr => SfKindIndex == 3;
    public Microsoft.UI.Xaml.Visibility SfImageRowVis
        => SfIsImage ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility SfAudioRowVis
        => SfIsAudio || SfIsVideoAudio ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public Microsoft.UI.Xaml.Visibility SfHdrRowVis
        => SfIsVideoHdr ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>单文件卡片主按钮文案：按类型区分，避免视频 HDR 也写着"开始超分"</summary>
    public string SfStartButtonText => SfIsVideoHdr ? "开始HDR转换" : SfIsVideoAudio ? "开始音频超分" : "开始超分";

    /// <summary>单文件超分是否可以开始：文件存在、主管线空闲、图片模式还要有模型</summary>
    public bool CanStartSingle
    {
        get
        {
            if (SfRunning || IsProcessing) return false;
            var input = SfInput.Trim().Trim('"');
            if (!File.Exists(input)) return false;
            if (SfIsVideoHdr) return IsHdrEnabled;   // 仅 RTX + NVEncC 可用
            return !SfIsImage || !string.IsNullOrEmpty(SfImageModel);
        }
    }

    public bool CanStopSingle => SfRunning;

    /// <summary>单文件任务空闲（跑的时候把输入框/浏览按钮置灰，避免改到一半的参数被误解为已生效）</summary>
    public bool SfIdle => !SfRunning;

    /// <summary>预测的输出路径（只用于界面显示，不创建任何目录）</summary>
    public string SfOutputText
    {
        get
        {
            var input = SfInput.Trim().Trim('"');
            if (string.IsNullOrEmpty(input)) return "输出：选择文件后自动命名";
            var name = SfIsImage ? SfImageFileName(input)
                : SfIsVideoHdr ? SfVideoHdrFileName(input)
                : SfIsVideoAudio ? SfVideoAudioFileName(input)
                : SfAudioFileName(input);
            return $"输出：{Path.Combine(SfOutputDir(input), name).Replace('\\', '/')}";
        }
    }

    /// <summary>单文件输出目录：优先用主页配置的输出目录，没配就放源文件旁边</summary>
    private string SfOutputDir(string input)
        => string.IsNullOrWhiteSpace(OutputRoot) ? (Path.GetDirectoryName(input) ?? "") : OutputRoot;

    /// <summary>图片输出文件名：{原名}_x{倍率}_{模型}.{扩展名}。
    /// 只保留 realesrgan 能识别的 png/jpg/webp，其余一律按 png 输出（避免"png 数据配 jpg 后缀"）。</summary>
    private string SfImageFileName(string input)
    {
        var ext = Path.GetExtension(input).ToLowerInvariant();
        if (ext == ".jpeg") ext = ".jpg";
        if (ext is not (".png" or ".jpg" or ".webp")) ext = ".png";
        var model = string.IsNullOrEmpty(SfImageModel) ? "realesrgan" : SfImageModel;
        return $"{Path.GetFileNameWithoutExtension(input)}_x{SfImageScale}_{model}{ext}";
    }

    /// <summary>音频输出文件名：{原名}_AudioSR_48k.wav（AudioSR 固定产出 48kHz PCM WAV）</summary>
    private static string SfAudioFileName(string input)
        => $"{Path.GetFileNameWithoutExtension(input)}_AudioSR_48k.wav";

    /// <summary>视频 HDR 输出文件名：{原名}_HDR.mkv（统一 MKV，NVEncC 直接封装）</summary>
    private static string SfVideoHdrFileName(string input)
        => $"{Path.GetFileNameWithoutExtension(input)}_HDR.mkv";

    /// <summary>视频音频超分输出名：来源是 MP4/MOV 就继续用 .mp4（音轨 AAC），其余用 .mkv（PCM 24bit 48kHz）。
    /// 视频流一律 -c:v copy，不重新编码。</summary>
    private static string SfVideoAudioFileName(string input)
    {
        var ext = Path.GetExtension(input).ToLowerInvariant();
        var mp4 = ext is ".mp4" or ".mov" or ".m4v";
        return $"{Path.GetFileNameWithoutExtension(input)}_AudioSR_音频超分{(mp4 ? ".mp4" : ".mkv")}";
    }

    /// <summary>重建单文件模式的图片模型列表：与主管线共用 SrCatalog，按倍率筛、只列已部署引擎。
    /// 列表按算法顺序铺开（同一算法的模型自然连在一起）。</summary>
    private void RefreshSfImageModels()
    {
        var prev = SfImageModel;
        SfImageModels.Clear();
        for (var i = 0; i < SrCatalog.Families.Count; i++)
        {
            foreach (var m in SrCatalog.ModelsFor(i, SfImageScale))
            {
                var exe = SrCommandBuilder.ExeFor(Tools, m);
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe)) SfImageModels.Add(m);
            }
        }

        if (SfImageModels.Contains(prev)) SfImageModel = prev;
        else SfImageModel = SfImageModels.Count > 0 ? SfImageModels[0] : "";
    }

    partial void OnSfImageScaleChanged(int value)
    {
        _app.SfImageScale = Math.Clamp(value, 2, 4);
        _settings.Save(_app, _pathConfig);
        RefreshSfImageModels();
    }

    /// <summary>开始单文件超分：图片走 Real-ESRGAN，音频走 AudioSR</summary>
    public async Task StartSingleFileAsync()
    {
        if (SfRunning) return;
        if (IsProcessing)
        {
            SfStatus = "主管线正在处理，请先等它跑完或点停止";
            _logger.Warn("单文件超分：主管线正在处理中，已忽略本次请求");
            return;
        }
        var input = SfInput.Trim().Trim('"');
        if (!File.Exists(input))
        {
            SfStatus = "请先选择有效的输入文件";
            _logger.Error($"单文件超分：输入文件不存在（{input}）");
            return;
        }

        SfRunning = true;
        // 单文件任务同样重开一段阶段时间线，失败报告里只记本次的
        _stageTimeline.Clear();
        _lastStageText = "";
        _etaStage = ProcessStage.Idle;
        _etaStageStarted = DateTime.Now;
        // 单文件超分不产生帧序列，预览区没有内容可显示：直接关掉并禁用开关
        ShowPreview = false;
        PreviewBlocked = true;
        _sfCts = new CancellationTokenSource();
        var ct = _sfCts.Token;
        // 单文件也走「进行中」页：开始即显示导航并切过去，否则跑起来看不到进度与日志
        Stage = SfIsImage ? ProcessStage.SuperRes
            : (SfIsAudio || SfIsVideoAudio) ? ProcessStage.AudioSr
            : ProcessStage.HdrConverting;
        ProgressPercent = 0;
        ProgressDetail = SfIsImage ? "图片超分中（单文件）"
            : SfIsVideoAudio ? "视频音频超分中（单文件）"
            : SfIsAudio ? "音频超分中（单文件）"
            : "HDR 转换中（单文件）";
        ProcessingStarted?.Invoke();
        try
        {
            if (SfIsImage) await RunSingleImageAsync(input, ct);
            else if (SfIsVideoHdr) await RunSingleVideoHdrAsync(input, ct);
            else if (SfIsVideoAudio) await RunSingleVideoAudioAsync(input, ct);
            else await RunSingleAudioAsync(input, ct);
        }
        catch (OperationCanceledException)
        {
            SfStatus = "已停止";
            _logger.Warn("单文件超分已停止");
        }
        catch (Exception ex)
        {
            SfStatus = "失败，详见「进行中」页日志";
            _logger.Error($"单文件超分异常：{ex.Message}");
            WriteSingleFileFailureReport(SfIsImage ? "图片超分异常" : SfIsVideoHdr ? "HDR 重建异常" : "音频超分异常", ex.Message, ex);
        }
        finally
        {
            SfRunning = false;
            PreviewBlocked = false;
            _sfCts?.Dispose();
            _sfCts = null;
            Stage = ProcessStage.Idle;
            ProgressPercent = 0;
            SingleFileFinished?.Invoke(SfStatus.StartsWith("完成：", StringComparison.Ordinal));
        }
    }

    /// <summary>停止单文件超分（取消令牌先走 CancellationToken，再兜底杀掉当前工具进程）</summary>
    public void StopSingleFile()
    {
        try { _sfCts?.Cancel(); } catch { }
        _runner.KillCurrent();
    }

    /// <summary>单张图片超分：按所选模型分派到对应 ncnn 引擎，-i/-o 都是图片文件</summary>
    private async Task RunSingleImageAsync(string input, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(SfImageModel))
        {
            SfStatus = "没有可用的超分模型（请检查 Tools 里的模型目录）";
            _logger.Error("单文件超分：图片模型列表为空");
            WriteSingleFileFailureReport("图片超分", "没有可用的超分模型");
            return;
        }
        var srExe = SrCommandBuilder.ExeFor(Tools, SfImageModel);
        if (string.IsNullOrEmpty(srExe) || !File.Exists(srExe))
        {
            SfStatus = $"模型 {SfImageModel} 对应的超分引擎没有部署（{Path.GetFileName(srExe)}）";
            _logger.Error($"单文件超分：找不到 {SfImageModel} 对应的引擎 exe");
            WriteSingleFileFailureReport("图片超分", $"引擎未部署：{srExe}");
            return;
        }
        var outPath = Path.Combine(SfOutputDir(input), SfImageFileName(input));
        var outDir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

        SfStatus = "图片超分中…";
        _logger.Info($"单文件超分（图片）开始：{Path.GetFileName(input)} → {Path.GetFileName(outPath)}"
            + $"（模型 {SfImageModel}，×{SfImageScale}）");
        // 高级性能选项与主管线保持一致：四段线程 -j、降低画质 -u、CPU 处理 -g -1、流水线 GPU 在单文件模式同样生效
        var jThreads = $"{Math.Clamp(SrDecodeThreads, 1, 32)}:{Math.Clamp(SrEncodeThreads, 1, 32)}:{Math.Clamp(SrEncodeThreads, 1, 32)}";
        var args = SrCommandBuilder.Build(SfImageModel, SfImageScale, input, outPath, jThreads, LowerQualityForVram, useCpu: UseCpuProcessing,
            gpuIndex: Math.Clamp(PipelineGpuIndex, 0, 8));
        _logger.Command($"{Path.GetFileName(srExe)} {args}");
        var exit = await _runner.RunAsync(srExe, args, ct: ct);

        if (exit == 0 && File.Exists(outPath))
        {
            var mb = new FileInfo(outPath).Length / 1024.0 / 1024.0;
            SfStatus = $"完成：{outPath}";
            _logger.Success($"单文件超分（图片）完成：{outPath}（{mb:F1} MB）");
        }
        else
        {
            SfStatus = "图片超分失败，详见「进行中」页日志";
            _logger.Error($"单文件超分（图片）失败（退出码 {exit}）");
            WriteSingleFileFailureReport("图片超分失败", $"退出码 {exit}");
        }
    }

    /// <summary>单个视频 HDR 转换：
    /// NVIDIA RTX 用 NVEncC --vpp-ngx-truehdr 一条命令完成解码 → 色调映射 → 硬件编码；
    /// 其它显卡用 HDRTVNet++ ONNX + DirectML 做 AI 重建后编码为 HDR10。</summary>
    private async Task RunSingleVideoHdrAsync(string input, CancellationToken ct)
    {
        var dir = SfOutputDir(input);
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        var output = Path.Combine(dir, SfVideoHdrFileName(input));

        if (Gpu.SupportsHdr && Tools.NvEncExists)
        {
            await RunSingleVideoHdrNvAsync(input, output, ct);
            return;
        }

        if (HdrAiConverter.IsAvailable(Tools))
        {
            _logger.Info($"单文件 AI HDR 开始：{Path.GetFileName(input)}（HDRTVNet++ / DirectML）");
            SfStatus = "HDR 重建中… 0%";
            var total = 0L;
            var ok = await HdrAiConverter.ConvertAsync(Tools, input, output, HdrAiStrength, (done, count) =>
            {
                if (count > 0) total = count;
                _dispatcherQueue.TryEnqueue(() =>
                {
                    SfStatus = total > 0
                        ? $"HDR 重建中… {done * 100 / total}%"
                        : $"HDR 重建中… 已处理 {done} 帧";
                    if (total > 0) ProgressPercent = done * 100.0 / total;
                });
            }, _logger, ct);

            if (!ok)
            {
                // 用户点停止：按「已停止」处理，不写 ERROR 报告
                if (ct.IsCancellationRequested)
                {
                    SfStatus = "已停止";
                    _logger.Warn("单文件 AI HDR 已停止（用户中止）");
                    return;
                }
                SfStatus = "HDR 重建失败，详见「进行中」页日志";
                _logger.Error("单文件 AI HDR 失败");
                WriteSingleFileFailureReport("HDR 重建失败");
                return;
            }
            ProgressPercent = 100;
            SfStatus = $"完成：{output}";
            _logger.Success($"单文件 AI HDR 完成: {output}");
            return;
        }

        SfStatus = "当前显卡不支持 N 卡 HDR，且未安装 AI HDR 模型";
        _logger.Error("单文件 HDR：既没有可用的 RTX + NVEncC，也没有 Tools/HDRTVNet 模型");
        WriteSingleFileFailureReport("HDR 转换无法开始", "既没有可用的 RTX + NVEncC，也没有 AI HDR 模型");
    }

    private async Task RunSingleVideoHdrNvAsync(string input, string output, CancellationToken ct)
    {
        var args = NvEncCommandBuilder.Build(input, output, HdrSaturation, HdrContrast);
        _logger.Info($"单文件 HDR 开始：{Path.GetFileName(input)}（饱和度 {HdrSaturation} / 对比度 {HdrContrast}）");
        _logger.Command($"NVEncC64 {args}");
        SfStatus = "HDR 转换中… 0%";

        var exit = await _runner.RunAsync(Tools.NvEncExe, args, onLine: line =>
        {
            var m = SfHdrPercentRe.Match(line);
            if (!m.Success) return;
            var pct = m.Groups[1].Value;
            var pctValue = double.TryParse(pct, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : 0;
            // 回调在后台线程：改属性必须调度回 UI 线程
            _dispatcherQueue.TryEnqueue(() =>
            {
                SfStatus = $"HDR 转换中… {pct}%";
                ProgressPercent = pctValue;
            });
        }, ct: ct);

        if (exit != 0 || !File.Exists(output))
        {
            SfStatus = $"HDR 转换失败（退出码 {exit}），详见「进行中」页日志";
            _logger.Error($"单文件 HDR 失败（退出码 {exit}）");
            WriteSingleFileFailureReport("HDR 转换失败", $"退出码 {exit}");
            return;
        }
        ProgressPercent = 100;
        SfStatus = $"完成：{output}";
        _logger.Success($"单文件 HDR 完成: {output}");
    }

    /// <summary>单个音频文件超分：ffmpeg 转 48kWAV → audiosr_onnx.py → 把结果复制到输出目录</summary>
    private async Task RunSingleAudioAsync(string input, CancellationToken ct)
    {
        var work = Path.Combine(TempRoot, "single_file");
        try
        {
            var outWav = await RunSingleAudioSrCoreAsync(input, work, "音频", ct);
            if (outWav is null) return;

            var final = Path.Combine(SfOutputDir(input), SfAudioFileName(input));
            var outDir = Path.GetDirectoryName(final);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            File.Copy(outWav, final, overwrite: true);
            var mb = new FileInfo(final).Length / 1024.0 / 1024.0;
            SfStatus = $"完成：{final}";
            _logger.Success($"单文件超分（音频）完成：{final}（{mb:F1} MB，48kHz WAV）");
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        }
    }

    /// <summary>视频音频超分：把视频里的音轨做 AudioSR，再把结果封装回原视频（视频流 -c:v copy 不重编码）。
    /// MP4/MOV 输出 .mp4 + AAC；其它容器输出 .mkv + PCM 24bit 48kHz（并保留内嵌字幕）。</summary>
    private async Task RunSingleVideoAudioAsync(string input, CancellationToken ct)
    {
        var work = Path.Combine(TempRoot, "single_file_video");
        try
        {
            var outWav = await RunSingleAudioSrCoreAsync(input, work, "视频音频", ct);
            if (outWav is null) return;

            var final = Path.Combine(SfOutputDir(input), SfVideoAudioFileName(input));
            var outDir = Path.GetDirectoryName(final);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

            var mp4 = final.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
            var args = mp4
                ? $"-y -i \"{input}\" -i \"{outWav}\" -map 0:v:0 -map 1:a:0 -map_metadata 0 " +
                  $"-c:v copy -c:a aac -b:a 320k -movflags +faststart \"{final}\""
                : $"-y -i \"{input}\" -i \"{outWav}\" -map 0:v:0 -map 1:a:0 -map 0:s? -map_metadata 0 " +
                  $"-c:v copy -c:a pcm_s24le -c:s copy \"{final}\"";

            SfStatus = "音频超分完成，封装回视频…";
            _logger.Info($"单文件视频音频超分：把 48kHz 音轨封装回视频（视频流不重编码）→ {Path.GetFileName(final)}");
            _logger.Command($"ffmpeg {args}");
            var exit = await _runner.RunAsync(Tools.FFmpegExe, args, ct: ct);
            if (exit != 0 || !File.Exists(final))
            {
                SfStatus = "封装回视频失败，详见「进行中」页日志";
                _logger.Error($"单文件视频音频超分：封装失败（退出码 {exit}）");
                WriteSingleFileFailureReport("视频音频超分封装失败", $"退出码 {exit}");
                return;
            }

            var mb = new FileInfo(final).Length / 1024.0 / 1024.0;
            SfStatus = $"完成：{final}";
            _logger.Success($"单文件视频音频超分完成：{final}（{mb:F1} MB，视频流未重编码，音轨 48kHz）");
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        }
    }

    /// <summary>单文件 AudioSR 公共流程（音频文件 / 视频音轨通用）：
    /// 转 48kHz WAV → audiosr_onnx.py → 返回超分后的 WAV 路径；失败返回 null（状态与报告已写好）。</summary>
    private async Task<string?> RunSingleAudioSrCoreAsync(string input, string work, string label, CancellationToken ct)
    {
        // CPU 处理模式下只能用 FP32（FP16 权重包只能在 GPU 上跑），这里再兜一道
        var precision = (UseCpuProcessing || string.Equals(SfAudioPrecision, "fp32", StringComparison.OrdinalIgnoreCase)) ? "fp32" : "fp16";
        var packText = precision == "fp16" ? "FP16 低精度性能模式" : "FP32 高精度完美模式";

        if (!Tools.AudioSrScriptExists)
        {
            SfStatus = "AudioSR 驱动脚本缺失";
            _logger.Error($"单文件{label}超分：未找到驱动脚本 {Tools.AudioSrScript}");
            WriteSingleFileFailureReport($"{label}超分", "AudioSR 驱动脚本缺失");
            return null;
        }
        if (!Tools.AudioSrPackExists(precision))
        {
            SfStatus = $"{packText} 的权重包不完整";
            _logger.Error($"单文件{label}超分：{packText} 的权重包不完整（{Tools.AudioSrModelsFor(precision)}）");
            WriteSingleFileFailureReport($"{label}超分", $"{packText} 的权重包不完整");
            return null;
        }

        var inWav = Path.Combine(work, "audiosr_in_48k.wav");
        var outWav = Path.Combine(work, "audiosr_out_48k.wav");
        Directory.CreateDirectory(work);

        SfStatus = "音轨转 48kHz WAV…";
        _logger.Info($"单文件{label}超分开始：{Path.GetFileName(input)}（{packText}）");
        var convArgs = FFmpegCommandBuilder.ToWav48k(input, inWav);
        _logger.Command($"ffmpeg {convArgs}");
        var convExit = await _runner.RunAsync(Tools.FFmpegExe, convArgs, ct: ct);
        if (convExit != 0 || !File.Exists(inWav) || new FileInfo(inWav).Length < 1024)
        {
            SfStatus = $"{label}没有可用的音轨（可能不含音频流）";
            _logger.Error($"单文件{label}超分：读取音轨失败（退出码 {convExit}）");
            WriteSingleFileFailureReport($"{label}转码失败", $"退出码 {convExit}");
            return null;
        }

        var py = File.Exists(Tools.PortablePythonExe) ? Tools.PortablePythonExe : "python";
        var args = AudioSrCommandBuilder.Build(Tools.AudioSrScript, inWav, outWav,
            Tools.AudioSrModelsFor(precision), UseCpuProcessing);
        _logger.Command($"python {args}");
        SfStatus = "音频超分中… 0%";
        // 后端由脚本打印，出现后补进状态文字（如「音频超分中… 42%（CUDA）」）
        var backendTag = "";
        var exit = await _runner.RunAsync(py, args, onLine: line =>
        {
            // 回调在后台线程：改属性必须调度回 UI 线程
            var m = SfPercentRe.Match(line);
            if (m.Success)
            {
                var pct = m.Groups[1].Value;
                var tag = backendTag;
                _dispatcherQueue.TryEnqueue(() =>
                {
                    SfStatus = $"音频超分中… {pct}%{tag}";
                    if (int.TryParse(pct, out var v)) ProgressPercent = v;
                });
            }
            else if (line.Contains("后端 CUDA", StringComparison.OrdinalIgnoreCase))
            {
                backendTag = "（CUDA）";
                _logger.Success("单文件音频超分推理后端：CUDA（NVIDIA GPU）");
            }
            else if (line.Contains("后端 DirectML", StringComparison.OrdinalIgnoreCase))
            {
                backendTag = "（DirectML）";
                _logger.Success("单文件音频超分推理后端：DirectML（GPU）");
            }
            else if (line.Contains("后端 CPU", StringComparison.OrdinalIgnoreCase))
            {
                backendTag = "（CPU）";
                _logger.Warn("单文件音频超分推理后端：CPU（显卡后端不可用或权重包只允许 CPU），速度明显慢于显卡");
            }
        }, ct: ct);

        if (exit != 0 || !File.Exists(outWav))
        {
            SfStatus = "音频超分失败，详见「进行中」页日志";
            _logger.Error($"单文件{label}超分失败（退出码 {exit}）");
            WriteSingleFileFailureReport("音频超分失败", $"退出码 {exit}");
            return null;
        }
        ProgressPercent = 100;
        return outWav;
    }

    // ===================== 勾选联动 =====================
    // 规则（未导入外部帧时）：
    //   勾选 超分/补帧/合并视频/合并原音频 → 自动勾选拆分帧
    //   取消 拆分帧 → 自动取消所有依赖项
    //   SDR→HDR 依赖 合并视频
    // 导入外部帧后解除与拆分帧的强捆绑：补帧/超分/合并可单独勾选运行，不再强制勾选拆分帧

    partial void OnSplitFramesChanged(bool value)
    {
        // 导入外部帧后解除强捆绑：取消拆分帧不影响其他选项（帧已由外部导入提供）
        if (HasExternalFrames) return;
        if (!value)
        {
            // 取消拆分帧 → 取消所有依赖项
            _superResolution = false; OnPropertyChanged(nameof(SuperResolution));
            _interpolation = false; OnPropertyChanged(nameof(Interpolation));
            _mergeVideo = false; OnPropertyChanged(nameof(MergeVideo));
            _mergeAudio = false; OnPropertyChanged(nameof(MergeAudio));
            _sdrToHdr = false; OnPropertyChanged(nameof(SdrToHdr));
        }
        UpdateWarnings();
        PersistStepFlags();
    }

    partial void OnSuperResolutionChanged(bool value)
    {
        if (value && !HasExternalFrames) SplitFrames = true; // 强制勾选拆分帧（用属性 setter 触发通知，否则 UI 不刷新）
        UpdateWarnings();
        PersistStepFlags();
    }

    partial void OnInterpolationChanged(bool value)
    {
        if (value && !HasExternalFrames) SplitFrames = true; // 强制勾选拆分帧（用属性 setter 触发通知，否则 UI 不刷新）
        UpdateWarnings();
        PersistStepFlags();
    }

    partial void OnMergeVideoChanged(bool value)
    {
        if (value && !HasExternalFrames) SplitFrames = true; // 强制勾选拆分帧（用属性 setter 触发通知，否则 UI 不刷新）
        UpdateWarnings();
        PersistStepFlags();
    }

    partial void OnIfMultiplierChanged(int value)
    {
        _app.DefaultIfMultiplier = value;
        _settings.Save(_app, _pathConfig);
        UpdateWarnings();
    }

    partial void OnTargetFpsChanged(double value)
    {
        // 目标帧率与倍率互斥（目标帧率优先）；即时落盘，下次启动恢复
        _app.TargetFps = value;
        _settings.Save(_app, _pathConfig);
        UpdateWarnings();
    }

    partial void OnIfModelChanged(string value)
    {
        // v2/v3 老模型仅支持 2 倍补帧：锁定倍率并强制 x2；模型即时保存到配置
        RefreshIfMultiplierLock(value);
        // FSR 3.1 会限制倍率档位并禁用目标帧率：相关派生属性一起刷新
        OnPropertyChanged(nameof(IsFsrIfModel));
        OnPropertyChanged(nameof(IfMultiplierOptions));
        // 选了 DLSS（整段视频级处理）→ 涡轮无法并行：自动关闭并禁用
        if (DlssSelected && TurboMode) TurboMode = false;
        OnPropertyChanged(nameof(DlssSelected));
        OnPropertyChanged(nameof(TurboEnabled));
        OnPropertyChanged(nameof(TurboPanelOpacity));
        // FSR / DLSS 走外部工具，不用线程参数：数值显示 0 并禁用滑块
        OnPropertyChanged(nameof(IfUsesExternalEngine));
        OnPropertyChanged(nameof(IfThreadsEnabled));
        OnPropertyChanged(nameof(IfDecodeText));
        OnPropertyChanged(nameof(IfEncodeText));
        OnPropertyChanged(nameof(IfThreadsOpacity));
        OnPropertyChanged(nameof(IfThreadsSliderMin));
        OnPropertyChanged(nameof(IfDecodeThreadsSlide));
        OnPropertyChanged(nameof(IfEncodeThreadsSlide));
        OnPropertyChanged(nameof(TargetFpsActive));
        OnPropertyChanged(nameof(TargetFpsEnabled));
        OnPropertyChanged(nameof(TargetFpsRowVis));
        OnPropertyChanged(nameof(IfMultiplierEnabled));
        OnPropertyChanged(nameof(TargetFpsText));
        OnPropertyChanged(nameof(EffectiveRatio));
        OnPropertyChanged(nameof(EffectiveOutFps));
        OnPropertyChanged(nameof(ExpectedIfFrames));
        OnPropertyChanged(nameof(FinalOutputName));
        // 开启 TensorRT 后会把模型清空等用户重选，别把空值覆盖掉配置里的默认模型
        if (!string.IsNullOrEmpty(value)) _app.DefaultIfModel = value;
        _settings.Save(_app, _pathConfig);
        UpdateWarnings();
    }

    /// <summary>仅支持 ×2 的补帧模型（v2/v3 老模型）：锁定倍率并强制 x2；
    /// FSR 3.1 只允许 ×2/×4，不锁倍率但把其他档位纠正回 2（显式调用，不依赖属性通知时序）</summary>
    public void RefreshIfMultiplierLock(string model)
    {
        var oldModel = model.StartsWith("rife-v", StringComparison.OrdinalIgnoreCase)
            && !model.StartsWith("rife-v4", StringComparison.OrdinalIgnoreCase);
        IfMultiplierLocked = oldModel;
        if (oldModel)
        {
            if (IfMultiplier != 2) IfMultiplier = 2;
            if (TargetFps > 0) TargetFps = 0;   // 目标帧率输入行已隐藏，清掉旧值避免留下"已忽略"提示
            return;
        }
        // FSR 3.1 Frame Generation 原生只有 2x；4x 由两次 2x 串联得到，3x/5x 不支持
        if (VfiCatalog.IsFsrModel(model))
        {
            if (IfMultiplier != 2 && IfMultiplier != 4) IfMultiplier = 2;
            if (TargetFps > 0) TargetFps = 0;   // 同上：FSR 不支持目标帧率
        }
        else if (string.IsNullOrEmpty(model) && TargetFps > 0)
        {
            TargetFps = 0;                       // 未选模型（如开启 TensorRT 后）也不保留手动帧率
        }
    }

    partial void OnSrModelChanged(string value)
    {
        // 开启 TensorRT 后会把模型清空等用户重选，别把空值覆盖掉配置里的默认模型
        if (!string.IsNullOrEmpty(value)) _app.DefaultSrModel = value;
        _settings.Save(_app, _pathConfig);

        // 选了 DLSS（整段视频级处理）→ 涡轮无法并行：自动关闭并禁用
        if (DlssSelected && TurboMode) TurboMode = false;
        OnPropertyChanged(nameof(DlssSelected));
        OnPropertyChanged(nameof(TurboEnabled));
        OnPropertyChanged(nameof(TurboPanelOpacity));
        // FSR / DLSS 走外部工具，不用 NCNN 线程参数：数值显示 0 并禁用滑块
        OnPropertyChanged(nameof(SrUsesExternalEngine));
        OnPropertyChanged(nameof(SrThreadsEnabled));
        OnPropertyChanged(nameof(SrDecodeText));
        OnPropertyChanged(nameof(SrEncodeText));
        OnPropertyChanged(nameof(SrThreadsOpacity));
        OnPropertyChanged(nameof(SrThreadsSliderMin));
        OnPropertyChanged(nameof(SrDecodeThreadsSlide));
        OnPropertyChanged(nameof(SrEncodeThreadsSlide));

        // 单倍率模型的权重自带倍率（Real-ESRGAN / waifu2x / RealSR / SRMD 都是"一个模型对应一个倍率"）：
        // 模型变了就把倍率同步过去。否则从 ×3/×4 切到 waifu2x（只有 ×2）时，倍率框和「输出分辨率」
        // 还停在旧值，看起来像提示不刷新，实际是按错误的倍率在显示。
        var scales = SrCatalog.ScalesOf(value);
        if (scales.Count == 1 && scales[0] != SrScale)
        {
            SrScale = scales[0];   // 触发 OnSrScaleChanged → 输出分辨率/成片名等通知
            return;
        }

        // 倍率没变也要通知一次：模型与倍率可能同时被刷新，确保「输出分辨率/成片名」跟着重算
        OnPropertyChanged(nameof(OutputResolutionText));
        OnPropertyChanged(nameof(FinalOutputName));
    }

    partial void OnSrScaleChanged(int value)
    {
        // 当前算法不支持这个倍率（如 RealSR 只有 4x、waifu2x 只有 2x）→ 退回它最接近的档位。
        // 否则模型列表会变空，下拉框看起来像坏了。赋新值会再进一次本方法，届时已合法，不会死循环。
        var supported = SupportedSrScales();
        if (supported.Count > 0 && !supported.Contains(value))
        {
            SrScale = supported.OrderBy(x => Math.Abs(x - value)).First();
            return;
        }

        RefreshSrModels();
        _app.DefaultSrScale = value;
        _settings.Save(_app, _pathConfig);
        UpdateWarnings();
    }

    partial void OnMergeAudioChanged(bool value)
    {
        if (value)
        {
            if (!HasExternalFrames) SplitFrames = true; // 强制勾选拆分帧（用属性 setter 触发通知，否则 UI 不刷新）
            if (Video is null || !Video.HasAudio)
                _logger.Warn("输入视频无音频流，合并原音频将无效");
        }
        UpdateWarnings();
        PersistStepFlags();
    }

    partial void OnSdrToHdrChanged(bool value)
    {
        if (value && !IsHdrEnabled)
        {
            _logger.Warn($"当前显卡 {Gpu.Name} 不支持 NVEncC 的 SDR→HDR，且未安装 AI HDR 模型，HDR 选项将被忽略");
        }
        else if (value && !Gpu.SupportsHdr)
        {
            _logger.Info($"当前显卡 {Gpu.Name} 非 RTX：SDR→HDR 将使用 AI 模型（HDRTVNet++）重建");
        }
        else if (value && !Tools.NvEncExists)
        {
            _logger.Warn("NVEncC64 未安装，HDR 转换无法执行，将仅输出 SDR");
        }
        OnPropertyChanged(nameof(HdrAiStrengthVis));
        OnPropertyChanged(nameof(HdrNvEncVis));
        PersistStepFlags();
    }

    /// <summary>把当前勾选的处理步骤整体写回 appsettings.json（任一勾选变化即自动保存，重启后按此恢复）。
    /// 导入外部帧文件夹时的勾选是临时状态（清空后即恢复原值），不写入默认步骤。</summary>
    private void PersistStepFlags()
    {
        if (HasExternalFrames) return;
        _app.DefaultSplitFrames = SplitFrames;
        _app.DefaultSuperResolution = SuperResolution;
        _app.DefaultInterpolation = Interpolation;
        _app.DefaultMergeVideo = MergeVideo;
        _app.DefaultMergeAudio = MergeAudio;
        _app.DefaultSdrToHdr = SdrToHdr;
        _settings.Save(_app, _pathConfig);
    }

    private void UpdateWarnings()
    {
        var (level, text) = ComputeGpuStatus();
        GpuStatusLevel = level;
        GpuStatusText = text;
        // 补帧卡片里的状态小字：红色提示在"不再爆红"勾选时以黄色代替（颜色由 VramWarningBrush 控制），不勾选保持红色
        VramWarning = text;

        var warns = new System.Text.StringBuilder();
        if (Gpu.VramMB > 0)
            warns.AppendLine($"当前显卡: {Gpu.Name} ({(int)Math.Round(Gpu.VramMB / 1024.0)}GB)");

        // 估算临时文件峰值占用：按实测 PNG 体积 ~1.5 字节/像素算（1080p≈3MB/帧，4K≈12MB/帧）。
        // 旧算法一律按「输入 2MB + 超分 8MB + 补帧 8MB×倍率」相加，1080p 会被高估、
        // 4K 又会被低估，长视频能算出上千 GB 的离谱数字。这里按真实输出分辨率算三批帧：
        // 拆帧（源分辨率）、超分帧（输出分辨率）、补帧输出（输出分辨率，按补帧后总帧数）。
        if (Video is not null && Video.IsValid && Video.TotalFrames > 0)
        {
            var outW = SuperResolution ? Video.Width * SrScale : Video.Width;
            var outH = SuperResolution ? Video.Height * SrScale : Video.Height;
            const double BytesPerPixel = 1.5;
            double MbPerFrame(int w, int h) => w * (double)h * BytesPerPixel / (1024 * 1024);

            var srcMb = Video.TotalFrames * MbPerFrame(Video.Width, Video.Height);
            var srMb = SuperResolution ? Video.TotalFrames * MbPerFrame(outW, outH) : 0;
            var ifMb = Interpolation ? ExpectedIfFrames * MbPerFrame(outW, outH) : 0;
            var peakMb = srcMb + srMb + ifMb;
            warns.AppendLine(peakMb >= 1024 * 1024
                ? $"预计临时文件峰值占用: {peakMb / 1024 / 1024:F2} TB"
                : peakMb >= 1024
                    ? $"预计临时文件峰值占用: {peakMb / 1024:F1} GB"
                    : $"预计临时文件峰值占用: {peakMb:F0} MB");
        }

        if (!Tools.CoreToolsOk)
            warns.AppendLine("[缺少核心工具] FFmpeg/RealESRGAN/RIFE 未就绪，请检查 Tools 目录");

        if (Video is { IsValid: true, IsVariableFrameRate: true })
            warns.AppendLine("[动态帧率] 当前视频是 VFR（帧间隔不固定），启动处理前会自动转换为静态帧率（CFR）");

        Warnings = warns.ToString().TrimEnd();
    }

    // ===================== 模型列表 =====================

    /// <summary>重建超分模型列表：按「当前算法 + 当前倍率」筛，且只列出本机已部署的引擎，
    /// 避免列出选了也跑不了的模型。</summary>
    private void RefreshSrModels()
    {
        var prev = SrModel;
        SrModels.Clear();
        foreach (var m in SrCatalog.ModelsFor(SrEngineIndex, SrScale))
        {
            // DLSS 没有 ncnn 引擎/模型文件：可用时（NVEncC 已部署）直接列出；
            // 检测到 NVIDIA 显卡时按代际过滤（DLSS 3→RTX20+、4→RTX40+、5→RTX50+）
            if (SrCatalog.IsDlss(m))
            {
                if (!DlssAvailable) continue;
                var v = SrCatalog.Find(m)?.Variant;
                // --force-dlss（测试）时跳过代际过滤，便于在低代 NVIDIA 卡上验证命令与报错路径
                if (!Easy4K.LuminolEngine.ProcessingOrchestrator.ForceDlssForTesting
                    && Gpu.IsNvidia && Gpu.Series > 0 && v is not null && !v.SupportsGpu(Gpu.Series)) continue;
                SrModels.Add(m);
                continue;
            }
            var exe = SrCommandBuilder.ExeFor(Tools, m);
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe)) SrModels.Add(m);
        }

        // 优先恢复原选择；切算法后原模型通常不在新列表里，这时落到第一个
        if (SrModels.Contains(prev)) SrModel = prev;
        else if (SrModels.Count > 0) SrModel = SrModels[0];
        else SrModel = "";
    }

    /// <summary>补帧「种类」索引（模型族，取值见 VfiCatalog.Families）：
    /// 0 = NCNN-RIFE（Vulkan，全显卡通用）；1 起是 PyTorch 各模型族（仅 NVIDIA）。
    /// 「种类」选族，「模型」选该族下的具体版本。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IfFamilyScene))]
    [NotifyPropertyChangedFor(nameof(IfSceneText))]
    private int _ifEngineIndex;

    /// <summary>补帧种类名称（UI「种类」下拉框用）</summary>
    public IReadOnlyList<string> IfEngines => UseTensorRt ? VfiCatalog.TensorRtFamilyLabels : VfiCatalog.FamilyLabels;

    /// <summary>当前种类的整体说明（面板右下角兜底文案）</summary>
    public string IfFamilyScene => VfiCatalog.At(IfEngineIndex)?.Scene ?? "";

    /// <summary>当前所选补帧模型（版本）适合的场景 + 推荐星级，显示在补帧设置面板右下角。
    /// PyTorch 各版本有自己的说明与星级；NCNN-RIFE 是扫目录出来的模型文件，回落到该族的整体说明与星级。</summary>
    public string IfSceneText
    {
        get
        {
            var scene = VfiCatalog.SceneOf(IfModel) ?? IfFamilyScene;
            var stars = VfiCatalog.StarsOf(IfModel);
            if (stars == 0) stars = VfiCatalog.At(IfEngineIndex)?.Stars ?? 0;
            if (string.IsNullOrEmpty(scene)) return "";
            return stars > 0 ? $"{scene} · {ModelRating.Stars(stars)}" : scene;
        }
    }

    /// <summary>获取当前种类下的补帧模型（版本）列表；NCNN-RIFE 是运行时扫 rife-ncnn-vulkan 模型目录。</summary>
    public IReadOnlyList<string> GetIfModels()
    {
        if (IfEngineIndex == 0)
        {
            var all = RifeCommandBuilder.ListModels(Tools.RifeModelsRoot);
            var preferred = RifeCommandBuilder.PreferredModels.Intersect(all).ToList();
            var rest = all.Except(preferred).ToList();
            return preferred.Concat(rest).ToList();
        }
        var family = VfiCatalog.At(IfEngineIndex);
        if (family is null) return Array.Empty<string>();
        // 开启 TensorRT 时只保留支持加速的种类（PyTorch 轨补帧）
        if (UseTensorRt && !family.SupportsTensorRt) return Array.Empty<string>();

        // DLSS 族按显卡代际过滤（DLSS 3→RTX20+、4→RTX40+、5→RTX50+）；其它族 MinSeries=0 不受影响
        var variants = family.Variants;
        // FSR 3.1 族：工具没部署时不列出（A/N/Intel 通用，不看显卡代际）
        if (variants.Any(v => v.IsFsr) && !File.Exists(Tools.Fsr3UpscalerExe))
            return Array.Empty<string>();
        if (!Easy4K.LuminolEngine.ProcessingOrchestrator.ForceDlssForTesting
            && Gpu.IsNvidia && Gpu.Series > 0)
        {
            if (variants.Any(v => v.IsDlss))
                variants = variants.Where(v => v.SupportsGpu(Gpu.Series)).ToList();
        }
        return variants.Select(v => v.Name).ToList();
    }

    /// <summary>PyTorch 轨补帧工具是否就绪（python-torch + vfi_driver.py；不看显卡）</summary>
    public bool VfiTorchToolsReady => Tools.VfiTorchReady;

    /// <summary>PyTorch 轨补帧能否真正使用：工具就绪 + 必须是 NVIDIA 显卡（依赖 cupy/CUDA）</summary>
    public bool VfiTorchUsable => Tools.VfiTorchReady && _gpu?.IsNvidia == true;

    /// <summary>DLSS 超分 / DLSS 补帧能否使用：当前为 UI 预览临时放开，只要求 NVEncC 已部署。
    /// 正式限制应恢复为「NVIDIA RTX（NGX）」，见 DlssAvailable 的原始条件。
    /// 启动参数 --force-dlss 仍保留，用于强制走 DLSS 命令做失败路径测试。</summary>
    public bool DlssAvailable => Tools.NvEncExists;

    public string DlssHint => DlssAvailable
        ? "DLSS 走 NVEncC 的 NGX VSR / NVOF FRUC（视频级处理）。代际支持：DLSS 3 需 RTX 20+，DLSS 4 需 RTX 40+，DLSS 5 需 RTX 50+；检测到 NVIDIA 显卡时会自动隐藏不支持的档位。"
        : "DLSS 超分/补帧需要 NVEncC（Tools\\NVEncC-7）；缺少时无法使用。";

    /// <summary>配置里的默认补帧模型（NCNN 引擎优先选中它）</summary>
    public string DefaultIfModel => _app.DefaultIfModel;

    // ===================== 处理流程 =====================

    /// <summary>自定义输出文件名的启动前校验。返回 null = 没问题；否则是要展示给用户的错误文案。</summary>
    private string? CheckCustomOutputNameError()
    {
        if (!CustomOutputNameEnabled || !HasValidVideo) return null;
        var name = CustomOutputFileName;
        if (name.Length == 0)
        {
            return "已勾选「自定义输出文件名」，但文件名为空或只包含无效字符。\n\n"
                + "请填写文件名，或取消勾选改用 Easy4K 自动命名。";
        }
        if (string.IsNullOrWhiteSpace(OutputRoot)) return null;
        return File.Exists(Path.Combine(OutputRoot, name))
            ? $"产出文件名重复：输出目录中已存在「{name}」。\n\n"
                + "请修改自定义输出文件名，或先把已有文件改名/移走后再开始处理。"
            : null;
    }

    /// <summary>阻塞式拦截自定义文件名问题：返回 true = 已拦截并已弹窗。点「开始处理」时最先调用。</summary>
    private bool BlockOnCustomOutputNameError()
    {
        var msg = CheckCustomOutputNameError();
        if (msg is null) return false;
        _logger.Error($"无法启动：{msg.Replace("\n\n", " ")}");
        StartFailed?.Invoke(msg);
        return true;
    }

    /// <summary>启动前确认流程（顺序执行）：
    /// 0) 自定义输出文件名重复/为空 → 立即弹窗提示并阻断（不跑处理前测试、不切「进行中」页）；
    /// 1) 检测到动态帧率 → 提示改用 PR / 剪映转成静态帧率，用户取消则阻断启动；
    /// 2) 临时目录有旧文件/缓存不符 → 弹窗引导（重新选择临时目录/清理缓存/取消），未解决则阻断启动；
    /// 3) CPU 处理模式开启 → 弹最终警告"不建议开启 CPU 处理"，取消则不启动。
    /// 弹窗由 MainWindow 弹出并处理，处理完成后回调 DialogResult 唤醒本流程继续。</summary>
    public async Task<bool> ConfirmStartAsync()
    {
        // 0. 自定义输出文件名重复/为空 → 最先拦下：点「开始处理」立即提示，
        //    不先跑处理前测试，也不切换到「进行中」页
        if (BlockOnCustomOutputNameError()) return false;

        // 1. 动态帧率提醒最先弹：VFR 的帧间隔不固定，拆帧/补帧按恒定帧率重建容易音画不同步
        if (Video is { IsValid: true, IsVariableFrameRate: true } && VariableFrameRateDetected is not null)
        {
            _dialogTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            VariableFrameRateDetected?.Invoke();
            if (!await _dialogTcs.Task) return false;
        }

        // 1. 临时目录冲突优先处理
        while (true)
        {
            var (status, _) = CheckTempCache(TempRoot);
            if (status != TempCacheStatus.Mismatch) break;
            CacheBlocked = true;
            _dialogTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TempCacheMismatchDetected?.Invoke(true); // 点开始处理触发：累计愤怒计数
            var ok = await _dialogTcs.Task;
            if (!ok) return false; // 用户取消且仍未解决 → 阻断启动
        }
        CacheBlocked = false;

        // 2. CPU 最终警告（排在临时目录冲突之后）
        if (UseCpuProcessing)
        {
            _dialogTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CpuFinalWarningRequired?.Invoke();
            if (!await _dialogTcs.Task) return false; // 用户取消 → 不启动
        }
        return true;
    }

    /// <summary>UI 弹窗处理结果回调：resolved=true 表示已解决/已确认（继续），false 表示取消（阻断启动）</summary>
    public void DialogResult(bool resolved) => _dialogTcs?.TrySetResult(resolved);

    /// <summary>临时目录下固定使用的三个帧目录（与 ProcessingOrchestrator 保持一致）</summary>
    private static readonly string[] TempWorkDirs = { "input_frames", "4k_frames", "output_frames" };

    /// <summary>启动前预检：临时目录、输出目录及三个帧子目录均可创建可写。
    /// 失败返回 false 并给出可操作的原因（路径 + 系统提示 + 建议），避免处理中途才暴露成一行"处理异常"。</summary>
    private bool TryPrepareDirectories(out string reason)
    {
        try
        {
            Directory.CreateDirectory(TempRoot);
            Directory.CreateDirectory(OutputRoot);
            foreach (var name in TempWorkDirs)
                Directory.CreateDirectory(Path.Combine(TempRoot, name));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            reason = $"目录不可用（{ex.Message}）。请检查该目录是否被其他程序占用、权限是否受限（必要时手动删除），或更换临时目录/输出目录后重试；临时目录：{TempRoot}";
            return false;
        }
        reason = "";
        return true;
    }

    public async Task StartAsync()
    {
        // 遥控远端：把当前配置推给远端并让它开始处理，本机不做任何处理
        if (LuminolEngine.RemoteControl.RemoteSession.IsActive)
        {
            try { await LuminolEngine.RemoteControl.RemoteSession.Current!.StartAsync(); }
            catch (Exception ex) { _logger.Error($"远端启动失败：{ex.Message}"); }
            return;
        }
        if (IsProcessing) return;
        if (Video is null || !Video.IsValid) { _logger.Error("请先选择有效的输入视频（或导入帧文件夹并填写参数）"); return; }
        if (!HasExternalFrames && !File.Exists(InputVideo)) { _logger.Error("输入视频文件不存在"); return; }

        // 帧去重 AI 模型缺失 → 直接拒绝启动，不允许静默回退到四阶判决器
        if (DedupEnabled)
        {
            var dedupModel = DedupMode == "uhd" ? Tools.SfdpModelFp32 : Tools.SfdpModelFp16;
            if (!File.Exists(dedupModel))
            {
                var msg = $"无法启动：帧去重 AI 模型缺失（{dedupModel}）。请补齐 Tools\\SFDP 下的模型文件，或在「高级」页关闭帧去重。";
                _logger.Error(msg);
                StartFailed?.Invoke(msg);
                return;
            }
        }

        // 预检目录可写：目录"存在但当前用户无访问权限"时，Directory.Exists 返回 false（跳过清理），
        // 直到拆帧阶段 CreateDirectory 才抛 "Access to the path ... is denied"，用户只能看到一行模糊的"处理异常"。
        // 这里提前创建/校验临时与输出目录，失败则给出明确原因并阻止启动。
        if (!TryPrepareDirectories(out var dirError))
        {
            var msg = $"无法启动：{dirError}";
            _logger.Error(msg);
            StartFailed?.Invoke(msg);
            return;
        }

        // 自定义输出文件名：重复/为空 → 拒绝启动（首页路径已在 ConfirmStartAsync 里提前拦下，
        // 这里保留兜底，覆盖快捷键、远程指令等直接进 StartAsync 的入口）
        if (BlockOnCustomOutputNameError()) return;
        var customOutName = CustomOutputFileName;

        // 涡轮模式复检：用户可以先切到固态盘开启涡轮、再把主页的临时目录改回机械盘，从而绕过勾选时的检查。
        // 因此开跑前再验一次；命中机械盘就关闭涡轮，并且明确告知用户（不静默处理）。
        if (TurboMode)
        {
            var media = await Task.Run(() => StorageMediaDetector.DetectForPath(TempRoot));
            if (media == StorageMediaDetector.MediaKind.Hdd)
            {
                var reason =
                    $"临时目录「{TempRoot}」位于机械硬盘。\n\n" +
                    "涡轮模式会让拆帧、去重判决、回填、超分、补帧同时读写临时目录，机械硬盘的随机读写能力撑不住这种吞吐，" +
                    "开启后很可能比普通模式更慢。\n\n" +
                    "本次已关闭涡轮模式，按逐阶段串行处理；把临时目录换到固态硬盘（SSD / NVMe）后即可重新开启。";
                _logger.Warn($"涡轮模式未生效：临时目录位于机械硬盘（{TempRoot}），本次按串行处理");
                TurboMode = false;
                TurboDisabledRequired?.Invoke(reason);
            }
        }

        // 校验临时目录缓存：与当前视频不符则阻止启动并提示（防旧缓存误导跳过步骤/产生错误结果）
        var (cacheStatus, cacheSource) = CheckTempCache(TempRoot);
        // 快捷键等路径触发启动时同样先维护阻断状态：仍不匹配 → 阻断并重新弹窗
        CacheBlocked = cacheStatus == TempCacheStatus.Mismatch;
        if (cacheStatus == TempCacheStatus.Mismatch)
        {
            _logger.Error($"临时目录缓存与当前视频不符（缓存来源：{cacheSource}），请重新选择临时目录或清理缓存后再启动");
            TempCacheMismatchDetected?.Invoke(true); // 点击开始处理触发：累计愤怒警告计数
            return;
        }

        // 记录本次任务指纹到 cache.json（供临时目录缓存检测，防旧缓存误导）
        WriteCacheInfo();

        // 遥测：用户已同意时，每次真实启动处理都静默上报一条（功能清单取本次实际勾选）。
        // 放在所有拦截校验之后，被拦下没真正开跑的不计。后台执行，失败只写日志。
        if (_app.TelemetryConsent == "agreed")
            _ = TelemetryService.TrySendAsync(_app, DescribeRunOn(), _logger);

        _cts = new CancellationTokenSource();
        IsProcessing = true;
        IsPaused = false;
        ProgressPercent = 0;
        ProgressDetail = "准备中...";
        Stage = ProcessStage.Idle;
        LatestFramePath = "";
        IsDegraded = false;
        DegradeNotice = "";
        _startTime = DateTime.Now;
        _stageTimeline.Clear();
        _lastStageText = "";
        LastFailureReportPath = null;
        _etaStage = ProcessStage.Idle;
        _etaStageStarted = DateTime.Now;
        _monitor.Start(250); // 250ms 采样，CPU/GPU 更实时
        ProcessingStarted?.Invoke();

        _logger.Info($"开始处理: {(HasExternalFrames ? $"帧文件夹 {Path.GetFileName(ExternalFramesDir.TrimEnd('\\', '/'))}" : Path.GetFileName(InputVideo))}");
        _logger.Info($"处理参数: 超分 {SrModel} ×{SrScale} / 补帧模型 {IfModel} "
            + (TargetFpsActive ? $"→ 目标 {TargetFps:0.##}fps（≈{EffectiveRatio:0.###}×，共 {ExpectedIfFrames} 帧）" : $"×{IfMultiplier}"));

        // 动态帧率（VFR）：启动流水线前先自动转成静态帧率（CFR）。
        // 拆帧/补帧/合并都按恒定帧率重建，VFR 直接处理会出现音画不同步或成片时长异常。
        var pipelineInput = InputVideo;
        var pipelineVideo = Video!;
        if (!HasExternalFrames && Video is { IsVariableFrameRate: true })
        {
            // 转换期间没有帧可供预览：关闭并禁用预览开关，转换结束后恢复用户原来的选择
            var previewBefore = ShowPreview;
            ShowPreview = false;
            PreviewBlocked = true;
            (string Path, VideoInfo Info)? cfr;
            try
            {
                cfr = await ConvertToCfrAsync(Video, _cts.Token);
            }
            finally
            {
                PreviewBlocked = false;
                ShowPreview = previewBefore;
                CfrConverting = false;   // 兜底：转换异常退出时也要关掉预处理标记
            }
            if (cfr is null)
            {
                _monitor.Stop();
                IsProcessing = false;
                if (_cts.IsCancellationRequested)
                {
                    Stage = ProcessStage.Stopped;
                    ProgressDetail = "已停止";
                    _logger.Warn("已取消动态帧率转换");
                }
                else
                {
                    Stage = ProcessStage.Failed;
                    ProgressDetail = "动态帧率转换失败，详见日志";
                    var msg = "动态帧率（VFR）自动转换为静态帧率失败。请先用 Adobe Premiere Pro 或剪映导出为静态帧率（CFR）后再处理。";
                    _logger.Error(msg);
                    StartFailed?.Invoke(msg);
                }
                return;
            }
            pipelineInput = cfr.Value.Path;
            pipelineVideo = cfr.Value.Info;
        }

        var ctx = new ProcessingContext
        {
            InputVideo = pipelineInput,
            // 输出文件仍按原视频命名（转换后的中间文件叫 input_cfr，不能拿它当成品名）
            OutputNameBase = HasExternalFrames ? "" : InputVideo,
            // 自定义成品文件名（空 = 用 OutputNamer 自动命名）
            CustomOutputFileName = customOutName,
            TempRoot = TempRoot.Replace('\\', '/'),
            OutputRoot = OutputRoot.Replace('\\', '/'),
            ExternalFramesDir = ExternalFramesDir.Replace('\\', '/'),
            Video = pipelineVideo,
            Options = new ProcessingOptions
            {
                SplitFrames = SplitFrames,
                SuperResolution = SuperResolution,
                Interpolation = Interpolation,
                MergeVideo = MergeVideo,
                MergeAudio = MergeAudio,
                SdrToHdr = SdrToHdr && IsHdrEnabled,
                // 目标帧率优先于倍率（0 = 用倍率）；走这条时成片 fps 精确等于用户填的值
                TargetFps = TargetFpsActive ? TargetFps : 0,
                // 音频超分：CPU 处理模式下不允许 FP16（UI 已拦截，这里再兜一道，避免配置被外部改动后带病启动）
                AudioSr = AudioSrEnabled,
                AudioSrPrecision = AudioSrPrecision == "fp16" && UseCpuProcessing ? "fp32" : AudioSrPrecision,
                // 保留内嵌字幕：只有原视频确实有字幕流时才映射（没字幕还勾着也不会报错，但没必要带上无用参数）
                KeepSubtitles = KeepSubtitles && HasSubtitles,
                // 元数据 / 封面：同样只在原视频确实带的时候才写回，没带就当作未勾选
                EmbedMetadata = EmbedMetadata && HasMetadata,
                EmbedCover = EmbedCover && HasCover
            },
            SrModel = SrModel,
            SrScale = SrScale,
            IfModel = IfModel,
            IfDriverKey = VfiCatalog.DriverKey(IfModel),
            IfMultiplier = IfMultiplier,
            // HDR 参数（滑块 0-200，NVEncC 最高 200）
            HdrSaturation = Math.Clamp(HdrSaturation, 0, 200),
            HdrContrast = Math.Clamp(HdrContrast, 0, 200),
            HdrAiStrength = Math.Clamp(HdrAiStrength, 50, 150),
            Gpu = Gpu,
            Settings = _app,
            Tools = Tools,
            // CPU 模式遇到不支持 CPU 的超分模型时，弹窗让用户选「改用 GPU」或「更换模型」；
            // 无人值守（API 自动测试）下不弹窗，传 null 让它按历史行为自动升级 GPU
            OnSrCpuIncompatibleAsync = HeadlessAutoTest ? null : AskSrCpuIncompatibleAsync
        };

        _orchestratorAssigned.ProgressChanged += OnProgressChanged;
        _runner.ClearLastOutput();

        string? result = null;
        Exception? failure = null;
        try
        {
            result = await _orchestratorAssigned.RunAsync(ctx, _cts.Token);
            // 用户主动中止（如选择「更换超分模型」）按「已停止」处理，不显示失败、不写报告
            Stage = result is null
                ? (_orchestratorAssigned.SuppressFailureReport ? ProcessStage.Stopped : ProcessStage.Failed)
                : ProcessStage.Done;
        }
        catch (OperationCanceledException)
        {
            _logger.Warn("处理已停止");
            Stage = ProcessStage.Stopped;
        }
        catch (Exception ex)
        {
            failure = ex;
            _logger.Error($"处理异常: {ex.Message}");
            Stage = ProcessStage.Failed;
        }
        finally
        {
            _orchestratorAssigned.ProgressChanged -= OnProgressChanged;
            _monitor.Stop();
            IsProcessing = false;
            IsPaused = false;
        }

        // 流水线失败 → 把完整现场写到桌面（全量 stdout/stderr + 完整日志 + 异常堆栈），
        // 再用底部通知条告诉用户报告在哪。任何阶段失败都生成，只有用户主动中止不写。
        if (Stage == ProcessStage.Failed && !_orchestratorAssigned.SuppressFailureReport)
            WriteFailureReport(failure, ctx);

        // 成功完成 → 弹完成窗体（自测模式抑制）
        // 注意：未勾选「合并视频」时流水线只做完中间帧就返回（返回的是临时目录里的中间文件路径），
        // 那不是成品。以前会照样弹"完成"并生成报告，看起来像"点了开始处理只跑了 0 秒"，这里拦住。
        if (Stage == ProcessStage.Done && result is not null && !SuppressCompletionDialog)
        {
            if (!MergeVideo)
            {
                _logger.Warn("未勾选「合并视频」：本次未产出成品视频（中间帧保留在临时目录）。如需成品请勾选后重新处理。");
                ProgressDetail = "已结束：未勾选「合并视频」，没有成品输出";
                return;
            }
            if (!File.Exists(result))
            {
                _logger.Warn($"处理已结束，但产物文件不存在（{result}）。可能是步骤被断点续传跳过且中间产物已被清理，请清理临时文件后重试。");
                ProgressDetail = "已结束：未找到产物文件，详见日志";
                return;
            }
            ProcessingCompleted?.Invoke(new ProcessingResult
            {
                Success = true,
                OutputPath = result,
                StepsText = BuildStepsText(),
                Elapsed = DateTime.Now - _startTime
            });
        }
    }

    /// <summary>把动态帧率视频转成静态帧率（CFR）：按目标 fps 重排时间轴，音轨与字幕原样复制。
    /// 输出放在临时目录，不覆盖用户原文件；失败或取消返回 null（调用方区分两种状态）。</summary>
    private async Task<(string Path, VideoInfo Info)?> ConvertToCfrAsync(VideoInfo video, CancellationToken ct)
    {
        var fps = ChooseCfrFps(video);
        var fpsArg = fps.ToString("0.###", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(TempRoot);
        var outPath = Path.Combine(TempRoot, "input_cfr.mkv");
        try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }

        var args = $"-y -i \"{InputVideo}\" -map 0:v:0 -map 0:a? -map 0:s? " +
                   $"-vf fps={fpsArg} -c:v libx264 -preset veryfast -crf 16 -pix_fmt yuv420p " +
                   $"-c:a copy -c:s copy -nostats -progress pipe:1 \"{outPath}\"";

        _logger.Info($"检测到动态帧率（VFR）：启动前自动转换为静态帧率 {fpsArg} fps（音轨/字幕原样复制）");
        CfrConverting = true;
        ProgressPercent = 0;
        ProgressDetail = "正在转换为静态帧率（CFR）...";

        // ffmpeg -progress 输出 key=value：out_time_us / out_time_ms 实际都是微秒
        var durationSec = video.Duration.TotalSeconds;
        var lastPct = 0.0;
        async Task<int> RunCfrAsync(string exe)
        {
            _logger.Command($"ffmpeg {args}");
            lastPct = 0.0;
            return await _runner.RunAsync(exe, args, onLine: line =>
            {
                if (!line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    !line.StartsWith("out_time_ms=", StringComparison.Ordinal)) return;
                var idx = line.IndexOf('=');
                if (idx < 0) return;
                if (!double.TryParse(line[(idx + 1)..], NumberStyles.Any, CultureInfo.InvariantCulture, out var us)) return;
                if (us <= 0 || durationSec <= 0) return;

                var pct = Math.Clamp(us / 1_000_000.0 / durationSec * 100, 0, 99.9);
                if (pct - lastPct < 0.5) return;
                lastPct = pct;
                _dispatcherQueue.TryEnqueue(() =>
                {
                    ProgressPercent = pct;
                    ProgressDetail = $"正在转换为静态帧率（CFR）{pct:0.#}%";
                });
            }, ct: ct);
        }

        var exit = await RunCfrAsync(Tools.FFmpegExe);

        if (ct.IsCancellationRequested) { CfrConverting = false; return null; }

        if (exit != 0 || !File.Exists(outPath) || new FileInfo(outPath).Length == 0)
        {
            _logger.Error($"动态帧率转换失败（ffmpeg 退出码 {exit}）");
            CfrConverting = false;
            return null;
        }

        var info = await Task.Run(() => _videoDetector.Detect(outPath));
        if (info is null)
        {
            _logger.Error("动态帧率转换完成，但重新检测转换后的视频失败");
            CfrConverting = false;
            return null;
        }

        ProgressPercent = 100;
        ProgressDetail = $"已转换为静态帧率 {fpsArg} fps，开始处理";
        _logger.Success($"动态帧率转换完成：{info.ResolutionText} {info.FpsText} {info.TotalFrames} 帧 → {outPath}");
        CfrConverting = false;
        return (outPath, info);
    }

    /// <summary>选择转换后的目标帧率：优先标称帧率，异常值（如 1000/1）退回平均帧率，再退回 30。</summary>
    private static double ChooseCfrFps(VideoInfo video)
    {
        var fps = video.FrameRate;
        if (fps <= 0 || fps > 240) fps = video.AverageFrameRate;
        if (fps <= 0 || fps > 240) fps = 30;
        return Math.Round(fps, 3);
    }

    /// <summary>把当前还没结束的阶段补进时间线（失败/中止时用，标出未正常结束）。
    /// 优先用编排器记录的 LastStageText：阶段失败时它已经被 Fail() 更新成失败原因，
    /// 比进度推送里的阶段文字更准（有些阶段一开始就失败，根本来不及推进度）。</summary>
    private void AppendCurrentStageToTimeline()
    {
        var text = _orchestratorAssigned.LastStageText;
        if (string.IsNullOrWhiteSpace(text)) text = _lastStageText;
        if (string.IsNullOrWhiteSpace(text)) return;
        var dur = DateTime.Now - _etaStageStarted;
        _stageTimeline.Add($"{_etaStageStarted:HH:mm:ss} → {DateTime.Now:HH:mm:ss}  "
            + $"{text}（{dur.TotalSeconds:0.0}s，未正常结束）");
    }

    /// <summary>最近一次失败报告的完整路径（远程控制用在失败结果里带给客户端下载）。
    /// 没有失败或写盘失败时为 null。</summary>
    public string? LastFailureReportPath { get; private set; }

    /// <summary>把本次失败的完整现场写到桌面，并用底部通知条给出入口。
    /// 报告内容不做精简：外部进程全量 stdout/stderr、完整日志、异常堆栈、处理参数全部落盘。</summary>
    private void WriteFailureReport(Exception? ex, ProcessingContext ctx)
    {
        AppendCurrentStageToTimeline();
        var path = CrashReportService.Write(
            Version, ctx, _orchestratorAssigned.LastStageText, _runner.LastExitCode,
            ex, _runner.LastStdout, _runner.LastStderr, _logger.Snapshot(), _runner.History, _stageTimeline);
        LastFailureReportPath = path;

        if (string.IsNullOrEmpty(path))
        {
            _dispatcherQueue.TryEnqueue(() =>
                App.MainWindow?.ShowNotice("处理失败", "完整报错写到桌面失败，请查看「进行中」页日志。"));
            return;
        }

        FailureReportSaved?.Invoke(path);
        var name = Path.GetFileName(path);
        _logger.Warn($"完整失败报告已保存到桌面：{path}");
        _dispatcherQueue.TryEnqueue(() =>
            App.MainWindow?.ShowNotice("处理失败", $"完整报错已保存到桌面：{name}", "打开报告",
                () => CrashReportService.Open(path)));
    }

    /// <summary>单文件任务失败 → 与主管线一致的完整 ERROR 报告（桌面 txt + 通知条入口）。
    /// 报告内容不做精简：外部进程全量 stdout/stderr、完整日志、异常堆栈、参数与运行环境。</summary>
    private void WriteSingleFileFailureReport(string stage, string? reason = null, Exception? ex = null)
    {
        var input = SfInput.Trim().Trim('"');
        var ctx = new ProcessingContext
        {
            InputVideo = input,
            OutputRoot = string.IsNullOrEmpty(input) ? OutputRoot : SfOutputDir(input),
            Gpu = Gpu,
            Settings = _app,
            Tools = Tools,
            Options = new ProcessingOptions
            {
                SdrToHdr = SfIsVideoHdr,
                SuperResolution = SfIsImage,
                AudioSr = SfIsAudio
            }
        };

        var text = string.IsNullOrWhiteSpace(reason) ? stage : $"{stage}：{reason}";
        AppendCurrentStageToTimeline();
        var path = CrashReportService.Write(
            Version, ctx, text, _runner.LastExitCode,
            ex, _runner.LastStdout, _runner.LastStderr, _logger.Snapshot(), _runner.History, _stageTimeline);
        LastFailureReportPath = path;

        if (string.IsNullOrEmpty(path))
        {
            _dispatcherQueue.TryEnqueue(() =>
                App.MainWindow?.ShowNotice("处理失败", "完整报错写到桌面失败，请查看「进行中」页日志。"));
            return;
        }

        FailureReportSaved?.Invoke(path);
        var name = Path.GetFileName(path);
        _logger.Warn($"完整失败报告已保存到桌面：{path}");
        _dispatcherQueue.TryEnqueue(() =>
            App.MainWindow?.ShowNotice("处理失败", $"完整报错已保存到桌面：{name}", "打开报告",
                () => CrashReportService.Open(path)));
    }

    /// <summary>CPU 处理模式下，超分模型不支持 CPU 推理时询问用户。
    /// true = 改用 GPU 继续；false = 结束任务，让用户回首页更换模型。</summary>
    private Task<bool> AskSrCpuIncompatibleAsync(string model)
    {
        var window = App.MainWindow;
        if (window is null) return Task.FromResult(true);
        var tcs = new TaskCompletionSource<bool>();
        _dispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var useGpu = await window.ShowChoiceDialogAsync(
                    "超分模型不支持 CPU",
                    $"当前超分模型「{model}」没有 CPU 推理后端，无法在 CPU 处理模式下运行。\n\n"
                    + "· 改用 GPU：继续用显卡完成本次超分\n"
                    + "· 更换模型：结束本次任务，回到首页重新选择支持 CPU 的超分模型",
                    "改用 GPU", "更换模型");
                tcs.TrySetResult(useGpu);
            }
            catch (Exception ex)
            {
                _logger.Warn($"询问超分模型 CPU 兼容性失败，自动改用 GPU：{ex.Message}");
                tcs.TrySetResult(true);
            }
        });
        return tcs.Task;
    }

    /// <summary>根据勾选项生成步骤描述文本（顺序与流水线一致：拆帧 → 帧去重 → 超分 → 补帧 → 合并 → HDR → 音频超分 → 音频）</summary>
    private string BuildStepsText()
    {
        var parts = new List<string>();
        if (SplitFrames) parts.Add("拆帧");
        if (DedupEnabled) parts.Add($"帧去重({(DedupMode == "uhd" ? "完美" : "性能")})");
        if (SuperResolution) parts.Add($"超分×{SrScale}");
        if (Interpolation) parts.Add($"补帧×{IfMultiplier}");
        if (MergeVideo) parts.Add("合并");
        if (SdrToHdr) parts.Add("HDR");
        if (AudioSrEnabled) parts.Add($"音频超分({(AudioSrPrecision == "fp16" ? "FP16" : "FP32")})");
        if (MergeAudio) parts.Add("音频");
        return parts.Count > 0 ? string.Join(" → ", parts) : "无";
    }

    private void OnProgressChanged(ProcessProgress p)
    {
        // 后台线程 → 调度回 UI 线程更新进度/预览属性（供进行中页绑定）
        _dispatcherQueue.TryEnqueue(() =>
        {
            // 降级通知（安全帧率触发时）
            if (!string.IsNullOrEmpty(p.DegradeNotice))
            {
                IsDegraded = true;
                DegradeNotice = p.DegradeNotice;
                return;
            }

            // 预览专用更新（只有 LatestFramePath、无进度数据）→ 只刷预览图，不动进度条，
            // 否则拆帧时轮询任务每 200ms 把 Total=0 的进度推来，进度条会乱蹦
            if (p.Total <= 0 && !string.IsNullOrEmpty(p.LatestFramePath))
            {
                LatestFramePath = p.LatestFramePath;
                return;
            }

            ProgressPercent = p.Percent;
            // 处理前测试时无论什么阶段（拆帧/超分/补帧/合并）一律显示同一句，避免泄露具体内部阶段
            if (IsStartupSelfTest)
            {
                var suffix = p.Total > 0
                    ? (p.PercentDisplay ? $" {p.Current}%" : $" 第{p.Current}帧/共{p.Total}帧")
                    : "";
                ProgressDetail = $"正在等待测试完成{suffix}";
            }
            else if (IsAutoTest)
            {
                // 自动测试：阶段文字前带用例名，方便 GUI 实时知道当前在测哪个模型
                ProgressDetail = $"[自动测试 {_autoTestIndex}/{_autoTestCount} {_autoTestCaseName}] {p.DetailText}";
            }
            else
            {
                ProgressDetail = p.DetailText;
            }
            Stage = p.Stage;
            // 预计完成时间：进度条是本阶段的进度，所以按"本阶段已用时间 ÷ 本阶段进度"外推；
            // 阶段切换时重新计时。进度太小（<2%）或刚起步（<3 秒）时估算抖动过大，先不显示。
            if (p.Stage != _etaStage)
            {
                // 阶段切换：把上一阶段（文字 + 起止时间 + 耗时）记进时间线，失败报告会整段带出去
                if (_etaStage != ProcessStage.Idle && !string.IsNullOrEmpty(_lastStageText))
                {
                    var dur = DateTime.Now - _etaStageStarted;
                    _stageTimeline.Add($"{_etaStageStarted:HH:mm:ss} → {DateTime.Now:HH:mm:ss}  "
                        + $"{_lastStageText}（{dur.TotalSeconds:0.0}s）  stage={_etaStage}");
                }
                _etaStage = p.Stage;
                _etaStageStarted = DateTime.Now;
            }
            if (!string.IsNullOrWhiteSpace(p.StageText)) _lastStageText = p.StageText;
            EtaText = BuildEtaText(p.Percent, p.Stage);
            // 合并/HDR/音频/审查阶段不产生新帧：自动关闭预览并禁用预览开关，避免预览停在旧画面；
            // 转场检测只是临时阶段（结束后仍有帧可看），只临时禁用预览，不关闭用户的预览开关
            var sceneDetecting = p.StageText?.Contains("转场检测", StringComparison.Ordinal) == true;
            var noFramesStage = p.Stage is ProcessStage.Merging or ProcessStage.HdrConverting
                or ProcessStage.AudioSr or ProcessStage.AddingAudio or ProcessStage.Auditing;
            PreviewBlocked = noFramesStage || sceneDetecting || SfRunning;
            if (noFramesStage && ShowPreview) ShowPreview = false;
            if (!string.IsNullOrEmpty(p.LatestFramePath))
                LatestFramePath = p.LatestFramePath;
        });
        // 触发 ViewModel 级事件，供 code-behind 处理预览图 Image.Source
        ProgressChanged?.Invoke(p);
    }

    /// <summary>按"本阶段已用时间 ÷ 本阶段进度"外推，给出剩余时间与预计完成时刻。
    /// 进度条本身是阶段级的，所以文案点明"本阶段"；刚起步（&lt;3 秒）或进度太小（≤2%）时估算抖动过大，先不显示。</summary>
    private string BuildEtaText(double percent, ProcessStage stage)
    {
        if (!IsProcessing) return "";
        if (stage is ProcessStage.Idle or ProcessStage.Done or ProcessStage.Failed or ProcessStage.Stopped) return "";
        // 暂停期间冻结预估：挂钟时间在走，但处理并没有前进，不能把暂停时长算进剩余时间
        if (IsPaused) return EtaText;
        var elapsed = DateTime.Now - _etaStageStarted;
        if (percent <= 2 || percent >= 100 || elapsed.TotalSeconds < 3) return "";
        var remain = TimeSpan.FromSeconds(elapsed.TotalSeconds * (100 - percent) / percent);
        var finish = DateTime.Now + remain;
        var remainText = remain.TotalHours >= 1
            ? $"{remain.TotalHours:0.#} 小时"
            : remain.TotalMinutes >= 1
                ? $"{(int)remain.TotalMinutes} 分 {remain.Seconds} 秒"
                : $"{Math.Max(1, (int)remain.TotalSeconds)} 秒";
        return $"本阶段预计剩余 {remainText}（约 {finish:HH:mm} 完成）";
    }

    public void Stop()
    {
        // 遥控远端：停止指令发给远端
        if (LuminolEngine.RemoteControl.RemoteSession.IsActive)
        {
            _logger.Warn("正在停止远端处理...");
            _ = LuminolEngine.RemoteControl.RemoteSession.Current!.StopAsync();
            return;
        }
        _cts?.Cancel();
        // 单文件任务走独立的取消令牌，不处理的话「进行中」页的停止按钮点了没反应
        if (SfRunning) StopSingleFile();
        _logger.Warn("正在停止...");
    }

    /// <summary>强制终止所有外部工具进程（关闭窗口时兜底，防止残留进程占用 GPU/文件）。</summary>
    public void KillToolProcesses()
    {
        foreach (var name in new[] { "ffmpeg", "ffprobe", "realesrgan-ncnn-vulkan", "rife-ncnn-vulkan", "NVEncC64" })
        {
            try
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                }
            }
            catch { }
        }
        // 仅终止本软件捆绑的便携 Python（按运行目录下的 python.exe 过滤，避免误杀用户其他 python）
        try
        {
            var pyDir = System.IO.Path.GetDirectoryName(Tools.PortablePythonExe) ?? "";
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("python"))
            {
                try
                {
                    if (!string.IsNullOrEmpty(pyDir)
                        && p.MainModule?.FileName.StartsWith(pyDir, StringComparison.OrdinalIgnoreCase) == true)
                        p.Kill(entireProcessTree: true);
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>软件内自测：自动选择视频、按掩码勾选功能、跑处理链路，报告写文件后退出。
    /// stages 位掩码: 1=拆帧 2=超分 4=补帧 8=合并 16=音频（默认 15=全流程）。
    /// 由 App 检测 --selftest 参数调用（必须在 UI 线程执行）。</summary>
    public async Task RunSelfTestAsync(string videoPath, string reportPath, int stages = 15)
    {
        try
        {
            _logger.Info($"=== 自测模式启动: {videoPath} (掩码 {stages}) ===");
            SuppressCompletionDialog = true;
            CleanTemp(); // 清理上次残留帧，避免旧帧干扰本次自测
            await SetInputVideoAsync(videoPath);
            await Task.Delay(300); // 等视频检测完成

            if (Video is null || !Video.IsValid)
            {
                _logger.Error("自测: 视频检测失败，无法继续");
                FinishSelfTest(reportPath);
                return;
            }

            // 按掩码勾选（利用属性联动：勾选超分/补帧/合并/音频会自动强制勾选拆帧）
            SplitFrames = (stages & 1) != 0;
            SuperResolution = (stages & 2) != 0;
            Interpolation = (stages & 4) != 0;
            MergeVideo = (stages & 8) != 0;
            MergeAudio = (stages & 16) != 0 && Video.HasAudio;
            SdrToHdr = false;     // 非 RTX 自动禁用

            var parts = new System.Collections.Generic.List<string>();
            if (SplitFrames) parts.Add("拆帧");
            if (DedupEnabled) parts.Add("帧去重");
            if (SuperResolution) parts.Add($"超分×{SrScale}");
            if (Interpolation) parts.Add($"补帧×{IfMultiplier}");
            if (MergeVideo) parts.Add("合并");
            if (AudioSrEnabled) parts.Add($"音频超分({(AudioSrPrecision == "fp16" ? "FP16" : "FP32")})");
            if (MergeAudio) parts.Add("音频");
            _logger.Info($"自测[{stages}]: {string.Join("+", parts)}");
            await StartAsync();

            FinishSelfTest(reportPath);
        }
        catch (Exception ex)
        {
            _logger.Error($"自测异常: {ex}");
            FinishSelfTest(reportPath);
        }
    }

    private void FinishSelfTest(string reportPath)
    {
        try
        {
            File.WriteAllText(reportPath, string.Join(Environment.NewLine,
                _logger.Snapshot().Select(e => e.ToString())));
            _logger.Info($"自测报告已写入: {reportPath}");
        }
        catch (Exception ex)
        {
            _logger.Error($"写入自测报告失败: {ex.Message}");
        }
        // 自测模式用 Environment.Exit 强制退出：Application.Exit() 会被窗口关闭拦截器
        // （OnAppWindowClosing 先 args.Cancel=true 再异步确认）吞掉，导致进程残留不退出
        var _ = Task.Delay(500).ContinueWith(_ => Environment.Exit(0), TaskScheduler.Default);
    }

    // ===================== 孤儿执行任务 =====================

    private readonly OrphanTaskStore _orphanStore = new();

    private static readonly JsonSerializerOptions SnapshotJsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>已排期的孤儿执行任务（与 orphans.json 同步；界面列表直接绑定它，增删立即落盘）</summary>
    public ObservableCollection<OrphanTask> OrphanTasks { get; } = new();

    /// <summary>「当前有 X 个孤儿执行任务」</summary>
    public string OrphanCountText => $"当前有 {OrphanTasks.Count} 个孤儿执行任务";

    public Microsoft.UI.Xaml.Visibility OrphanListVis =>
        OrphanTasks.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>读回 orphans.json 填列表，并按需把守护进程拉起来（上次关机时还有任务没跑完的情况）。
    /// 主窗口加载时调一次。</summary>
    public void ReloadOrphanTasks()
    {
        OrphanTasks.Clear();
        foreach (var t in _orphanStore.Load().OrderBy(t => t.RunAt)) OrphanTasks.Add(t);
        RaiseOrphanCountChanged();

        if (OrphanTasks.Count > 0 && !_orphanStore.EnsureDaemon())
            _logger.Warn($"孤儿任务守护进程未启动：{OrphanTaskStore.DaemonPath} 不存在或无法启动");
    }

    /// <summary>把当前全部选项打包成一份可独立执行的配置快照。
    /// 孤儿执行进程用它替代 appsettings.json，所以这里必须写入「界面上正在生效的值」，
    /// 而不只是「保存当前设置为默认」时才落盘的那些字段 —— 勾选步骤就属于只在内存里的。</summary>
    public AppSettings CaptureSettingsSnapshot()
    {
        var copy = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(_app, SnapshotJsonOpts), SnapshotJsonOpts) ?? new AppSettings();

        copy.DefaultSrModel = SrModel;
        copy.DefaultSrScale = SrScale;
        copy.DefaultIfModel = IfModel;
        copy.DefaultIfMultiplier = IfMultiplier;
        copy.DefaultSplitFrames = SplitFrames;
        copy.DefaultSuperResolution = SuperResolution;
        copy.DefaultInterpolation = Interpolation;
        copy.DefaultMergeVideo = MergeVideo;
        copy.DefaultMergeAudio = MergeAudio;
        copy.DefaultSdrToHdr = SdrToHdr;
        copy.TempRoot = TempRoot;
        copy.OutputRoot = OutputRoot;

        // 执行进程要直接开跑，不能被首次向导、启动自检、远程等待界面拦下
        copy.SetupCompleted = true;
        copy.StartupSelfTest = false;
        copy.AutoRemoteOnStartup = false;
        return copy;
    }

    /// <summary>新建一条孤儿任务并落盘，同时确保守护进程在跑。
    /// cleanTempBeforeRun：启动时是否先强制清理临时目录（与已排队任务同盘时由用户选）。</summary>
    public OrphanTask AddOrphanTask(DateTime runAt, bool cleanTempBeforeRun = true)
    {
        var frames = ExternalFramesDir;
        var task = new OrphanTask
        {
            Id = Guid.NewGuid().ToString("N"),
            RunAt = runAt,
            InputVideo = HasExternalFrames ? "" : InputVideo,
            ExternalFramesDir = frames,
            DisplayName = HasExternalFrames ? FolderName(frames) : Path.GetFileName(InputVideo),
            Settings = CaptureSettingsSnapshot(),
            CleanTempBeforeRun = cleanTempBeforeRun
        };

        OrphanTasks.Add(task);
        SortOrphanTasks();
        _orphanStore.Add(task);
        RaiseOrphanCountChanged();

        if (!_orphanStore.EnsureDaemon())
            _logger.Warn($"孤儿任务已保存，但守护进程未启动（缺少 {OrphanTaskStore.DaemonPath}），到点不会自动执行");
        return task;
    }

    /// <summary>删除一条孤儿任务；列表空了顺手把守护进程停掉，不让它空转。</summary>
    public void RemoveOrphanTask(OrphanTask task)
    {
        OrphanTasks.Remove(task);
        _orphanStore.Remove(task.Id);
        RaiseOrphanCountChanged();
        if (OrphanTasks.Count == 0) _orphanStore.KillDaemon();
    }

    /// <summary>取目录名当显示名（末尾可能带分隔符，Path.GetFileName 会返回空）</summary>
    private static string FolderName(string dir)
    {
        var name = Path.GetFileName(dir.TrimEnd('\\', '/'));
        return string.IsNullOrEmpty(name) ? dir : name;
    }

    private void SortOrphanTasks()
    {
        var ordered = OrphanTasks.OrderBy(t => t.RunAt).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var cur = OrphanTasks.IndexOf(ordered[i]);
            if (cur != i) OrphanTasks.Move(cur, i);
        }
    }

    private void RaiseOrphanCountChanged()
    {
        OnPropertyChanged(nameof(OrphanCountText));
        OnPropertyChanged(nameof(OrphanListVis));
    }

    /// <summary>孤儿执行入口（--orphan-run 专用）：按任务里的选项把这支视频跑完，然后强制退出进程。
    /// 收尾照抄自测那条路 —— 必须用 Environment.Exit：Application.Exit 会被窗口关闭拦截器
    /// （OnAppWindowClosing 先 args.Cancel=true 再异步确认）吞掉，导致进程残留。</summary>
    public async Task RunOrphanTaskAsync(OrphanTask task)
    {
        try
        {
            SuppressCompletionDialog = true;
            _logger.Info($"=== 孤儿模式执行: {task.DisplayName}（预定 {task.RunAt:yyyy-MM-dd HH:mm:ss}）===");

            // 默认先清掉上次残留帧，避免旧帧干扰本次。用户在添加任务时选了「不清理」就跳过，
            // 但缓存明确来自别的视频时仍然强制清理，否则会直接复用别人的中间产物、产出错误结果。
            if (task.CleanTempBeforeRun)
            {
                CleanTemp();
            }
            else
            {
                var (cacheStatus, cacheSource) = CheckTempCache(TempRoot);
                if (cacheStatus == TempCacheStatus.Mismatch)
                {
                    _logger.Warn($"临时目录里的缓存来自「{cacheSource}」，与本次视频不符，按任务设置不清理也改为强制清理");
                    CleanTemp();
                }
                else
                {
                    _logger.Info("孤儿模式：按任务设置跳过启动前清理，直接复用临时目录里已有的中间产物");
                }
            }

            if (!string.IsNullOrWhiteSpace(task.ExternalFramesDir))
            {
                await ImportFrameFolderAsync(task.ExternalFramesDir);
                if (!HasExternalFrames)
                {
                    _logger.Error($"孤儿模式：帧文件夹不可用，任务终止（{task.ExternalFramesDir}）");
                    FinishOrphanRun();
                    return;
                }
            }
            else
            {
                await SetInputVideoAsync(task.InputVideo);
                await Task.Delay(300); // 等视频检测完成
                if (Video is null || !Video.IsValid)
                {
                    _logger.Error($"孤儿模式：视频检测失败，任务终止（{task.InputVideo}）");
                    FinishOrphanRun();
                    return;
                }
            }

            await StartAsync();
            FinishOrphanRun();
        }
        catch (Exception ex)
        {
            _logger.Error($"孤儿模式异常: {ex}");
            FinishOrphanRun();
        }
    }

    /// <summary>孤儿执行收尾：把本次日志落盘（守护进程那边只知道退出码，出问题只能看这个文件），然后退出进程。</summary>
    private void FinishOrphanRun()
    {
        try
        {
            var report = Path.Combine(AppPaths.WritableRoot, "orphan_last_run.log");
            File.WriteAllText(report, string.Join(Environment.NewLine,
                _logger.Snapshot().Select(e => e.ToString())));
            _logger.Info($"孤儿模式执行结束，本次日志已写入: {report}");
        }
        catch (Exception ex)
        {
            _logger.Error($"写入孤儿执行日志失败: {ex.Message}");
        }

        var _ = Task.Delay(800).ContinueWith(_ => Environment.Exit(0), TaskScheduler.Default);
    }

    /// <summary>清理临时中间产物（当前 TempRoot）。只删除本软件已知的帧目录/中间文件，
    /// 绝不删除 TempRoot 下的未知内容（防止误删用户输出）。</summary>
    public string CleanTemp() => CleanTempIn(TempRoot);

    /// <summary>按目录清理中间产物（含 cache.json 元信息），白名单制。</summary>
    public string CleanTempIn(string dir)
    {
        var tempDirs = TempArtifactDirs;
        var tempFiles = TempArtifactFiles.Append("cache.json").ToArray();

        try
        {
            var count = 0;
            if (Directory.Exists(dir))
            {
                foreach (var d in tempDirs)
                {
                    var p = Path.Combine(dir, d);
                    if (Directory.Exists(p))
                    {
                        try { Directory.Delete(p, recursive: true); count++; } catch { }
                    }
                }
                foreach (var f in tempFiles)
                {
                    var p = Path.Combine(dir, f);
                    if (File.Exists(p))
                    {
                        try { File.Delete(p); count++; } catch { }
                    }
                }
            }
            var msg = count > 0
                ? $"已清理 {count} 项中间产物: {dir}"
                : "临时目录中没有待清理的中间产物";
            _logger.Success(msg);
            return msg;
        }
        catch (Exception ex)
        {
            var msg = $"清理临时目录失败: {ex.Message}";
            _logger.Error(msg);
            return msg;
        }
    }

    /// <summary>强制清理临时中间产物（白名单制）：直接整目录递归删除，带重试与只读属性处理。
    /// 清理前先停处理、强杀工具进程、清空预览句柄；大量删除放后台线程不阻塞 UI。</summary>
    public async Task<string> CleanTempInAsync(string dir)
    {
        // 强制删除：先停止处理并强杀可能占用文件的工具进程，再通知 UI 清空预览释放帧文件句柄
        if (IsProcessing) Stop();
        KillToolProcesses();
        CleanRequested?.Invoke();
        _logger.Info($"开始强制清理临时目录: {dir}");
        LogDebug($"CLEAN START dir={dir}");

        string[] tempDirs = TempArtifactDirs;
        string[] tempFiles = TempArtifactFiles.Append("cache.json").ToArray();

        IsCleaning = true;
        CleanProgressPercent = 0;
        try
        {
            // 后台整目录一次性递归删除（比逐文件快得多，删除也彻底）
            var result = await Task.Run(() =>
            {
                var deletedDirs = 0;
                var deletedFiles = 0;
                var failed = new List<string>();

                foreach (var d in tempDirs)
                {
                    var p = Path.Combine(dir, d);
                    if (Directory.Exists(p))
                    {
                        var err = TryDeleteDirectory(p);
                        if (err is null) deletedDirs++;
                        else failed.Add($"[目录] {d}: {err}");
                        LogDebug($"  dir {d}: {(err is null ? "OK" : "FAIL " + err)}");
                    }
                }
                foreach (var f in tempFiles)
                {
                    var p = Path.Combine(dir, f);
                    if (File.Exists(p))
                    {
                        var err = TryDeleteWithRetry(p);
                        if (err is null) deletedFiles++;
                        else failed.Add($"[文件] {f}: {err}");
                        LogDebug($"  file {f}: {(err is null ? "OK" : "FAIL " + err)}");
                    }
                }
                return (deletedDirs, deletedFiles, failed);
            });

            _dispatcherQueue.TryEnqueue(() => CleanProgressPercent = 100);
            var msg = result.failed.Count == 0
                ? $"已强制清理 {result.deletedDirs} 个目录、{result.deletedFiles} 个文件: {dir}"
                : $"已清理 {result.deletedDirs} 个目录、{result.deletedFiles} 个文件，以下项无法删除:";
            _logger.Success(msg);
            foreach (var f in result.failed)
            {
                _logger.Error($"无法删除: {f}");
            }
            LogDebug($"CLEAN DONE dirs={result.deletedDirs} files={result.deletedFiles} failed={result.failed.Count}");
            return msg;
        }
        finally
        {
            _dispatcherQueue.TryEnqueue(() =>
            {
                IsCleaning = false;
                CleanProgressPercent = 0;
            });
        }
    }

    /// <summary>诊断日志：追加写入可写根目录的 DebugINFO.txt，便于定位清理等后台操作的真实结果。</summary>
    private static void LogDebug(string msg)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppPaths.WritableRoot, "DebugINFO.txt"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}\r\n");
        }
        catch { }
    }

    /// <summary>递归删除整个目录并重试（先清只读属性，句柄短暂占用时等待重试）。
    /// 整目录删除失败时退化为逐文件强制删除兜底。成功返回 null，失败返回具体原因。</summary>
    private static string? TryDeleteDirectory(string dir, int attempts = 5)
    {
        Exception? last = null;
        for (int i = 0; i < attempts; i++)
        {
            try { Directory.Delete(dir, recursive: true); return null; }
            catch (Exception ex)
            {
                last = ex;
                // 清除只读/系统属性后重试（某些工具输出的帧可能带只读属性）
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                    }
                }
                catch { }
                if (i < attempts - 1) Thread.Sleep(500);
            }
        }
        // 整目录删除失败 → 逐文件强制删除兜底（哪些能删删哪些，最后再试一次删目录）
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                for (int j = 0; j < 5; j++)
                {
                    try { File.Delete(f); break; }
                    catch { if (j < 4) Thread.Sleep(300); }
                }
            }
            try { Directory.Delete(dir, recursive: true); return null; }
            catch (Exception ex) { last = ex; }
        }
        catch { }
        return last?.Message ?? "未知错误";
    }

    /// <summary>删除文件并重试几次，应对句柄短暂占用（进程刚被杀/预览解码中）。
    /// 成功返回 null，失败返回具体原因。</summary>
    private static string? TryDeleteWithRetry(string f, int attempts = 3)
    {
        Exception? last = null;
        for (int i = 0; i < attempts; i++)
        {
            try { File.Delete(f); return null; }
            catch (Exception ex)
            {
                last = ex;
                if (i < attempts - 1) Thread.Sleep(200);
            }
        }
        return last?.Message ?? "未知错误";
    }

    /// <summary>写入缓存元信息 cache.json：只记录输入视频指纹，供"临时目录缓存检测"识别来源视频。
    /// 不做断点续传；若临时目录里的缓存来自其他视频，选择目录/启动时会提示用户处理。</summary>
    public void WriteCacheInfo()
    {
        try
        {
            // 帧文件夹模式下以帧文件夹路径为指纹（无输入视频文件）
            var fingerprint = HasExternalFrames ? ExternalFramesDir : InputVideo;
            var fi = !string.IsNullOrEmpty(fingerprint) && File.Exists(fingerprint) ? new FileInfo(fingerprint) : null;
            var info = new
            {
                inputVideo = fingerprint,
                videoSize = fi?.Length ?? 0,
                videoModifiedTicks = fi?.LastWriteTimeUtc.Ticks ?? 0L,
                createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
            File.WriteAllText(Path.Combine(TempRoot, "cache.json"),
                System.Text.Json.JsonSerializer.Serialize(info,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>暂停当前处理：立即挂起工具进程（可恢复）。主管线与单文件共用同一个 ProcessRunner</summary>
    public void PauseProcessing()
    {
        // 遥控远端：挂起/继续都由远端执行
        if (LuminolEngine.RemoteControl.RemoteSession.IsActive)
        {
            _ = PauseOrResumeRemoteAsync();
            return;
        }
        if (!CanPause || IsPaused) return;
        _pausedAt = DateTime.Now;
        _runner.SuspendCurrent();
        IsPaused = true;
        _logger.Warn("处理已暂停（工具进程已挂起）");
    }

    /// <summary>继续被暂停的处理</summary>
    public void ResumeProcessing()
    {
        if (LuminolEngine.RemoteControl.RemoteSession.IsActive)
        {
            _ = PauseOrResumeRemoteAsync();
            return;
        }
        if (!CanPause || !IsPaused) return;
        _runner.ResumeCurrent();
        // 把暂停时长补回阶段起点：恢复后预估时间不会因为挂起而突然变大
        if (_pausedAt is DateTime pausedAt)
        {
            _etaStageStarted += DateTime.Now - pausedAt;
            _pausedAt = null;
        }
        IsPaused = false;
        _logger.Info("处理已继续");
    }

    // ===================== 远程链接安全密钥 =====================

    /// <summary>是否已设置远程链接安全密钥（设置后手机/远端必须输入密钥才能连接）</summary>
    [ObservableProperty]
    private bool _hasRemoteKey;

    public Microsoft.UI.Xaml.Visibility HasRemoteKeyVis
        => HasRemoteKey ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnHasRemoteKeyChanged(bool value) => OnPropertyChanged(nameof(HasRemoteKeyVis));

    /// <summary>读取明文密钥（DPAPI 解密；未设置或解密失败返回空串）</summary>
    public async Task<string> GetRemoteKeyAsync()
        => string.IsNullOrEmpty(_app.RemoteAccessKeyProtected)
            ? ""
            : await LuminolEngine.RemoteControl.RemoteKeyStore.UnprotectAsync(_app.RemoteAccessKeyProtected);

    /// <summary>设置/修改安全密钥并立即落盘</summary>
    public async Task SetRemoteKeyAsync(string key)
    {
        _app.RemoteAccessKeyProtected = await LuminolEngine.RemoteControl.RemoteKeyStore.ProtectAsync(key);
        _settings.Save(_app, _pathConfig);
        HasRemoteKey = true;
        _logger.Info("远程链接安全密钥已更新");
    }

    /// <summary>校验输入的安全密钥</summary>
    public async Task<bool> VerifyRemoteKeyAsync(string key)
    {
        var saved = await GetRemoteKeyAsync();
        return saved.Length > 0 && string.Equals(saved, key, StringComparison.Ordinal);
    }

    private async Task PauseOrResumeRemoteAsync()
    {
        try
        {
            var paused = await LuminolEngine.RemoteControl.RemoteSession.Current!.PauseOrResumeAsync();
            IsPaused = paused;
            _logger.Info(paused ? "远端处理已暂停" : "远端处理已继续");
        }
        catch (Exception ex) { _logger.Error($"远端暂停/继续失败：{ex.Message}"); }
    }

    /// <summary>临时目录缓存检测结果</summary>
    public enum TempCacheStatus { None, Match, Mismatch }

    /// <summary>临时目录里的「中间产物」白名单：与清理逻辑共用同一份目录/文件名。
    /// 判断"有没有老文件"不能只看 cache.json —— 上次被强杀、手工删过 cache.json、或清理了一半时，
    /// 目录里可能剩着上万帧却没有 cache.json。</summary>
    private static readonly string[] TempArtifactDirs =
    {
        "input_frames", "4k_frames", "output_frames", "expanded_frames",
        "input_frames_dedup_removed", "if_input_kept", "if_input_kept_b",
        // 转场保护的工作目录 / 涡轮块目录（以前漏在白名单外，清理时一直残留）
        "scene_guard_frames", "turbo_blocks"
    };

    private static readonly string[] TempArtifactFiles =
    {
        "audio.flac", "temp_video.mkv", "hdr_video.mkv", "audio_embedded.mkv",
        "dedup_map.json", "audiosr_in_48k.wav", "audiosr_out_48k.wav", "audiosr_out_48k.wav.partial.wav",
        // 转场检测结果、封面抽取图、元数据写回产物、VFR 转换产物
        "scene_cuts.json", "cover.png", "final_metadata.mkv", "input_cfr.mkv",
        "if_input_kept.done.json", "if_input_kept_b.done.json"
    };

    /// <summary>目录里是否残留上次处理的中间产物（不看 cache.json）</summary>
    private static bool HasTempArtifacts(string dir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            foreach (var d in TempArtifactDirs)
            {
                var p = Path.Combine(dir, d);
                if (Directory.Exists(p) && Directory.EnumerateFileSystemEntries(p).Any()) return true;
            }
            foreach (var f in TempArtifactFiles)
                if (File.Exists(Path.Combine(dir, f))) return true;
        }
        catch { }
        return false;
    }

    /// <summary>读取目录中的旧缓存来源视频；无 cache.json 返回 null。
    /// 没有 cache.json 但还留着帧/中间文件时同样算「有旧文件」—— 否则要等拆帧跑完才发现，
    /// 清完还得从头再拆一遍（用户实测踩到）。</summary>
    public (TempCacheStatus Status, string SourceVideo) CheckTempCache(string dir)
    {
        var p = Path.Combine(dir, "cache.json");
        if (!File.Exists(p))
        {
            if (HasTempArtifacts(dir)) return (TempCacheStatus.Mismatch, "上次处理残留的旧文件（无 cache.json 记录）");
            return (TempCacheStatus.None, "");
        }
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
            if (doc.RootElement.TryGetProperty("inputVideo", out var v))
            {
                var cached = v.GetString() ?? "";
                // 与当前输入（视频文件或帧文件夹）一致 → 匹配（可安全复用该目录），否则 → 不符（需询问）
                var fingerprint = HasExternalFrames ? ExternalFramesDir : InputVideo;
                // 遥控/手机端传来的路径是正斜杠（H:/a/b.mp4），cache.json 里是反斜杠（H:\a\b.mp4），
                // 直接字符串比较会误判成「缓存来自其他视频」，这里先统一分隔符再比。
                var match = string.Equals(NormalizePathForCompare(cached),
                                          NormalizePathForCompare(fingerprint),
                                          StringComparison.OrdinalIgnoreCase);
                return (match ? TempCacheStatus.Match : TempCacheStatus.Mismatch, cached);
            }
        }
        catch { }
        return (TempCacheStatus.Mismatch, "");
    }

    /// <summary>路径比较用归一化：统一分隔符并尽量转成完整路径（遥控端传正斜杠时避免误判）。</summary>
    private static string NormalizePathForCompare(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var s = path.Trim().Replace('/', '\\');
        try { s = Path.GetFullPath(s); } catch { }
        return s.TrimEnd('\\');
    }

    /// <summary>接受临时目录并覆盖其旧缓存（清空该目录中间产物后设置）</summary>
    public void AcceptTempRoot(string dir)
    {
        CleanTempIn(dir);
        TempRoot = dir;
        Directory.CreateDirectory(dir);
    }

    public void ClearLog() => _logger.Clear();

    /// <summary>复制全部日志到剪贴板（纯文本，含时间戳与级别）。</summary>
    public void CopyLog()
    {
        var sb = new StringBuilder();
        foreach (var e in _logger.LogEntries)
            sb.AppendLine(e.ToString());
        var text = sb.ToString();
        if (string.IsNullOrEmpty(text))
        {
            _logger.Info("日志为空，无可复制内容");
            return;
        }
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            _logger.Info($"已复制 {_logger.LogEntries.Count} 条日志到剪贴板");
        }
        catch (Exception ex)
        {
            _logger.Error($"复制日志失败: {ex.Message}");
        }
    }

    // ===================== 环境/快捷 =====================

    public string CheckEnvironment()
    {
        var results = _env.CheckAll();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("==== 环境检测结果 ====");
        foreach (var r in results)
        {
            sb.Append($"[{r.Status}] {r.Name}");
            if (!string.IsNullOrEmpty(r.Extra)) sb.Append($"  ({r.Extra})");
            sb.AppendLine();
            foreach (var line in r.Lines)
                sb.AppendLine($"        · {line}");
            if (!string.IsNullOrEmpty(r.Hint)) sb.AppendLine($"        → {r.Hint}");
        }
        sb.AppendLine("====================");
        var text = sb.ToString();
        _logger.Info(text);
        return text;
    }

    public string CheckGpu()
    {
        var g = Gpu; // 遥控远端时 Gpu 已被换成远端显卡，否则是本机显卡
        var text = $"显卡: {g.Name}\n显存: {g.VramText}\nNVIDIA: {g.IsNvidia}\nRTX 系列: {(g.IsRtx ? $"RTX {g.Series} 系列" : "否")}\n驱动: {g.DriverVersion}\n支持 HDR: {g.SupportsHdr}";
        _logger.Info(text);
        return text;
    }

    /// <summary>本地版本号（标题栏显示 v{Version}）。以程序集版本为准：配置文件里的 Version 是出厂模板值，
    /// MSIX 升级时 %LOCALAPPDATA% 下的旧配置不会被覆盖，读配置会让标题栏一直停在旧版本。</summary>
    public string Version =>
        typeof(MainViewModel).Assembly.GetName().Version is { Major: > 0 } v
            ? $"{v.Major}.{v.Minor}.{v.Build}"
            : _app.Version;

    /// <summary>配置文件中保存的主题模式（light/dark/system/acrylic）</summary>
    public string SavedTheme => _app.Theme;

    // ===================== 界面整体缩放 =====================

    /// <summary>界面缩放档位（0=100% / 1=110% / 2=125% / 3=150%），设置页下拉框双向绑定。</summary>
    [ObservableProperty] private int _uiZoomIndex;

    partial void OnUiZoomIndexChanged(int value)
    {
        _app.UiZoom = ZoomForIndex(value);
        _settings.Save(_app, _pathConfig);
        App.MainWindow?.ApplyUiZoom(_app.UiZoom);
    }

    /// <summary>界面缩放倍率（窗口创建时读取初始值）</summary>
    public double UiZoom => ZoomForIndex(UiZoomIndex);

    /// <summary>档位 → 倍率</summary>
    public static double ZoomForIndex(int index) => index switch
    {
        1 => 1.10,
        2 => 1.25,
        3 => 1.50,
        _ => 1.00
    };

    /// <summary>配置里的倍率 → 最接近的档位（旧配置或手改数值时对齐）</summary>
    public static int IndexForZoom(double zoom) =>
        zoom >= 1.50 ? 3 : zoom >= 1.25 ? 2 : zoom >= 1.10 ? 1 : 0;

    /// <summary>设置主题模式并立即写入配置文件（下次启动恢复）</summary>
    public void SetThemeMode(string theme)
    {
        _app.Theme = theme;
        _settings.Save(_app, _pathConfig);
    }

    /// <summary>切换界面语言并持久化（Loc.Set 会广播 LanguageChanged，窗口据此重新本地化界面）。</summary>
    public void SetLanguage(string code)
    {
        Loc.Set(code);
        _app.Language = code;
        _settings.Save(_app, _pathConfig);
        _logger.Info($"界面语言已切换: {Loc.CurrentName}（{Loc.Current}）");
    }

    // ===================== 匿名遥测（仅首次启动询问一次） =====================
    /// <summary>是否还需要询问遥测同意（用户尚未做出选择时为 true；同意/拒绝后均为 false，不再询问）</summary>
    public bool NeedsTelemetryConsent => string.IsNullOrEmpty(_app.TelemetryConsent);

    /// <summary>记录用户对遥测的选择并落盘。同意后不立即上报，而是从下一次点「开始处理」起每次上报一条</summary>
    public void SetTelemetryConsent(bool agreed)
    {
        _app.TelemetryConsent = agreed ? "agreed" : "declined";
        _settings.Save(_app, _pathConfig);
        _logger.Info(agreed
            ? "用户同意上传遥测数据：之后每次开始处理都会静默上报一条匿名记录"
            : "用户不同意上传遥测数据：不上传任何数据，后续也不再询问");
    }

    /// <summary>本次实际勾选的功能清单（遥测 Runon 字段）。取运行时勾选而非保存的默认值——
    /// 用户可能改了勾选但没点"保存当前设置为默认"。</summary>
    private string DescribeRunOn()
    {
        var parts = new List<string>();
        if (SplitFrames) parts.Add("拆分");
        if (SuperResolution) parts.Add("超分");
        if (Interpolation) parts.Add("补帧");
        if (DedupEnabled) parts.Add(DedupMode == "uhd" ? "帧去重(完美)" : "帧去重(性能)");
        if (AudioSrEnabled) parts.Add(AudioSrPrecision == "fp32" ? "音频超分(FP32)" : "音频超分(FP16)");
        if (TurboMode) parts.Add("涡轮模式");
        if (MergeVideo) parts.Add("合并视频");
        if (MergeAudio) parts.Add("合并音频");
        if (SdrToHdr) parts.Add("SDR→HDR");
        if (_app.UseCpuProcessing) parts.Add("CPU处理");
        return parts.Count == 0 ? "无" : string.Join("，", parts);
    }

    /// <summary>首次启动的全屏欢迎动画是否已经看过。</summary>
    public bool WelcomeShown => _app.WelcomeShown;

    /// <summary>标记欢迎动画已看过并落盘（下次启动不再出现）。</summary>
    public void MarkWelcomeShown()
    {
        _app.WelcomeShown = true;
        SaveSettings();
    }

    public void SaveSettings()
    {
        _app.DefaultSrModel = SrModel;
        _app.DefaultIfModel = IfModel;
        _app.DefaultSrScale = SrScale;
        _app.DefaultIfMultiplier = IfMultiplier;
        // 同步保存当前勾选的步骤作为"默认步骤"（首次向导自检 / 下次勾选恢复按此执行）
        _app.DefaultSplitFrames = SplitFrames;
        _app.DefaultSuperResolution = SuperResolution;
        _app.DefaultInterpolation = Interpolation;
        _app.DefaultMergeVideo = MergeVideo;
        _app.DefaultMergeAudio = MergeAudio;
        _app.DefaultSdrToHdr = SdrToHdr;
        _settings.Save(_app, _pathConfig);
    }
}

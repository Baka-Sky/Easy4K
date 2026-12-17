namespace Easy4K.Models;

/// <summary>持久化到 appsettings.json 的用户配置（运行时也可改）</summary>
public sealed class AppSettings
{
    public bool TestModeEnabled { get; set; }
    public string ToolsRoot { get; set; } = "Tools";
    public string TempRoot { get; set; } = "Temp";
    public string OutputRoot { get; set; } = "Output";

    /// <summary>界面整体缩放倍率（1.0 / 1.1 / 1.25 / 1.5）：Viewbox 等比放大整个界面，
    /// 解决窗口最大化后界面太稀疏的问题。</summary>
    public double UiZoom { get; set; } = 1.0;

    public string DefaultSrModel { get; set; } = "realesr-animevideov3";
    public string DefaultIfModel { get; set; } = "rife-v4.6";
    public int DefaultSrScale { get; set; } = 2;
    public int DefaultIfMultiplier { get; set; } = 2;
    /// <summary>补帧目标帧率（&gt;0 时优先于倍率，输出 fps 精确等于该值）；0 = 用倍率</summary>
    public double TargetFps { get; set; }

    /// <summary>用户自定义线程数（proc/save），命令 -j 1:{n}:{n}，范围 1-32（旧字段，保留做迁移）</summary>
    public int ThreadCount { get; set; } = 2;
    /// <summary>超分解码（-j 的 load 段）线程</summary>
    public int SrDecodeThreads { get; set; } = 1;
    /// <summary>超分推理+编码（-j 的 proc:save 段）线程</summary>
    public int SrEncodeThreads { get; set; } = 2;
    /// <summary>补帧解码（-j 的 load 段）线程</summary>
    public int IfDecodeThreads { get; set; } = 1;
    /// <summary>补帧推理+编码（-j 的 proc:save 段）线程</summary>
    public int IfEncodeThreads { get; set; } = 2;
    /// <summary>流水线使用的 Vulkan 设备序号：0=默认设备，1/2=指定设备（核显机器可手动选独显）</summary>
    public int PipelineGpuIndex { get; set; } = 0;
    /// <summary>安全帧率：遇到 Vulkan 设备丢失/显存溢出时自动停止处理（不降级重试）</summary>
    public bool UseSafeFrameRate { get; set; } = true;
    /// <summary>降低部分画质以降低显存占用（-u UHD 模式），可与安全帧率共存</summary>
    public bool LowerQualityForVram { get; set; }
    /// <summary>崩溃降级时尝试启用 UHD 模式：关闭安全帧率后补帧崩溃，1:1:1 重试时额外加 -u 省显存</summary>
    public bool RetryUhdOnCrash { get; set; }
    /// <summary>使 FFmpeg 尝试使用 GPU 加速（拆帧解码 -hwaccel / 合并帧 GPU 编码器优先，失败自动回退 CPU）</summary>
    public bool UseGpuAcceleration { get; set; } = true;
    /// <summary>使用 TensorRT 加速 PyTorch 轨补帧（vfi_driver 用 torch-tensorrt 编译模型；仅 NVIDIA，首次编译较慢）</summary>
    public bool UseTensorRt { get; set; }
    /// <summary>使用 CPU 处理所有模型（超分/补帧 NCNN -g -1），速度慢，仅在 GPU 不可用/不稳定时使用</summary>
    public bool UseCpuProcessing { get; set; }

    /// <summary>HDR 转换饱和度（NVEncC --vpp-ngx-truehdr saturation，最高 200）</summary>
    public int HdrSaturation { get; set; } = 200;
    /// <summary>HDR 转换对比度（NVEncC --vpp-ngx-truehdr contrast，最高 200）</summary>
    public int HdrContrast { get; set; } = 200;

    /// <summary>AI HDR 重建的亮度强度（百分比，50~150，100 = 模型原始映射）。
    /// 只作用于 HDRTVNet++ 路径：在 PQ 线性光域整体乘一个增益，再重新编码回 PQ。</summary>
    public int HdrAiStrength { get; set; } = 100;

    /// <summary>以后不再爆红：勾选后不再显示红色级警告（如显卡显存不足）</summary>
    public bool SuppressRedWarning { get; set; }

    /// <summary>远程链接安全密钥（DPAPI 当前用户加密后的 Base64）。为空表示未设置。</summary>
    public string RemoteAccessKeyProtected { get; set; } = "";

    public string EncodePreset { get; set; } = "medium";

    /// <summary>CPU 编码（libx265）的 CRF 质量档 0~51：越小越不压缩，画质越好但成片体积越大（默认 18）</summary>
    public int Crf { get; set; } = 18;

    /// <summary>硬件编码质量模式："" = 用默认档 / "cq" = 恒定质量（NVENC -cq、AMF -qp_i/-qp_p、QSV -global_quality）/ "qp" = 固定量化参数（NVENC -rc constqp -qp、AMF cqp、QSV -q）。两者互斥。</summary>
    public string HwQualityMode { get; set; } = "";

    /// <summary>合并帧时的 FFmpeg HEVC 编码器；空 = 按厂商，手动选择仅在开发/测试模式生效。</summary>
    public string PreferredHardwareEncoder { get; set; } = "";

    /// <summary>硬件编码的 CQ / QP 取值 0~51：越小画质越好、码率越高（默认 18）</summary>
    public int HwQuality { get; set; } = 18;

    /// <summary>保留原视频内嵌字幕：合并成片时把原文件里的字幕流复制过去（仅检测到字幕时可开）</summary>
    public bool KeepSubtitles { get; set; }

    /// <summary>嵌入原视频元数据：出片前把原文件的标题/艺人/注释等标签写回成品（仅检测到元数据时可开）</summary>
    public bool EmbedMetadata { get; set; }

    /// <summary>嵌入原视频封面：出片前把原文件的封面图写回成品（仅检测到封面时可开）</summary>
    public bool EmbedCover { get; set; }

    public string Language { get; set; } = "zh-CN";
    public string Theme { get; set; } = "system";
    /// <summary>图片背景主题（theme=image）使用的背景图路径，空 = 未选择（退化为普通亚克力）</summary>
    public string BackgroundImage { get; set; } = "";
    /// <summary>图片背景主题中覆盖在背景图上的亚克力浓度（0-100，越大越糊/越暗、文字越清晰）</summary>
    public int BackdropAcrylicPercent { get; set; } = 45;

    // ===================== 电源 =====================
    /// <summary>启动时禁止 Windows 自动休眠：Easy4K 运行期间持续向系统申请唤醒，
    /// 避免长时间处理被睡眠打断（不阻止关闭显示器或自动锁屏）</summary>
    public bool PreventAutoSleep { get; set; }

    // ===================== 首次运行向导 / 启动自检 =====================
    /// <summary>首次运行欢迎向导是否已完成（协议/硬件声明/报告目录/主题等均已配置）</summary>
    public bool SetupCompleted { get; set; }

    /// <summary>首次启动的全屏欢迎动画是否已经看过（看完或跳过后不再出现）</summary>
    public bool WelcomeShown { get; set; }

    /// <summary>每次启动是否先用 Res 里的 1 秒测试视频按保存的默认步骤跑一遍自检，通过后再进入正式界面</summary>
    public bool StartupSelfTest { get; set; } = true;

    /// <summary>跳过视频审查：合并完成后不再用 ffprobe 比对成品帧数与帧目录帧数（默认关闭，即照常审查）</summary>
    public bool SkipVideoReview { get; set; }

    // ===================== 处理完成 HTML 报告 =====================
    /// <summary>处理完成后是否自动生成 HTML 报告（记录本次选项/命令/抽帧）</summary>
    public bool ReportEnabled { get; set; } = true;
    /// <summary>报告保存目录（相对运行根，支持绝对路径），空时默认 Reports</summary>
    public string ReportDir { get; set; } = "Reports";
    /// <summary>报告生成后是否自动用默认浏览器打开</summary>
    public bool ReportAutoOpen { get; set; } = true;

    // ===================== "保存当前设置为默认"时的默认步骤（启动自检按此执行） =====================
    public bool DefaultSplitFrames { get; set; } = true;
    public bool DefaultSuperResolution { get; set; } = true;
    public bool DefaultInterpolation { get; set; } = true;
    public bool DefaultMergeVideo { get; set; } = true;
    public bool DefaultMergeAudio { get; set; } = true;
    public bool DefaultSdrToHdr { get; set; }

    // ===================== 帧去重（高级模式） =====================
    /// <summary>相邻帧去重开关：开启后在超分/补帧前剔除重复帧，处理完按索引表回填，成品时长与音频不变</summary>
    public bool DedupEnabled { get; set; }
    /// <summary>去重模式：performance = FP16 半精度 AI 模型（阈值 0.60）；uhd = FP32 单精度 AI 模型（阈值 0.50）</summary>
    public string DedupMode { get; set; } = "performance";

    // ===================== 音频超分 AudioSR（高级模式） =====================
    /// <summary>音频超分开关：开启后音频不再由 ffmpeg 重采样，改由 AudioSR 升到 48kHz 后再嵌入</summary>
    public bool AudioSrEnabled { get; set; }
    /// <summary>精度档：fp16 = 低精度性能模式（仅 GPU）；fp32 = 高精度完美模式（CPU/GPU 均可）</summary>
    public string AudioSrPrecision { get; set; } = "fp16";

    // ===================== 单文件超分（主页「单文件」卡片） =====================
    /// <summary>单文件种类：0 图片 / 1 音频 / 2 视频音频超分 / 3 视频 HDR</summary>
    public int SfKindIndex { get; set; }
    /// <summary>单文件图片超分倍率（2/3/4）</summary>
    public int SfImageScale { get; set; } = 2;
    /// <summary>单文件图片超分模型名（如 realesr-animevideov3-x2）</summary>
    public string SfImageModel { get; set; } = "";
    /// <summary>单文件音频超分精度：fp16 = 低精度性能模式 / fp32 = 高精度完美模式</summary>
    public string SfAudioPrecision { get; set; } = "fp16";

    /// <summary>倒转超分/补帧流水线：默认先超分后补帧；开启后先补帧后超分。
    /// 仅在超分与补帧都走帧级处理（非 DLSS）且同时勾选时生效。</summary>
    public bool ReverseSrIfOrder { get; set; }

    // ===================== 涡轮模式 =====================
    /// <summary>涡轮模式：帧序列按块切分，超分与补帧两条 GPU 流水经有界队列同时推进（CPU 侧负责准备块输入）。
    /// 数据吞吐很大，要求临时目录位于固态存储介质。</summary>
    public bool TurboMode { get; set; }
    /// <summary>涡轮模式每块帧数：太小会反复加载模型，太大会降低并行度（默认 240）</summary>
    public int TurboBlockFrames { get; set; } = 240;
    /// <summary>涡轮分段数（1 ~ 5）：把视频按帧号切成 N 段，每段各自跑一条完整流水线并行处理，
    /// 跑完按顺序汇总帧再统一合并。1 = 不分段。</summary>
    public int TurboSegments { get; set; } = 2;

    /// <summary>转场保护（PySceneDetect）：补帧时检测镜头切换，转场处不做插值（复制上一帧），
    /// 消除跨镜混合产生的鬼影；也消除帧去重回填后跨段插值的异常鬼影。
    /// 默认关闭：需要额外解码一遍源视频，且部分片源（图片式/幻灯片式）容易误判。</summary>
    public bool SceneGuardEnabled { get; set; } = false;

    // ===================== 远程控制 =====================
    /// <summary>每次启动 Easy4K 自动进入远程连接模式（等价于启动时附加 --remote）。
    /// 开启后启动即监听 11451 并进入等待客户端连接界面，不用每次手动点「启动远程控制」。</summary>
    public bool AutoRemoteOnStartup { get; set; }

    // ===================== 匿名遥测 =====================
    /// <summary>遥测同意状态：空 = 尚未询问（首次进主界面弹一次同意窗）；agreed = 已同意并上报；declined = 已拒绝，不再询问</summary>
    public string TelemetryConsent { get; set; } = "";

    /// <summary>本地版本号（从 appsettings.json 读取，仅用于显示与更新对比，不写死默认值）</summary>
    public string Version { get; set; } = "";
}

/// <summary>工具子目录相对 ToolsRoot 的路径</summary>
public sealed class ToolPathConfig
{
    /// <summary>FFmpeg 8.x 目录（只保留 8 系列，目录名即版本号）</summary>
    public string FFmpegDir { get; set; } = "FFmpeg-8";
    public string FFprobeDir { get; set; } = "FFmpeg-8";
    public string RealEsrganDir { get; set; } = "realesrgan-ncnn";
    public string RifeDir { get; set; } = "rife";
    public string NvEncDir { get; set; } = "NVEncC-7";
}

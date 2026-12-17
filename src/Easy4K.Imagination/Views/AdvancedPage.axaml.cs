using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Easy4K.Imagination.Compat;
using Easy4K.LuminolEngine;
using Easy4K.LuminolEngine.CommandBuilders;
using Easy4K.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Easy4K.Imagination.Views;

/// <summary>高级页（Avalonia 迁移版）：帧去重 / 音频超分 / 转场优化 / 涡轮 / 性能选项。</summary>
public partial class AdvancedPage : UserControl
{
    private MainViewModel Vm => App.Services;

    private int _lastConfirmedThreads;
    private bool _threadSyncing;
    private static bool _threadWarnShown;
    private bool _threadDialogOpen;
    private bool _cpuDialogOpen;
    private bool _cpuDialogFromLoad;
    private bool _dedupSyncing;
    private bool _audioSrSyncing;
    private bool _turboUiReady;
    private static bool _turboDiskWarnedThisLaunch;

    private bool AudioSrFp16Available => Vm.Tools.AudioSrFp16Exists;

    public AdvancedPage()
    {
        InitializeComponent();
        DataContext = this;

        _cpuDialogFromLoad = true;
        CpuProcessingCb.IsChecked = Vm.UseCpuProcessing;
        _cpuDialogFromLoad = false;

        _lastConfirmedThreads = Vm.ThreadCount;

        ApplyCardArt();
        ActualThemeVariantChanged += (_, _) => ApplyCardArt();

        _dedupSyncing = true;
        DedupPerfRb.IsChecked = Vm.DedupMode != "uhd";
        DedupUhdRb.IsChecked = Vm.DedupMode == "uhd";
        _dedupSyncing = false;
        UpdateDedupHint();

        SyncAudioSrFromVm();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged += OnVmPropertyChanged;
            UpdateCpuDependentCheckBoxes();
            _turboUiReady = true;
            WarnTurboHddOnStartup();
        };
        Unloaded += (_, _) => Vm.PropertyChanged -= OnVmPropertyChanged;
    }

    // ===================== 卡片插图 =====================

    private void ApplyCardArt()
    {
        var dedup = Ui.LoadAssetBitmap(Ui.ThemeArtName("DedupArt"), 300);
        if (dedup is not null)
        {
            DedupArt.Source = dedup;
            DedupArt.IsVisible = true;
        }

        var audio = Ui.LoadAssetBitmap(Ui.ThemeArtName("AudioSrArt"), 300);
        if (audio is not null)
        {
            AudioSrArt.Source = audio;
            AudioSrArt.IsVisible = true;
        }
    }

    // ===================== 帧去重 =====================

    private void OnDedupModeChecked(object? sender, RoutedEventArgs e)
    {
        if (_dedupSyncing) return;
        Vm.DedupMode = DedupUhdRb.IsChecked == true ? "uhd" : "performance";
        UpdateDedupHint();
    }

    private void UpdateDedupHint()
    {
        var uhd = Vm.DedupMode == "uhd";
        DedupHint.Text = uhd
            ? "当前：FP32 单精度模型，相似度 ≥ 0.50 判为重复。边界帧（轻微渐变/压缩噪点）判得更细，代价是显存与算力占用更高。"
            : "当前：FP16 半精度模型，相似度 ≥ 0.60 判为重复。速度更快、显存占用更低，误删更少，动画与批量预处理首选。";
    }

    private async void OnDedupInfoClick(object? sender, RoutedEventArgs e)
    {
        await Ui.AlertAsync("帧去重：怎么判、两种模式怎么选",
            "【它在做什么】\n超分和补帧只对「画面有变化」的帧有意义。这个功能用 AI 判断相邻两帧是不是同一张画面，重复的帧不进超分/补帧，"
            + "合并成视频前再按索引表把帧原样补回，所以成品时长、帧率、音频与原片完全一致。\n\n"
            + "【怎么判的：整帧分块 + 孪生网络】\n把两张相邻帧在同一坐标上切成 128×128 的小块，每对小块送进孪生网络（SFDP Siamese Net，ONNX），"
            + "输出 0~1 的相似度；整帧取所有块里的最低分作为结论——只要有一块明显不同，两帧就不可能完全相同。\n\n"
            + "【Performance Mode 性能模式（FP16）】\n半精度模型，相似度 ≥ 0.60 判为重复。速度更快、显存占用更低、误删更少。\n\n"
            + "【UHD Mode 完美模式（FP32）】\n单精度模型，相似度 ≥ 0.50 判为重复。对轻微渐变、压缩噪点这类边界帧判得更细，代价是算力与显存占用更高。\n\n"
            + "【运行时行为】\n推理后端优先 DirectML，显卡不支持时自动回退 CPU；模型缺失或加载失败时回退到旧的四阶判决器，不影响出片。");
    }

    // ===================== 音频超分 =====================

    private void SyncAudioSrFromVm()
    {
        if (Vm.UseCpuProcessing && Vm.AudioSrPrecision == "fp16") Vm.AudioSrPrecision = "fp32";
        _audioSrSyncing = true;
        AudioSrFp16Rb.IsEnabled = AudioSrFp16Available;
        AudioSrFp16Rb.IsChecked = Vm.AudioSrPrecision == "fp16";
        AudioSrFp32Rb.IsChecked = Vm.AudioSrPrecision != "fp16";
        _audioSrSyncing = false;
        UpdateAudioSrHint();
    }

    private void UpdateAudioSrHint()
    {
        AudioSrFp16Rb.IsEnabled = AudioSrFp16Available;
        if (!Vm.Tools.AudioSrScriptExists)
            AudioSrHint.Text = "未找到 Tools\\AudioSR\\audiosr_onnx.py，音频超分无法启用。";
        else if (!AudioSrFp16Available)
            AudioSrHint.Text = "未检测到 FP16 权重包（Tools\\AudioSR\\models-fp16），该选项不可用；请放入权重包或改用 FP32。";
        else if (Vm.UseCpuProcessing)
            AudioSrHint.Text = "已开启 CPU 处理模式：AudioSR 只能用 FP32 高精度（FP16 权重包需要 GPU，选了会自动改回 FP32）。";
        else
            AudioSrHint.Text = "精度跟随你的选择，后端降级不会改档：N 卡按 CUDA → DirectML → CPU 逐级尝试，其它显卡按 DirectML → CPU。";
    }

    private void RevertAudioSrToFp32()
    {
        _audioSrSyncing = true;
        AudioSrFp32Rb.IsChecked = true;
        _audioSrSyncing = false;
        if (Vm.AudioSrPrecision != "fp32") Vm.AudioSrPrecision = "fp32";
        UpdateAudioSrHint();
    }

    private async Task ShowAudioSrFp16BlockedAsync()
    {
        await Ui.AlertAsync("CPU 处理模式下不能用 FP16",
            "FP16 权重包只能在 GPU 上推理，已经开启「使用 CPU 处理所有模型」，所以音频超分精度只能是 FP32。\n\n"
            + "本次已把精度改回 FP32 高精度；想用 FP16 请先关掉 CPU 处理模式。");
    }

    private async void OnAudioSrPrecisionChecked(object? sender, RoutedEventArgs e)
    {
        if (_audioSrSyncing) return;
        var wantFp16 = AudioSrFp16Rb.IsChecked == true;

        if (wantFp16 && Vm.UseCpuProcessing)
        {
            RevertAudioSrToFp32();
            await ShowAudioSrFp16BlockedAsync();
            return;
        }
        if (wantFp16 && !AudioSrFp16Available)
        {
            RevertAudioSrToFp32();
            return;
        }

        Vm.AudioSrPrecision = wantFp16 ? "fp16" : "fp32";
        UpdateAudioSrHint();
    }

    private async void OnAudioSrInfoClick(object? sender, RoutedEventArgs e)
    {
        await Ui.AlertAsync("音频超分：两档精度",
            "用途：把低码率/带宽受限的音轨升采样成 48kHz 高带宽音频（AudioSR，扩散模型 + 声码器重建高频）。\n\n"
            + "产物去向跟随主页的「将原音频合并进新视频」：勾选 → 替换视频音轨；未勾选 → 单独输出 48kHz WAV。\n\n"
            + "【FP16 低精度性能模式】\n权重以半精度存放，显存占用更小，实测速度比 FP32 快约 10%~20%，听感差异极小；建议跑在显卡上。\n\n"
            + "【FP32 高精度完美模式】\n官方原始精度，画质基准，CPU 与 GPU 都能跑。\n\n"
            + "【后端选择与回退】\nN 卡按 CUDA → DirectML → CPU 逐级尝试，其它显卡按 DirectML → CPU；精度档不受影响。\n\n"
            + "【失败与回退】\n任何一步失败都只影响音频：自动回退成原音轨 + ffmpeg 重采样，视频处理结果照常产出。");
    }

    // ===================== 涡轮 =====================

    private async Task<FAContentDialogResult> ShowTurboHddWarningAsync()
    {
        var dlg = new FAContentDialog
        {
            Title = "涡轮模式：检测到机械硬盘",
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                Content = new TextBlock
                {
                    Text = "涡轮模式会让拆帧、去重判决、回填、超分、补帧同时读写临时目录，机械硬盘的随机读写能力撑不住这种吞吐，开启后很可能比普通模式更慢。\n\n"
                         + $"当前临时目录：\n{Vm.TempRoot}\n\n该目录位于机械硬盘（HDD）。建议先改到固态硬盘（SSD / NVMe）再开启。",
                    TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    FontSize = 12,
                },
            },
            PrimaryButtonText = "切换硬盘",
            CloseButtonText = "关闭",
            DefaultButton = FAContentDialogButton.Close,
        };
        return await dlg.ShowAsync(App.MainWindow);
    }

    private async void OnTurboToggled(object? sender, RoutedEventArgs e)
    {
        if (!_turboUiReady) return;
        if (TurboSwitch.IsChecked != true) return;

        var kind = await Task.Run(() => StorageMediaDetector.DetectForPath(Vm.TempRoot));
        if (kind != StorageMediaDetector.MediaKind.Hdd) return;

        _turboDiskWarnedThisLaunch = true;
        var result = await ShowTurboHddWarningAsync();

        TurboSwitch.IsChecked = false;
        Vm.TurboMode = false;

        if (result == FAContentDialogResult.Primary && App.MainWindow is not null)
            await App.MainWindow.ChooseTempFolderAsync();
    }

    private async void WarnTurboHddOnStartup()
    {
        if (_turboDiskWarnedThisLaunch || !Vm.TurboMode) return;
        _turboDiskWarnedThisLaunch = true;
        try
        {
            var kind = await Task.Run(() => StorageMediaDetector.DetectForPath(Vm.TempRoot));
            if (kind != StorageMediaDetector.MediaKind.Hdd) return;

            var result = await ShowTurboHddWarningAsync();
            TurboSwitch.IsChecked = false;
            Vm.TurboMode = false;
            if (result == FAContentDialogResult.Primary && App.MainWindow is not null)
                await App.MainWindow.ChooseTempFolderAsync();
        }
        catch { }
    }

    private async void OnTurboInfoClick(object? sender, RoutedEventArgs e)
    {
        await Ui.AlertAsync("涡轮模式：多段流水线并行",
            "平时处理是「一段一段排队」：拆帧全部跑完才轮到超分，超分跑完才轮到补帧。\n\n"
            + "【涡轮模式做了什么】\n把视频按帧号精确切成 N 段（1 ~ 5 段），每段单独跑一条完整流水线同时开工；"
            + "所有段完成后按顺序汇总帧、重新编号，再统一做 AudioSR / 合并 / HDR / 视频审查。\n\n"
            + "【线程固定 1:1:1】\nN 条流水线并行时，每条再各开多线程只会互相抢 CPU 和显存，所以开启涡轮期间线程被锁定为 1:1:1。\n\n"
            + "【结果一致性】\n段与段之间不重叠也不缺帧，成片时长、帧率、音频对齐与不开涡轮时一致。\n\n"
            + "【为什么要求固态临时目录】\n多段流水会同时读写各自的临时目录，机械硬盘的随机读写会成为瓶颈。\n\n"
            + "【失败处理】\n任意一段失败即整次任务失败并生成完整 ERROR 报告；原有保护照常生效。");
    }

    // ===================== CPU 处理模式 =====================

    private void UpdateCpuDependentCheckBoxes()
    {
        var enabled = !Vm.UseCpuProcessing;
        SafeFrameRateCb.IsEnabled = enabled;
        LowerQualityCb.IsEnabled = enabled;
        GpuAccelerationCb.IsEnabled = enabled;
        PipelineGpuCb.IsEnabled = enabled;
        CpuProcessingCb.IsEnabled = true;

        if (!enabled && !string.IsNullOrEmpty(Vm.HwQualityMode)) Vm.HwQualityMode = "";
        HwCqCb.IsEnabled = enabled;
        HwQpCb.IsEnabled = enabled;
        HwQualityBox.IsEnabled = enabled;
        HwQualityLabel.Opacity = enabled ? 1.0 : 0.35;
        HwQualityHint.Opacity = enabled ? 0.6 : 0.25;
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Vm.AudioSrPrecision))
        {
            if ((AudioSrFp16Rb.IsChecked == true) != (Vm.AudioSrPrecision == "fp16")) SyncAudioSrFromVm();
            else UpdateAudioSrHint();
            return;
        }
        if (e.PropertyName != nameof(Vm.UseCpuProcessing)) return;

        UpdateCpuDependentCheckBoxes();
        if (CpuProcessingCb.IsChecked != Vm.UseCpuProcessing)
            CpuProcessingCb.IsChecked = Vm.UseCpuProcessing;

        if (Vm.UseCpuProcessing && Vm.AudioSrPrecision == "fp16") RevertAudioSrToFp32();
        UpdateAudioSrHint();
    }

    private async void OnUseCpuProcessingChanged(object? sender, RoutedEventArgs e)
    {
        if (_cpuDialogFromLoad) return;
        if (CpuProcessingCb.IsChecked != true)
        {
            if (Vm.UseCpuProcessing) Vm.UseCpuProcessing = false;
            return;
        }
        if (_cpuDialogOpen) return;
        _cpuDialogOpen = true;
        try
        {
            var ok = await Ui.ConfirmAsync("不建议开启 CPU 处理",
                "开启后所有模型（超分/补帧）将使用 CPU 推理，处理速度会大幅下降（可能比 GPU 慢 10 倍以上）。\n\n"
                + "仅在显卡不可用（驱动故障/设备丢失）或不稳定时才建议开启。确定要继续吗？",
                "继续开启", "取消", defaultPrimary: false);
            if (ok)
            {
                var hadFp16 = Vm.AudioSrPrecision == "fp16";
                Vm.UseCpuProcessing = true;
                if (hadFp16) await ShowAudioSrFp16BlockedAsync();
            }
            else
            {
                _cpuDialogFromLoad = true;
                try
                {
                    CpuProcessingCb.IsChecked = false;
                    Vm.UseCpuProcessing = false;
                }
                finally { _cpuDialogFromLoad = false; }
            }
        }
        finally { _cpuDialogOpen = false; }
    }

    // ===================== 线程滑块 =====================

    private async void OnThreadSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_threadSyncing) return;
        var newVal = (int)Math.Round(e.NewValue);
        if (newVal == _lastConfirmedThreads) return;

        if (newVal >= 8 && newVal > _lastConfirmedThreads)
        {
            if (_threadWarnShown)
            {
                _lastConfirmedThreads = newVal;
                return;
            }
            if (_threadDialogOpen) return;
            _threadDialogOpen = true;

            FAContentDialogResult result;
            try
            {
                var dlg = new FAContentDialog
                {
                    Title = "高线程警告",
                    Content = new TextBlock
                    {
                        Text = $"将线程设置为 1:{newVal}:{newVal} 可能会导致 Vulkan 设备丢失或显卡内存溢出，您确定？",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    PrimaryButtonText = "是",
                    CloseButtonText = "否",
                    DefaultButton = FAContentDialogButton.Close,
                };
                result = await dlg.ShowAsync(App.MainWindow);
            }
            finally { _threadDialogOpen = false; }

            if (result != FAContentDialogResult.Primary)
            {
                _threadSyncing = true;
                try
                {
                    if (sender is Slider s2) s2.Value = _lastConfirmedThreads;
                    Vm.ThreadCount = _lastConfirmedThreads;
                }
                finally { _threadSyncing = false; }
                return;
            }
            _threadWarnShown = true;
        }
        _lastConfirmedThreads = newVal;
    }

    private async void OnBrowseReportDir(object? sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not null) await App.MainWindow.ChooseReportFolderAsync();
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Easy4K.Imagination.Compat;
using Easy4K.Models;
using Easy4K.ViewModels;

namespace Easy4K.Imagination.Views;

/// <summary>进行中页（Avalonia 迁移版）：总进度 + 实时预览 + 命令输出 + CPU/GPU。</summary>
public partial class ProgressPage : UserControl
{
    private MainViewModel Vm => App.Services;

    private string _lastPreviewPath = "", _lastComparePath = "", _lastVerdictPath = "";
    private int _mainSeq, _compareSeq, _verdictSeq;
    private bool _compareMode;
    private long _lastMainTick, _lastCompareTick, _lastVerdictTick;
    private const int PreviewDecodeWidth = 960;
    private bool _subscribed;

    private readonly List<string> _logLines = new();
    private const int MaxLogLines = 200;
    private const int MaxLogLineChars = 1200;
    private DispatcherTimer? _logFlushTimer;
    private bool _logDirty;
    private int _verdictIndex, _compareIndex, _filterIndex;

    private sealed class PipelinePane
    {
        public required Image Image { get; init; }
        public required TextBlock Label { get; init; }
        public string Path = "";
        public long LastTick;
        public int Seq;
    }

    private readonly Dictionary<string, PipelinePane> _panes = new();
    private readonly List<string> _paneOrder = new();

    public ProgressPage()
    {
        InitializeComponent();
        DataContext = this;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        try
        {
            _logLines.Clear();
            foreach (var entry in Vm.Logger.LogEntries)
                _logLines.Add(TrimLogLine(entry.LogText));
            TrimLogLines();
            CommandLogBox.Text = string.Join("\r\n", _logLines);
            CommandLogBox.CaretIndex = CommandLogBox.Text?.Length ?? 0;
        }
        catch { }

        _logFlushTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _logFlushTimer.Tick -= OnLogFlushTick;
        _logFlushTimer.Tick += OnLogFlushTick;

        if (!_subscribed)
        {
            Vm.ProgressChanged += OnProgress;
            Vm.CleanRequested += OnCleanRequested;
            Vm.Logger.EntriesAdded += OnLogEntriesAdded;
            Vm.Logger.Cleared += OnLogCleared;
            Vm.PropertyChanged += OnVmPropertyChanged;
            _subscribed = true;
        }

        SelfTestSkipBtn.IsVisible = Vm.IsStartupSelfTest;
        UpdatePauseButton();
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        _logFlushTimer?.Stop();
        if (!_subscribed) return;
        Vm.ProgressChanged -= OnProgress;
        Vm.CleanRequested -= OnCleanRequested;
        Vm.Logger.EntriesAdded -= OnLogEntriesAdded;
        Vm.Logger.Cleared -= OnLogCleared;
        Vm.PropertyChanged -= OnVmPropertyChanged;
        _subscribed = false;
    }

    private void OnLogCleared()
    {
        Dispatcher.UIThread.Post(() =>
        {
            _logLines.Clear();
            CommandLogBox.Text = "";
        });
    }

    private void OnCleanRequested() => Dispatcher.UIThread.Post(ClearPreview);

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Vm.IsPaused) or nameof(Vm.IsProcessing) or nameof(Vm.SfRunning))
            UpdatePauseButton();
        if (e.PropertyName == nameof(Vm.PreviewBlocked) && Vm.PreviewBlocked)
            ClearPreview();
        if (e.PropertyName == nameof(Vm.IsStartupSelfTest))
            SelfTestSkipBtn.IsVisible = Vm.IsStartupSelfTest;
    }

    private void UpdatePauseButton()
    {
        PauseBtn.Content = Vm.IsPaused ? "继续" : "暂停";
        PauseBtn.IsEnabled = Vm.CanPause;
    }

    // ===================== 日志 =====================

    private void OnLogEntriesAdded(IReadOnlyList<LogEntry> entries)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                foreach (var e in entries) _logLines.Add(TrimLogLine(e.LogText));
                TrimLogLines();
                _logDirty = true;
                if (_logFlushTimer is { IsEnabled: false })
                {
                    _logFlushTimer.Interval = TimeSpan.FromMilliseconds(250);
                    _logFlushTimer.Start();
                }
            }
            catch { }
        });
    }

    private void OnLogFlushTick(object? sender, EventArgs e)
    {
        _logFlushTimer?.Stop();
        if (!_logDirty) return;
        _logDirty = false;
        try
        {
            CommandLogBox.Text = string.Join("\r\n", _logLines);
            CommandLogBox.CaretIndex = CommandLogBox.Text?.Length ?? 0;
        }
        catch { }
    }

    private static string TrimLogLine(string line)
        => line.Length <= MaxLogLineChars ? line : line[..MaxLogLineChars] + " …（超长已截断）";

    private void TrimLogLines()
    {
        if (_logLines.Count > MaxLogLines)
            _logLines.RemoveRange(0, _logLines.Count - MaxLogLines);
    }

    private async void OnCopyLog(object? sender, RoutedEventArgs e)
    {
        try
        {
            var text = string.Join("\r\n", _logLines);
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null) await clipboard.SetTextAsync(text);
            App.MainWindow?.ShowNotice("日志已复制到剪贴板", $"共 {Vm.Logs.Count} 条，可直接粘贴到问题反馈里。",
                "清空日志", () => { Vm.ClearLog(); CommandLogBox.Text = ""; _logLines.Clear(); });
        }
        catch (Exception ex)
        {
            App.MainWindow?.ShowNotice("复制日志失败", ex.Message);
        }
    }

    private void OnClearLog(object? sender, RoutedEventArgs e)
    {
        Vm.ClearLog();
        _logLines.Clear();
        CommandLogBox.Text = "";
    }

    // ===================== 预览 =====================

    private void ClearPreview()
    {
        PreviewImage.Source = null;
        _lastPreviewPath = "";
        _mainSeq++;
        _compareSeq++;
        _verdictSeq++;
        SetCompareMode(false);
        ClearPipelinePanes();
        PreviewHint.IsVisible = true;
    }

    private void OnProgress(ProcessProgress p) => Dispatcher.UIThread.Post(() =>
    {
        if (!Vm.ShowPreview) return;

        if (p.Pipelines.Count > 0)
        {
            ShowPipelinePanes(p.Pipelines);
            return;
        }
        if (_panes.Count > 0) ClearPipelinePanes();

        if (p.FrameCompareMode != _compareMode) SetCompareMode(p.FrameCompareMode);

        if (p.FrameCompareMode)
        {
            _verdictIndex = p.VerdictFrameIndex;
            _compareIndex = p.CompareFrameIndex;
            _filterIndex = (int)p.Current;
            RefreshFrameLabels();
        }

        if (p.FrameCompareMode && !string.IsNullOrEmpty(p.VerdictFramePath) && p.VerdictFramePath != _lastVerdictPath)
        {
            _lastVerdictPath = p.VerdictFramePath;
            _ = LoadPreviewAsync(p.VerdictFramePath, PreviewTarget.Verdict);
        }
        if (p.FrameCompareMode && !string.IsNullOrEmpty(p.CompareFramePath) && p.CompareFramePath != _lastComparePath)
        {
            _lastComparePath = p.CompareFramePath;
            _ = LoadPreviewAsync(p.CompareFramePath, PreviewTarget.Compare);
        }
        if (!string.IsNullOrEmpty(p.LatestFramePath) && p.LatestFramePath != _lastPreviewPath)
        {
            _lastPreviewPath = p.LatestFramePath;
            _ = LoadPreviewAsync(p.LatestFramePath, PreviewTarget.Main);
        }
    });

    private enum PreviewTarget { Verdict, Compare, Main }

    private void SetCompareMode(bool on)
    {
        _compareMode = on;
        var star = new GridLength(1, GridUnitType.Star);
        var none = new GridLength(0);
        if (SinglePreviewHost.ColumnDefinitions.Count >= 2)
        {
            SinglePreviewHost.ColumnDefinitions[0].Width = on ? star : none;
            SinglePreviewHost.ColumnDefinitions[1].Width = on ? star : none;
        }
        VerdictPane.IsVisible = on;
        ComparePane.IsVisible = on;
        PreviewCaption.IsVisible = on;
        if (!on)
        {
            VerdictImage.Source = null;
            CompareImage.Source = null;
            _lastVerdictPath = "";
            _lastComparePath = "";
            _verdictIndex = _compareIndex = _filterIndex = 0;
            RefreshFrameLabels();
        }
    }

    private void RefreshFrameLabels()
    {
        VerdictLabel.Text = FrameLabel("判决帧", _verdictIndex);
        CompareLabel.Text = FrameLabel("对比帧", _compareIndex);
        PreviewCaption.Text = FrameLabel("筛选帧", _filterIndex);
    }

    private static string FrameLabel(string source, int index)
        => index > 0 ? $"{source} · 第 {index} 帧" : source;

    private async Task LoadPreviewAsync(string path, PreviewTarget target)
    {
        var seq = target switch
        {
            PreviewTarget.Verdict => ++_verdictSeq,
            PreviewTarget.Compare => ++_compareSeq,
            _ => ++_mainSeq,
        };

        try
        {
            var now = Environment.TickCount64;
            if (target == PreviewTarget.Verdict)
            {
                if (now - _lastVerdictTick < 100) return;
                _lastVerdictTick = now;
            }
            else if (target == PreviewTarget.Compare)
            {
                if (now - _lastCompareTick < 100) return;
                _lastCompareTick = now;
            }
            else
            {
                if (now - _lastMainTick < 100) return;
                _lastMainTick = now;
            }

            byte[]? bytes;
            try { bytes = await Task.Run(() => File.ReadAllBytes(path)); }
            catch { return; }

            Bitmap? bmp = null;
            try
            {
                using var ms = new MemoryStream(bytes);
                bmp = Bitmap.DecodeToWidth(ms, PreviewDecodeWidth);
            }
            catch { return; }

            if (!Vm.ShowPreview) return;
            switch (target)
            {
                case PreviewTarget.Verdict:
                    if (seq != _verdictSeq || !_compareMode) return;
                    VerdictImage.Source = bmp;
                    break;
                case PreviewTarget.Compare:
                    if (seq != _compareSeq || !_compareMode) return;
                    CompareImage.Source = bmp;
                    break;
                default:
                    if (seq != _mainSeq) return;
                    PreviewImage.Source = bmp;
                    PreviewHint.IsVisible = false;
                    break;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Preview] 帧加载失败 {path}: {ex.Message}");
        }
    }

    // ===================== 涡轮预览 =====================

    private void ShowPipelinePanes(IReadOnlyList<PipelineFramePreview> pipelines)
    {
        EnsurePipelinePanes(pipelines);
        if (SinglePreviewHost.IsVisible)
        {
            SetCompareMode(false);
            SinglePreviewHost.IsVisible = false;
            PipelinePreviewHost.IsVisible = true;
            PreviewImage.Source = null;
        }
        PreviewHint.IsVisible = false;
        UpdatePipelinePanes(pipelines);
    }

    private void EnsurePipelinePanes(IReadOnlyList<PipelineFramePreview> pipelines)
    {
        var same = pipelines.Count == _paneOrder.Count;
        if (same)
        {
            for (var i = 0; i < pipelines.Count; i++)
            {
                if (pipelines[i].Key != _paneOrder[i]) { same = false; break; }
            }
        }
        if (same) return;

        PipelinePreviewHost.Children.Clear();
        PipelinePreviewHost.ColumnDefinitions.Clear();
        _panes.Clear();
        _paneOrder.Clear();

        for (var i = 0; i < pipelines.Count; i++)
        {
            PipelinePreviewHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var root = new Grid { Margin = new Thickness(i == 0 ? 0 : 4, 0, 0, 0) };
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var image = new Image { Stretch = Stretch.Uniform };
            var label = new TextBlock
            {
                FontSize = 12,
                Opacity = 0.65,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 3, 0, 0),
            };
            Grid.SetRow(image, 0);
            Grid.SetRow(label, 1);
            root.Children.Add(image);
            root.Children.Add(label);
            Grid.SetColumn(root, i);
            PipelinePreviewHost.Children.Add(root);

            _panes[pipelines[i].Key] = new PipelinePane { Image = image, Label = label };
            _paneOrder.Add(pipelines[i].Key);
        }
    }

    private void UpdatePipelinePanes(IReadOnlyList<PipelineFramePreview> pipelines)
    {
        foreach (var p in pipelines)
        {
            if (!_panes.TryGetValue(p.Key, out var pane)) continue;
            pane.Label.Text = p.FrameIndex > 0 ? $"{p.Label} · 第 {p.FrameIndex} 帧" : p.Label;

            if (string.IsNullOrEmpty(p.FramePath) || p.FramePath == pane.Path) continue;
            pane.Path = p.FramePath;
            var now = Environment.TickCount64;
            if (now - pane.LastTick < 100) continue;
            pane.LastTick = now;
            _ = LoadPaneImageAsync(pane, p.FramePath);
        }
    }

    private void ClearPipelinePanes()
    {
        if (_panes.Count == 0 && PipelinePreviewHost.Children.Count == 0) return;
        PipelinePreviewHost.Children.Clear();
        PipelinePreviewHost.ColumnDefinitions.Clear();
        _panes.Clear();
        _paneOrder.Clear();
        PipelinePreviewHost.IsVisible = false;
        SinglePreviewHost.IsVisible = true;
    }

    private async Task LoadPaneImageAsync(PipelinePane pane, string path)
    {
        var seq = ++pane.Seq;
        try
        {
            byte[]? bytes;
            try { bytes = await Task.Run(() => File.ReadAllBytes(path)); }
            catch { return; }

            Bitmap? bmp = null;
            try
            {
                using var ms = new MemoryStream(bytes);
                bmp = Bitmap.DecodeToWidth(ms, PreviewDecodeWidth);
            }
            catch { return; }

            if (!Vm.ShowPreview || seq != pane.Seq || pane.Path != path) return;
            pane.Image.Source = bmp;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Preview] 流水帧加载失败 {path}: {ex.Message}");
        }
    }

    // ===================== 按钮 =====================

    private void OnStop(object? sender, RoutedEventArgs e) => Vm.Stop();

    private void OnSkipSelfTest(object? sender, RoutedEventArgs e)
    {
        Vm.RequestSkipPreTest();
        App.MainWindow?.ShowNotice("已请求跳过测试", "当前测试会在几秒内停止，随后直接按当前勾选开始正式处理。");
    }

    private void OnPauseToggle(object? sender, RoutedEventArgs e)
    {
        if (Vm.IsPaused) Vm.ResumeProcessing();
        else Vm.PauseProcessing();
    }
}

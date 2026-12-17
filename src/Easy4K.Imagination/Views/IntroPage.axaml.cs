using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Easy4K.Imagination.Compat;

namespace Easy4K.Imagination.Views;

/// <summary>开场页（Avalonia 迁移版）：用 Avalonia 动画复刻入场淡入 + 缩放。</summary>
public partial class IntroPage : UserControl
{
    private DispatcherTimer? _timer;
    private readonly ScaleTransform _heroScale = new(0.82, 0.82);

    public IntroPage()
    {
        InitializeComponent();
        HeroLogo.RenderTransform = _heroScale;
        UpdateLogo();
        ActualThemeVariantChanged += (_, _) => UpdateLogo();
    }

    private void UpdateLogo()
    {
        HeroLogo.Source = Ui.LoadAssetBitmap(Ui.IsDark ? "AboutLogo_white.png" : "AboutLogo_black.png", 840);
    }

    private void OnPlay(object? sender, RoutedEventArgs e)
    {
        _timer?.Stop();
        HeroLogo.Opacity = 0;
        _heroScale.ScaleX = 0.82;
        _heroScale.ScaleY = 0.82;

        var step = 0;
        const int steps = 36; // 36 × 25ms ≈ 0.9s
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        _timer.Tick += (_, _) =>
        {
            step++;
            var t = Math.Min(1.0, step / (double)steps);
            var eased = 1 - Math.Pow(1 - t, 3);
            HeroLogo.Opacity = eased;
            _heroScale.ScaleX = 0.82 + 0.18 * eased;
            _heroScale.ScaleY = 0.82 + 0.18 * eased;
            if (step >= steps) _timer?.Stop();
        };
        _timer.Start();
    }
}

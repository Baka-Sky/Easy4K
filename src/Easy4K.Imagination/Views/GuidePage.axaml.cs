using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Easy4K.Imagination.Views;

/// <summary>引导页（Avalonia 迁移版）：演示用卡片 + 启动新手引导。</summary>
public partial class GuidePage : UserControl
{
    public GuidePage() => InitializeComponent();

    private void OnStart(object? sender, RoutedEventArgs e) => App.MainWindow?.ReplayTour();
}

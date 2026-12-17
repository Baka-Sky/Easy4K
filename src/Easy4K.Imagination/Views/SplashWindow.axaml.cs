using Avalonia.Controls;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Controls;

namespace Easy4K.Imagination.Views;

/// <summary>启动画面：整窗铺 Assets/Splash.png，检查必要组件后进主界面。</summary>
public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => App.Shutdown();

    /// <summary>启动检测失败：在启动画面上直接询问；返回 true = 仍然进入（迁移测试用）。</summary>
    public async Task<bool> ShowStartupProblemAsync(string message)
    {
        try
        {
            var dlg = new FAContentDialog
            {
                Title = "必要文件缺失",
                Content = new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new TextBlock
                    {
                        Text = message,
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                        FontSize = 13,
                    },
                },
                PrimaryButtonText = "仍然进入（迁移测试）",
                CloseButtonText = "退出",
                DefaultButton = FAContentDialogButton.Close,
            };
            return await dlg.ShowAsync(this) == FAContentDialogResult.Primary;
        }
        catch
        {
            return true;
        }
    }
}

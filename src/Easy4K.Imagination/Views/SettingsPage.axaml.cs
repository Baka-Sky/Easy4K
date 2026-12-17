using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Easy4K.Imagination.Compat;
using Easy4K.LuminolEngine;
using Easy4K.ViewModels;

namespace Easy4K.Imagination.Views;

/// <summary>设置页（Avalonia 迁移版）。</summary>
public partial class SettingsPage : UserControl
{
    private MainViewModel Vm => App.Services;
    private bool _syncing;

    public SettingsPage()
    {
        InitializeComponent();
        DataContext = this;

        ZoomCombo.ItemsSource = new[] { "100%（标准）", "110%", "125%", "150%（最大）" };
        SyncCurrentValues();

#if !DEBUG
        ReplayWelcomeButton.IsVisible = false;
#endif
    }

    private void SyncCurrentValues()
    {
        _syncing = true;
        switch (Vm.SavedTheme)
        {
            case "light": ThemeLightRb.IsChecked = true; break;
            case "dark": ThemeDarkRb.IsChecked = true; break;
            case "acrylic": ThemeAcrylicRb.IsChecked = true; break;
            case "image": ThemeImageRb.IsChecked = true; break;
            default: ThemeSystemRb.IsChecked = true; break;
        }
        _syncing = false;
        UpdateBgImageRowVisibility();
    }

    private void OnThemeChanged(object? sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var theme = sender == ThemeLightRb ? "light"
            : sender == ThemeDarkRb ? "dark"
            : sender == ThemeAcrylicRb ? "acrylic"
            : sender == ThemeImageRb ? "image"
            : "system";
        UpdateBgImageRowVisibility();
        App.MainWindow?.ApplyThemeFromSettings(theme);
    }

    private void UpdateBgImageRowVisibility()
    {
        var on = ThemeImageRb.IsChecked == true;
        BgImageRow.IsVisible = on;
        BgOpacityRow.IsVisible = on;
        BgImageHint.IsVisible = on;
    }

    private void OnBackdropOpacityChanged(object? sender, RangeBaseValueChangedEventArgs e)
        => App.MainWindow?.UpdateBackdropOpacity();

    private async void OnBrowseBgImage(object? sender, RoutedEventArgs e)
    {
        var file = await Ui.PickFileAsync("选择背景图片", "图片",
            new[] { "*.jpg", "*.jpeg", "*.png", "*.webp", "*.bmp" });
        if (file is null) return;
        Vm.BackgroundImage = file;
        App.MainWindow?.ApplyThemeFromSettings("image");
        UpdateBgImageRowVisibility();
    }

    private async void OnOpenVideo(object? sender, RoutedEventArgs e) => await App.MainWindow!.OpenVideoAsync();

    private async void OnChooseTemp(object? sender, RoutedEventArgs e) => await App.MainWindow!.ChooseTempFolderAsync();

    private async void OnChooseOutput(object? sender, RoutedEventArgs e) => await App.MainWindow!.ChooseOutputFolderAsync();

    private async void OnStartRemoteControl(object? sender, RoutedEventArgs e) => await App.MainWindow!.StartRemoteControlAsync();

    private void OnOpenRemoteClient(object? sender, RoutedEventArgs e) => App.MainWindow?.NavigateToRemoteClient();

    private async void OnChangeRemoteKey(object? sender, RoutedEventArgs e) => await App.MainWindow!.ChangeRemoteKeyAsync();

    private async void OnCheckEnv(object? sender, RoutedEventArgs e)
        => await App.MainWindow!.ShowInfoDialogAsync("环境检测", Vm.CheckEnvironment());

    private async void OnCheckGpu(object? sender, RoutedEventArgs e)
        => await App.MainWindow!.ShowInfoDialogAsync("显卡检测", Vm.CheckGpu());

    private async void OnCleanTemp(object? sender, RoutedEventArgs e) => await App.MainWindow!.CleanTempAsync();

    private void OnSaveDefaults(object? sender, RoutedEventArgs e)
    {
        Vm.SaveSettings();
        Vm.Logger.Info("设置已保存");
        App.MainWindow?.ShowNotice("已保存为默认设置", "模型、倍率与勾选步骤已写入 appsettings.json，下次启动自动恢复。",
            "打开配置文件目录", () => App.MainWindow?.OpenConfigFolder());
    }

    private async void OnHelp(object? sender, RoutedEventArgs e) => await App.MainWindow!.ShowHelpAsync();

    private void OnAbout(object? sender, RoutedEventArgs e) => App.MainWindow?.NavigateToAbout();

    private void OnReplayWelcome(object? sender, RoutedEventArgs e) => App.MainWindow?.ReplayWelcome();

    private void OnRestartTour(object? sender, RoutedEventArgs e) => App.MainWindow?.ReplayTour();

    private void OnExit(object? sender, RoutedEventArgs e) => App.Shutdown();
}

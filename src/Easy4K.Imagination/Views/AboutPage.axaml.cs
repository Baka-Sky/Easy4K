using Avalonia.Controls;
using Avalonia.Interactivity;
using Easy4K.Imagination.Compat;
using Easy4K.ViewModels;

namespace Easy4K.Imagination.Views;

/// <summary>关于页（Avalonia 迁移版）。</summary>
public partial class AboutPage : UserControl
{
    private MainViewModel Vm => App.Services;

    public string Version => Vm.Version;

    public AboutPage()
    {
        InitializeComponent();
        DataContext = this;

        var text = App.MainWindow?.AboutText ?? "";
        var marker = "========== 版权信息 ==========";
        var idx = text.IndexOf(marker, StringComparison.Ordinal);
        var body = idx >= 0 ? text[..idx].TrimEnd() : text;
        var firstBreak = body.IndexOf('\n');
        if (firstBreak >= 0) body = body[(firstBreak + 1)..].TrimStart();
        AboutTextBlock.Text = body.Replace("\n\n", "\n");

        RefreshCopyright();
        ApplyLogo();
        ActualThemeVariantChanged += (_, _) => ApplyLogo();

        SponsorQr1.Source = Ui.LoadAssetBitmap("SponsorQr1.png", 440);
        SponsorQr2.Source = Ui.LoadAssetBitmap("SponsorQr2.jpg", 440);
    }

    private void RefreshCopyright()
    {
        CopyrightTextBlock.Text =
            $"Copyright © 2025-{DateTime.Now.Year} Wells,Jiang. All rights reserved.\n" +
            "Easy4K 源代码依据 GPL-3.0 发布。\n" +
            "Easy4K 名称、图标及 SFDP 帧去重算法的版权归 Wells,Jiang 所有；Siamese NET AI 模型依据 CC BY-NC 4.0 开源；第三方组件依各自许可使用。\n" +
            "SDR→HDR 的 AI 重建模型基于 HDRTVNet++（MIT License，Copyright © 2023 Hoven Li）。";
    }

    private void ApplyLogo()
    {
        var bmp = Ui.LoadAssetBitmap(Ui.IsDark ? "AboutLogo_white.png" : "AboutLogo_black.png", 360);
        AboutLogo.Source = bmp;
        AboutLogo.IsVisible = bmp is not null;
    }

    private void OnBack(object? sender, RoutedEventArgs e) => App.MainWindow?.NavigateToSettings();
}

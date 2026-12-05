using System.IO;
using Easy4K.LuminolEngine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Easy4K;

/// <summary>关于页面：由设置页进入，展示品牌信息、项目说明、版权许可与赞助。</summary>
public sealed partial class AboutPage : Page
{
    /// <summary>标题右侧的版本号（取程序集版本，与标题栏一致）</summary>
    public string Version => App.Services.Version;

    /// <summary>当前 logo 对应的主题（避免重复解码同一张图）</summary>
    private bool _logoDark;

    /// <summary>logo 解码请求序号：主题刚解析出来时会连续发两次请求（先 Default 再真实主题），
    /// 两张图解码完成顺序不定，不加序号会被旧结果覆盖 → 黑白图片偶发反色。</summary>
    private int _logoRequest;

    private long _lastLogoClick;
    private int _logoClickCount;
    private bool _modeDialogOpen;

    private async void OnLogoClick(object sender, RoutedEventArgs e)
    {
        if (_modeDialogOpen) return;
        var now = Environment.TickCount64;
        if (now - _lastLogoClick > 1000) _logoClickCount = 0;
        _lastLogoClick = now;
        if (++_logoClickCount < 5) return;
        _logoClickCount = 0;
        _modeDialogOpen = true;
        try
        {
            if (App.IsDeveloperBuild)
            {
                await App.MainWindow.ShowInfoDialogAsync("你已处于完全开发模式",
                    "当前运行的是开发版本：DLSS 超分/补帧已显示，显卡厂商功能限制已解除，"
                    + "左下角调试信息与右上角控件名称也会始终显示，无需再开启测试模式。");
                return;
            }
            if (App.IsDeveloperOrTestMode)
            {
                await App.MainWindow.ShowInfoDialogAsync("测试模式已开启",
                    "DLSS 超分/补帧、显卡厂商功能限制解除、左下角调试日志与右上角控件名称均已开启，"
                    + "下次启动时仍会保留。");
                return;
            }
            if (!await App.MainWindow.ShowChoiceDialogAsync("你正在尝试开启测试模式",
                "开启测试模式后，当前发行版本将获得与开发版本相近的能力：\n\n"
                + "· 显示 DLSS 超分与 DLSS 补帧\n"
                + "· 解除按显卡厂商的功能限制\n"
                + "· 显示左下角调试日志与右上角控件名称\n\n"
                + "调试日志开启后将无法单独关闭；此设置会保留到下次启动。\n\n"
                + "确定要开启测试模式吗？",
                "开启测试模式", "取消")) return;

            if (!App.TryEnableTestMode())
            {
                await App.MainWindow.ShowInfoDialogAsync("未能启用测试模式",
                    "无法保存设置，请检查配置目录的写入权限后重试。");
                return;
            }
            App.MainWindow?.ShowNotice("测试模式已开启",
                "DLSS 超分/补帧与全部调试信息已解锁，显卡厂商限制已解除，设置已保存。");
        }
        finally
        {
            _modeDialogOpen = false;
        }
    }

    public AboutPage()
    {
        InitializeComponent();

        var text = App.MainWindow?.AboutText ?? "";
        var copyrightMarker = "========== 版权信息 ==========";
        var copyrightIndex = text.IndexOf(copyrightMarker, StringComparison.Ordinal);
        var body = copyrightIndex >= 0 ? text[..copyrightIndex].TrimEnd() : text;
        var firstBreak = body.IndexOf('\n');
        if (firstBreak >= 0) body = body[(firstBreak + 1)..].TrimStart();
        AboutTextBlock.Text = body.Replace("\n\n", "\n");
        RefreshCopyright();

        // 右上角 logo：浅色用黑版、深色用白版。构造期先发起解码，主题解析出来后再确认一次
        ApplyLogo();
        ApplyLinkColors();
        ActualThemeChanged += (_, _) => { ApplyLogo(); ApplyLinkColors(); };
        Loaded += (_, _) => { ApplyLogo(); ApplyLinkColors(); };

        // 版权文字是代码拼出来的，页面静态文案由窗口统一本地化，这里只负责自己这部分
        Loc.LanguageChanged += OnLanguageChanged;
        Unloaded += (_, _) => Loc.LanguageChanged -= OnLanguageChanged;

        // 赞助二维码（固定图片，进页面就解码好）
        _ = LoadSponsorQrAsync();
    }

    /// <summary>两个链接按钮的配色显式跟随主题（WinUI 默认强调色在深浅色下几乎不变，看起来像"没换颜色"）。
    /// 直接写本地 Foreground：主题切换时重新赋值，保证亮色下深蓝、暗色下亮蓝。</summary>
    private void ApplyLinkColors()
    {
        var dark = CurrentThemeIsDark();
        var color = dark
            ? Windows.UI.Color.FromArgb(0xFF, 0x6C, 0xB8, 0xF6)
            : Windows.UI.Color.FromArgb(0xFF, 0x0F, 0x6C, 0xBD);
        var brush = new Microsoft.UI.Xaml.Media.SolidColorBrush(color);
        ProjectLink.Foreground = brush;
        ModelLink.Foreground = brush;
    }

    private void OnLanguageChanged() =>
        DispatcherQueue.TryEnqueue(RefreshCopyright);

    /// <summary>版权段落按当前语言重写（年份随当前时间变化，所以每次重新拼）。</summary>
    private void RefreshCopyright()
    {
        CopyrightTextBlock.Text =
            $"Copyright © 2025-{DateTime.Now.Year} Wells,Jiang. All rights reserved.\n" +
            Loc.Tr("Easy4K 源代码依据 GPL-3.0 发布。") + "\n" +
            Loc.Tr("Easy4K 名称、图标及 SFDP 帧去重算法的版权归 Wells,Jiang 所有；Siamese NET AI 模型依据 CC BY-NC 4.0 开源；第三方组件依各自许可使用。") + "\n" +
            Loc.Tr("SDR→HDR 的 AI 重建模型基于 HDRTVNet++（MIT License，Copyright © 2023 Hoven Li）。");
    }

    private async Task LoadSponsorQrAsync()
    {
        SponsorQr1.Source = await LoadImageAsync("SponsorQr1.png", 440);
        SponsorQr2.Source = await LoadImageAsync("SponsorQr2.jpg", 440);
    }

    /// <summary>从 Assets 读图并按显示尺寸解码（4K / 大图直接缩，避免整张解码）。</summary>
    private static async Task<BitmapImage?> LoadImageAsync(string file, int decodeWidth)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", file);
            if (!File.Exists(path)) return null;

            var bmp = new BitmapImage
            {
                DecodePixelWidth = decodeWidth,
                DecodePixelType = DecodePixelType.Logical
            };
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            await bmp.SetSourceAsync(fs.AsRandomAccessStream());
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void OnBack(object sender, RoutedEventArgs e) => App.MainWindow?.NavigateToSettings();

    /// <summary>按当前主题换 logo（黑版/白版）。解码与 <see cref="AdvancedPage"/> 的卡片插图同一套路：
    /// 指定 DecodePixelWidth 让 4K 原图直接缩到显示尺寸，避免首次进入时内存暴涨、图片迟到。</summary>
    private async void ApplyLogo()
    {
        var dark = CurrentThemeIsDark();
        if (dark == _logoDark && AboutLogo.Source is not null) return;
        _logoDark = dark;

        var seq = ++_logoRequest;
        var path = Path.Combine(AppContext.BaseDirectory, "Assets",
            dark ? "AboutLogo_white.png" : "AboutLogo_black.png");

        try
        {
            if (!File.Exists(path))
            {
                AboutLogo.Visibility = Visibility.Collapsed;
                return;
            }

            var bmp = new BitmapImage
            {
                DecodePixelWidth = 360,   // 显示 180 逻辑像素，留 2 倍余量
                DecodePixelType = DecodePixelType.Logical
            };
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                await bmp.SetSourceAsync(fs.AsRandomAccessStream());

            // 期间可能又因为主题解析发起了新请求，过期结果直接丢弃，否则黑白会反
            if (seq != _logoRequest) return;

            AboutLogo.Source = bmp;
            AboutLogo.Visibility = Visibility.Visible;
        }
        catch
        {
            if (seq == _logoRequest) AboutLogo.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>当前是否深色主题（深色用白版 logo，浅色用黑版）。
    /// 首次进入时页面的 ActualTheme 可能还是 Default，逐级回退到窗口根元素、系统主题。</summary>
    private bool CurrentThemeIsDark()
    {
        var theme = ActualTheme;
        if (theme == ElementTheme.Default && App.MainWindow?.Content is FrameworkElement root)
            theme = root.ActualTheme;
        if (theme == ElementTheme.Default)
            theme = Application.Current.RequestedTheme == ApplicationTheme.Dark
                ? ElementTheme.Dark : ElementTheme.Light;
        return theme == ElementTheme.Dark;
    }
}

using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using FluentAvalonia.UI.Controls;

namespace Easy4K.Imagination.Compat;

/// <summary>UI 小工具：对话框 / 文件选择器 / 素材加载。替代 WinUI 的 ContentDialog + Storage.Pickers。</summary>
public static class Ui
{
    private static Window? Owner => App.MainWindow;

    public static async Task<FAContentDialogResult> AlertAsync(string title, string message, string close = "关闭")
    {
        var dlg = new FAContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                MaxHeight = 460,
                Content = new TextBlock { Text = message, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap, FontSize = 13 },
            },
            CloseButtonText = close,
            DefaultButton = FAContentDialogButton.Close,
        };
        return await ShowAsync(dlg);
    }

    public static async Task<bool> ConfirmAsync(
        string title, string message,
        string primary = "确定", string close = "取消", bool defaultPrimary = true)
    {
        var dlg = new FAContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                MaxHeight = 460,
                Content = new TextBlock { Text = message, TextWrapping = global::Avalonia.Media.TextWrapping.Wrap, FontSize = 13 },
            },
            PrimaryButtonText = primary,
            CloseButtonText = close,
            DefaultButton = defaultPrimary ? FAContentDialogButton.Primary : FAContentDialogButton.Close,
        };
        return await ShowAsync(dlg) == FAContentDialogResult.Primary;
    }

    public static async Task<FAContentDialogResult> ShowAsync(FAContentDialog dlg)
    {
        var owner = Owner;
        if (owner is null) return FAContentDialogResult.None;
        try
        {
            return await dlg.ShowAsync(owner);
        }
        catch
        {
            return FAContentDialogResult.None;
        }
    }

    public static async Task<string?> PickFileAsync(string title, string description, string[] patterns)
    {
        var owner = Owner;
        if (owner is null) return null;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType(description) { Patterns = patterns } },
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public static async Task<string?> PickFolderAsync(string title)
    {
        var owner = Owner;
        if (owner is null) return null;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    /// <summary>从程序集内嵌的 avares 资源读取图片（可选按显示宽度解码缩图）。</summary>
    public static Bitmap? LoadAssetBitmap(string fileName, int decodeWidth = 0)
    {
        try
        {
            var uri = new Uri($"avares://Easy4K.Imagination/Assets/{fileName}");
            using var stream = AssetLoader.Open(uri);
            return decodeWidth > 0 ? Bitmap.DecodeToWidth(stream, decodeWidth) : new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按当前主题取黑/白版插图。</summary>
    public static string ThemeArtName(string baseName) => IsDark ? $"{baseName}_white.png" : $"{baseName}_black.png";

    public static bool IsDark => App.Current?.RequestedThemeVariant == global::Avalonia.Styling.ThemeVariant.Dark;
}

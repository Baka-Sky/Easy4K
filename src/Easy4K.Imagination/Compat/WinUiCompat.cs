// WinUI → Avalonia 兼容垫片（仅迁移测试项目使用）。
// 业务层（LuminolEngine / Models / ViewModels）原样复用，这里只补上它引用的少量 WinUI 类型：
//   Microsoft.UI.Xaml.Visibility
//   Microsoft.UI.Xaml.Media.SolidColorBrush
//   Microsoft.UI.Dispatching.DispatcherQueue / DispatcherQueuePriority
// Avalonia 的 SolidColorBrush 是密封类，不能继承；这里只保存 Windows.UI.Color，
// XAML 侧用 WinUiBrushConverter 转成 Avalonia 画刷（涉及 GpuStatusBrush / VramWarningBrush 等少量属性）。

namespace Microsoft.UI.Xaml
{
    /// <summary>WinUI 可见性枚举（Avalonia 用 bool IsVisible，XAML 侧用 VisibilityToBoolConverter 转换）。</summary>
    public enum Visibility
    {
        Visible = 0,
        Collapsed = 1,
    }
}

namespace Microsoft.UI.Xaml.Media
{
    /// <summary>WinUI 画刷垫片：只承载颜色，绑定到 Foreground/Background 时由 WinUiBrushConverter 转换。</summary>
    public sealed class SolidColorBrush
    {
        public SolidColorBrush(global::Windows.UI.Color color) => Color = color;

        public global::Windows.UI.Color Color { get; }
    }
}

namespace Microsoft.UI.Dispatching
{
    /// <summary>WinUI DispatcherQueue 垫片：转发到 Avalonia 的 UI 线程调度器。</summary>
    public sealed class DispatcherQueue
    {
        private static readonly DispatcherQueue Instance = new();

        public static DispatcherQueue GetForCurrentThread() => Instance;

        /// <summary>当前是否在 UI 线程（RemoteSession 用来判断是否需要调度）。</summary>
        public bool HasThreadAccess => global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess();

        public bool TryEnqueue(Action callback)
        {
            if (global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                callback();
                return true;
            }

            global::Avalonia.Threading.Dispatcher.UIThread.Post(callback);
            return true;
        }

        public bool TryEnqueue(DispatcherQueuePriority priority, Action callback) => TryEnqueue(callback);
    }

    public enum DispatcherQueuePriority
    {
        Low = -10,
        Normal = 0,
        High = 10,
    }
}

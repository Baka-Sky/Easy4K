namespace Easy4K;

/// <summary>
/// 兼容别名：主程序的业务代码（LuminolEngine / MainViewModel）直接引用 <c>App.MainWindow</c>。
/// 迁移版的 App 在 <c>Easy4K.Imagination</c> 命名空间下，这里补一个同名静态入口，业务代码零改动。
/// </summary>
public static class App
{
    internal static bool IsDeveloperOrTestMode { get; set; }

    public static Easy4K.Imagination.Views.MainWindow MainWindow => Easy4K.Imagination.App.MainWindow;
}

using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Easy4K.Models;

/// <summary>
/// 日志记录（迁移版替换件）。主程序版本用 WinUI 的 Brush/SolidColorBrush，
/// Avalonia 版直接返回 Avalonia 的 IBrush，省掉一层转换器；其余字段与行为保持一致。
/// </summary>
public sealed class LogEntry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public LogLevel Level { get; init; } = LogLevel.Info;
    public string Message { get; init; } = "";

    public string LevelText => Level switch
    {
        LogLevel.Info => "INFO",
        LogLevel.Success => "SUCCESS",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERROR",
        LogLevel.Command => "CMD",
        _ => Level.ToString().ToUpperInvariant()
    };

    public string LogText => $"[{Timestamp:HH:mm:ss}] [{LevelText}] {Message}";

    public IBrush LevelBrush => Level switch
    {
        LogLevel.Success => new ImmutableSolidColorBrush(Color.FromArgb(255, 80, 200, 100)),
        LogLevel.Warning => new ImmutableSolidColorBrush(Color.FromArgb(255, 230, 180, 40)),
        LogLevel.Error => new ImmutableSolidColorBrush(Color.FromArgb(255, 230, 80, 80)),
        LogLevel.Command => new ImmutableSolidColorBrush(Color.FromArgb(255, 120, 180, 255)),
        _ => new ImmutableSolidColorBrush(Color.FromArgb(255, 180, 180, 180))
    };

    public override string ToString() => $"[{Timestamp:yyyy-MM-dd HH:mm:ss}] [{LevelText}] {Message}";
}

namespace Easy4K.LuminolEngine;

/// <summary>
/// 多语言服务垫片。主程序的 LocalizationService 依赖 WinUI 可视树遍历（LocalizeTree / ApplyFonts），
/// 迁移版固定简体中文，不参与界面本地化，因此只保留业务层调用到的最小 API：
/// Loc.Set / Loc.Current / Loc.CurrentName / Loc.Tr。
/// </summary>
public static class Loc
{
    public static readonly (string Code, string Name)[] Languages =
    {
        ("zh-CN", "简体中文"),
    };

    public static event Action? LanguageChanged;

    public static string Current { get; private set; } = "zh-CN";

    public static string CurrentName =>
        Languages.FirstOrDefault(l => l.Code == Current).Name ?? "简体中文";

    public static void Set(string? code, bool notify = true)
    {
        Current = string.IsNullOrWhiteSpace(code) ? "zh-CN" : code;
        if (notify) LanguageChanged?.Invoke();
    }

    /// <summary>迁移版没有翻译表：中文原文即最终文案。</summary>
    public static string Tr(string source) => source;

    public const string NoLocalizeTag = "NoLocalize";
}

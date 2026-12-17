using System.IO;

namespace Easy4K.LuminolEngine.CommandBuilders;

/// <summary>NVEncC64 SDR→HDR 命令构建。
/// --vpp-ngx-truehdr 需要 NVEncC ≥ 9.32 (BUG-05) 且 NVIDIA RTX 20/30/40/50 系列 + 驱动 ≥ 570。
/// 饱和度/对比度默认 200/200（规格书）。</summary>
public static class NvEncCommandBuilder
{
    /// <summary>SDR → HDR10 转换。saturation/contrast 按 NVEncC TrueHDR 支持范围钳制到 0-200。
    /// copySubtitles=true 时加 --sub-copy，把合并阶段带进来的内嵌字幕原样带到 HDR 产物里
    /// （NVEncC 默认只带视频和音轨，不显式声明会丢字幕）。</summary>
    public static string Build(string inputVideo, string outputVideo, int saturation, int contrast,
        bool copySubtitles = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputVideo)!);

        var args =
            $"-i \"{inputVideo}\" " +
            $"--vpp-ngx-truehdr saturation={ClampParam(saturation)},contrast={ClampParam(contrast)} " +
            $"-c hevc --preset quality --profile main10 " +
            $"--lookahead 32 --aq-temporal " +
            $"--colormatrix bt2020nc --colorprim bt2020 --transfer smpte2084 " +
            $"--audio-copy " +
            (copySubtitles ? "--sub-copy " : "") +
            $"-o \"{outputVideo}\"";
        return args;
    }

    /// <summary>NVEncC --vpp-ngx-truehdr 的 saturation 与 contrast 均为 0~200。</summary>
    public static int ClampParam(int v) => Math.Clamp(v, 0, 200);

    /// <summary>
    /// DLSS 增强（视频级）：NVIDIA NGX VSR 整段超分 + NVOF FRUC 整段补帧。
    /// 两者可单独或同时使用：
    ///   · outWidth/outHeight &gt; 0 → --output-res + --vpp-resize algo=ngx-vsr（DLSS 超分）
    ///   · frucFps &gt; 0           → --vpp-fruc fps=（DLSS 补帧，光流插帧）
    /// vsrQuality 对应界面 DLSS 3/4/5（1~4 档，越大越锐越慢）。
    /// 这一步在帧流水线合并之后执行，因此不占用帧目录，也不受拆帧/合并分辨率影响。
    /// </summary>
    public static string BuildDlss(string inputVideo, string outputVideo,
        int outWidth, int outHeight, double frucFps, bool copySubtitles = false, int vsrQuality = 4)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputVideo)!);

        var sb = new System.Text.StringBuilder();
        sb.Append($"-i \"{inputVideo}\" ");

        if (outWidth > 0 && outHeight > 0)
        {
            sb.Append($"--output-res {outWidth}x{outHeight} ");
            sb.Append($"--vpp-resize algo=ngx-vsr,vsr-quality={Math.Clamp(vsrQuality, 1, 4)} ");
        }
        if (frucFps > 0)
            sb.Append($"--vpp-fruc fps={frucFps.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} ");

        sb.Append("-c hevc --preset quality --profile main10 ");
        sb.Append("--lookahead 32 --aq-temporal ");
        sb.Append("--audio-copy ");
        if (copySubtitles) sb.Append("--sub-copy ");
        sb.Append($"-o \"{outputVideo}\"");
        return sb.ToString();
    }
}

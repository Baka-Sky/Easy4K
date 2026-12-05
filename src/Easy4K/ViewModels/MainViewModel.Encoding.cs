using Microsoft.UI.Xaml;

namespace Easy4K.ViewModels;

public partial class MainViewModel
{
    public Visibility EncodingOverridesVis => App.IsDeveloperOrTestMode ? Visibility.Visible : Visibility.Collapsed;

    private string EffectiveHardwareEncoder => App.IsDeveloperOrTestMode ? _app.PreferredHardwareEncoder : "";

    /// <summary>0=NVENC / 1=AMF / 2=QSV。未手动指定时跟随显卡厂商，界面上显示对应项。</summary>
    public int HardwareEncoderIndex
    {
        get => _app.PreferredHardwareEncoder switch
        {
            "hevc_nvenc" => 0,
            "hevc_amf" => 1,
            "hevc_qsv" => 2,
            _ => Gpu.IsNvidia ? 0 : Gpu.IsAmd ? 1 : Gpu.IsIntel ? 2 : 0
        };
        set
        {
            if (!App.IsDeveloperOrTestMode || value is < 0 or > 2) return;
            var encoder = value switch { 0 => "hevc_nvenc", 1 => "hevc_amf", _ => "hevc_qsv" };
            if (encoder == _app.PreferredHardwareEncoder) return;
            _app.PreferredHardwareEncoder = encoder;
            _settings.Save(_app, _pathConfig);
            OnPropertyChanged(nameof(HardwareEncoderIndex));
        }
    }

    public string HdrRouteText
    {
        get
        {
            var active = HdrAiPath
                ? "AI HDR（HDRTVNet++）：亮度强度生效，NVEncC 参数不参与。"
                : "NVEncC TrueHDR：饱和度和对比度生效，AI 强度不参与。";
            return App.IsDeveloperOrTestMode
                ? $"开发/测试模式：两组参数同时显示，本次实际使用 {active}"
                : $"本次只使用 {active}";
        }
    }

    public Visibility SfHdrNvVis => SfIsVideoHdr && App.IsDeveloperOrTestMode ? Visibility.Visible : Visibility.Collapsed;

    public void RefreshEncodingMode()
    {
        OnPropertyChanged(nameof(EncodingOverridesVis));
        OnPropertyChanged(nameof(HardwareEncoderIndex));
        OnPropertyChanged(nameof(GpuAccelerationLabel));
        OnPropertyChanged(nameof(HdrNvEncVis));
        OnPropertyChanged(nameof(HdrAiStrengthVis));
        OnPropertyChanged(nameof(SfHdrNvVis));
        OnPropertyChanged(nameof(SfHdrAiVis));
        OnPropertyChanged(nameof(HdrRouteText));
    }
}

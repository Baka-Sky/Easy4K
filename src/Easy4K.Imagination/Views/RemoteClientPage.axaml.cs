using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Easy4K.LuminolEngine;
using Easy4K.LuminolEngine.RemoteControl;

namespace Easy4K.Imagination.Views;

/// <summary>「遥控另一台 Easy4K」入口页（Avalonia 迁移版）：只负责连接。</summary>
public partial class RemoteClientPage : UserControl
{
    public static RemoteClientPage? Instance { get; private set; }

    public RemoteClientPage()
    {
        Instance = this;
        InitializeComponent();
        HostBox.Text = LoadSavedHost();
    }

    private async void OnConnect(object? sender, RoutedEventArgs e)
    {
        var (host, port) = NormalizeHost(HostBox.Text);
        if (port == RemoteControlServer.Port &&
            int.TryParse(PortBox.Text?.Trim(), out var boxPort) && boxPort is > 0 and < 65536)
            port = boxPort;

        if (host.Length == 0)
        {
            ShowError("请填写对方电脑的 IP 或域名（IPv6 写成 [地址]:端口，例如 [240e::1]:11451）");
            return;
        }

        ConnectError.IsOpen = false;
        ConnectButton.IsEnabled = false;
        ConnectBusy.IsVisible = true;
        ConnectStep.Text = "准备连接 …";

        RemoteSession? session = null;
        try
        {
            var vm = App.Services;
            if (App.MainWindow is null) { ShowError("主窗口不可用"); return; }

            if (RemoteSession.Current is not null) await RemoteSession.Current.DisconnectAsync();

            session = new RemoteSession(vm, Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            session.Step += s => Dispatcher.UIThread.Post(() => ConnectStep.Text = s);
            await session.ConnectAsync(host, port, App.MainWindow.PromptRemoteKeyInputAsync);

            SaveHost(host, port);
            App.MainWindow.ShowRemoteConnectedBanner(session.Address);
            App.MainWindow.NavigateToHome();
        }
        catch (Exception ex)
        {
            if (session is not null) await session.DisconnectAsync();
            ShowError(ex.Message);
        }
        finally
        {
            ConnectButton.IsEnabled = true;
            ConnectBusy.IsVisible = false;
        }
    }

    private void ShowError(string msg)
    {
        ConnectError.Message = msg;
        ConnectError.IsOpen = true;
    }

    public static (string host, int port) NormalizeHost(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return ("", RemoteControlServer.Port);
        s = s.Replace("http://", "").Replace("https://", "");
        var slash = s.IndexOfAny(new[] { '/', '\\' });
        if (slash >= 0) s = s[..slash];
        s = s.Trim();

        var port = RemoteControlServer.Port;

        if (s.StartsWith('['))
        {
            var close = s.IndexOf(']');
            if (close > 1)
            {
                var tail = s[(close + 1)..];
                if (tail.StartsWith(':') &&
                    int.TryParse(tail[1..].Trim(), out var p6) && p6 is > 0 and < 65536)
                    port = p6;
                return (s[1..close].Trim(), port);
            }
        }

        if (s.Count(c => c == ':') >= 2) return (s, port);

        var colon = s.LastIndexOf(':');
        if (colon > 0 && int.TryParse(s[(colon + 1)..].Trim(), out var p) && p is > 0 and < 65536)
        {
            port = p;
            s = s[..colon];
        }
        return (s.Trim(), port);
    }

    private static string PrefFile => Path.Combine(AppPaths.WritableRoot, "remote_client.json");

    private static string LoadSavedHost()
    {
        try
        {
            if (File.Exists(PrefFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(PrefFile));
                if (doc.RootElement.TryGetProperty("host", out var h))
                {
                    var host = h.GetString() ?? "";
                    if (host.Length == 0) return "";
                    var port = doc.RootElement.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv)
                        ? pv
                        : RemoteControlServer.Port;
                    if (port == RemoteControlServer.Port) return host;
                    return host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
                }
            }
        }
        catch { }
        return "";
    }

    private static void SaveHost(string host, int port)
    {
        try { File.WriteAllText(PrefFile, $"{{\"host\":\"{host}\",\"port\":{port}}}"); } catch { }
    }
}

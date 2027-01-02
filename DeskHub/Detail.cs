using AwAUI.Controls;
using AwAUI.UI;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    Div ActionRow(string name, string label, Action action) => Entry(name, Click("center button light", action, T(label)));
    Div Panel(string title, params Node[] nodes) => Box("col pad card grow gap", [T(title, "h2"), .. nodes]);
    readonly ScrollController settingsScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    string? relayDraftUrl;
    string? relayDraftToken;
    Div StartupSetting()
    {
        try
        {
            var enabled = DesktopStartup.Enabled;
            return Box("row startupRow ruled",
                Box("col tasktext grow", T("开机自启动", "bold"), T("登录 Windows 后自动在系统托盘运行，不弹出主窗口。", "small dim")),
                Box("row startupControl wanRight", T(enabled ? "已启用" : "已关闭", "small dim"),
                    new AwAUI.Controls.ToggleSwitch
                    {
                        IsChecked = enabled,
                        IsCheckedChanged = value =>
                        {
                            try
                            {
                                DesktopStartup.Set(value);
                                ShowToast(value ? "已开启开机自启动" : "已关闭开机自启动", ToastLevel.Info);
                            }
                            catch (Exception e)
                            {
                                ShowToast("开机自启设置失败：" + e.Message, ToastLevel.Error);
                            }
                        }
                    }));
        }
        catch (Exception) { return Entry("开机自启动", T("无法读取启动项", "error")); }
    }
    Div ThemePicker()
    {
        Div Option(string id, string label) => Click("center grow deviceTab" + (voice.Theme == id ? " selected" : ""),
            () => Change(() => voice.SetTheme(id)), T(label));
        return Box("row sectionTabs themeTabs", Option("light", "浅色云蓝"), Option("dark", "深色夜蓝"), Option("system", "跟随系统"));
    }
    Div SettingsView()
    {
        settingsScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        settingsScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 135)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);

        var body = Box("col settingsBody",
            Entry("外观主题", ThemePicker()),
            StartupSetting(),
            Entry("设备电量提醒", SwitchField(voice.BatteryAlert, voice.SetBatteryAlert)),
            Entry("自动恢复监听", SwitchField(voice.WantsListening, enabled => { if (enabled != voice.WantsListening) { model.Cancel(); voice.Toggle(); } })),
            Entry("运行模式", T("声音桥接 · " + voice.Status)),
            Box("row startupRow ruled",
                Box("col tasktext grow",
                    T("设备与云端互联", "bold"),
                    T("手机配对、远程控制权限与 CloudHub 节点配置已统一收拢至「设备管理」。", "small dim")),
                Click("center button light", () => GoDeviceCategory(2), T("前往云端互联"), Art("ChevronRight", 16, ThemeBlue))),
            Box("row startupRow",
                Box("col tasktext grow",
                    T("结束托盘进程", "bold"),
                    T("点击窗口关闭按钮仅隐藏到右下角系统托盘后台运行，保持设备与云端在线；完全退出请点击右侧按钮。", "small dim")),
                Click("center button light", quit, T("退出 DeskHub"))),
            T("网络或虚拟声卡恢复后自动监听。手动停止后需再次开启。", "note dim"));

        var scroller = new ScrollViewer
        {
            Key = "settings-scroll",
            VerticalScroll = true,
            HorizontalScroll = false,
            ScrollController = settingsScroll,
            Style = "flex:1;min-height:0;width:100%",
            Content = body
        };

        return Box("col pad card grow gap",
            T("DeskHub  " + AppVersion, "h2"),
            scroller);
    }
    Div Detail() => page switch
    {
        1 or 4 => SessionView(),
        8 => AssistantPage(),
        3 => ScreenSettings(),
        5 => MonitorView(),
        _ => SettingsView()
    };
}

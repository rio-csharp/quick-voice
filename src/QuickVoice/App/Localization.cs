using System.Globalization;

namespace QuickVoice;

internal enum UiLanguage
{
    En,
    Zh
}

/// <summary>
/// Centralized UI localization dictionary supporting English and Simplified Chinese.
/// Code, comments, and logs stay strictly English; only user-facing strings live here.
/// </summary>
internal sealed class UiStrings
{
    public const string SettingAuto = "auto";
    public const string SettingZh = "zh";
    public const string SettingEn = "en";

    private readonly UiLanguage _lang;

    public UiStrings(string setting)
    {
        _lang = Resolve(setting);
    }

    public UiLanguage Language => _lang;
    private bool IsZh => _lang == UiLanguage.Zh;

    public static UiLanguage Resolve(string? setting)
    {
        if (string.Equals(setting, SettingZh, StringComparison.OrdinalIgnoreCase)) return UiLanguage.Zh;
        if (string.Equals(setting, SettingEn, StringComparison.OrdinalIgnoreCase)) return UiLanguage.En;
        return CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? UiLanguage.Zh
            : UiLanguage.En;
    }

    public string TrayTooltip => "QuickVoice";
    public string AlreadyRunning => IsZh ? "QuickVoice 已在运行" : "QuickVoice is already running";
    public string StartupFailedTitle => IsZh ? "启动失败" : "Startup Failed";
    public string OpenFailedPrefix => IsZh ? "打开失败: " : "Failed to open: ";
    public string Header(string hotkey) => IsZh ? $"长按 {hotkey}" : $"Hold {hotkey}";

    public string SwitchedToModel(string name) => IsZh ? $"已切到 {name}" : name;

    public string AutoStart => IsZh ? "开机自启" : "Auto-start";
    public string AutoStartEnabled => IsZh ? "已开启自启" : "Auto-start on";
    public string AutoStartDisabled => IsZh ? "已关闭自启" : "Auto-start off";
    public string AutoStartFailed => IsZh ? "自启设置失败" : "Auto-start failed";

    public string RestartMic => IsZh ? "重连麦克风" : "Reconnect Mic";
    public string MicReconnected => IsZh ? "麦克风已重连" : "Mic reconnected";
    public string MicReconnectFailed => IsZh ? "麦克风重连失败" : "Mic reconnect failed";

    public string LanguageMenu => IsZh ? "语言" : "Language";
    public string LanguageAuto => IsZh ? "自动" : "Auto";
    public string LanguageZh => "中文";
    public string LanguageEn => "English";
    public string LanguageSwitched => IsZh ? "已切换中文" : "English";

    public string OpenReplace => IsZh ? "替换词表" : "Replacements";
    public string OpenConfig => IsZh ? "配置" : "Config";
    public string OpenLog => IsZh ? "日志" : "Log";
    public string Exit => IsZh ? "退出" : "Exit";

    public string MissingApiKey => IsZh ? "请先填写 api_key" : "Missing api_key";
    public string Recording => IsZh ? "录音中..." : "Recording...";
    public string Processing => IsZh ? "识别中..." : "Recognizing...";
    public string NoSpeech => IsZh ? "未检测到语音" : "No speech";
}

using System.Globalization;
using System.Windows;
using Dryline.Core.Models;

namespace Dryline.App;

/// <summary>
/// Manages Dryline's dynamic Simplified Chinese / English / Follow-System localization tokens
/// across SettingsWindow ({DynamicResource Str...}) and code-behind context menus / tray tooltips.
/// </summary>
public static class LocalizationManager
{
    private static readonly IReadOnlyDictionary<string, string> ZhStrings = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["StrSettingsWindowTitle"] = "Dryline 偏好设置",
        ["StrManageStartup"] = "在 Windows 中管理开机启动 ↗",
        ["StrStoreUpdates"] = "Microsoft Store 更新 ↗",
        ["StrGitHubReleases"] = "GitHub 发布页 ↗",
        ["StrCheckUpdate"] = "检查更新",
        ["StrCheckingUpdate"] = "正在检查…",
        ["StrOpenUpdate"] = "获取新版本 ↗",
        ["StrUpToDate"] = "已是最新版本",
        ["StrUpdateFailed"] = "未能检查，重试",
        ["StrLinkFailed"] = "未能打开，重试",
        ["StrSettingsWriteFailed"] = "设置未保存，原有设置仍然有效。请检查文件是否被占用或磁盘空间是否充足。",
        ["StrSectionAppearance"] = "外观与唤出",
        ["StrLabelTheme"] = "界面主题",
        ["StrThemeSystem"] = "跟随系统",
        ["StrThemeLight"] = "浅色",
        ["StrThemeDark"] = "深色",
        ["StrLabelLanguage"] = "界面语言",
        ["StrLanguageSystem"] = "跟随系统",
        ["StrLanguageChinese"] = "中文",
        ["StrLanguageEnglish"] = "English",
        ["StrLabelTriggerMode"] = "顶边触发",
        ["StrTriggerShortDwell"] = "短驻留",
        ["StrTriggerEdgePush"] = "顶边轻推",
        ["StrLabelDwellDelay"] = "驻留时长",
        ["StrSectionHotKeys"] = "全局快捷键",
        ["StrActionResetDefault"] = "恢复默认",
        ["StrHotKeyCapture"] = "选区截图",
        ["StrHotKeyToggle"] = "展开 / 收起",
        ["StrHotKeySearch"] = "OCR 搜索",
        ["StrHotKeyPressKeys"] = "请按键…",
        ["StrHotKeyRecordingHint"] = "请按下新组合键，按 Backspace 清除，Esc 取消。",
        ["StrHotKeyUnset"] = "未设置",
        ["StrHotKeyUnavailable"] = "快捷键不可用",
        ["StrHotKeyDuplicate"] = "快捷键不能重复，请为每个操作设置不同按键。",
        ["StrHotKeyConflictNotice"] = "部分快捷键已被其他应用占用：{0}。",
        ["StrDwellFallback"] = "鼠标监听不可用，顶部短停仍可用",
        ["StrSectionBehavior"] = "悬挂与行为",
        ["StrLabelUnpinnedLimit"] = "未固定上限",
        ["StrCapacityUnlimited"] = "不限",
        ["StrBehaviorStartup"] = "开机自动启动",
        ["StrBehaviorAutoCopy"] = "选区截图后自动复制到剪贴板",
        ["StrWelcome"] = "把截图挂在屏幕上沿",
        ["StrWelcomeHint"] = "用 {0} 截图，移到屏幕顶边中央就能取回。",
        ["StrWelcomeNoKey"] = "截图快捷键不可用。可以直接截一张，稍后在偏好设置中改键。",
        ["StrCaptureNow"] = "截一张",
        ["StrDone"] = "完成",
        ["StrSources"] = "自动收录来源",
        ["StrBehaviorWatchFolder"] = "截图文件夹",
        ["StrChoose"] = "选择文件夹…",
        ["StrNoFolder"] = "未选择",
        ["StrWatchClipboard"] = "剪贴板中的图片",
        ["StrClipboardHint"] = "也会收录从浏览器、聊天等应用复制的图片。",
        ["StrLocalHistory"] = "图片保存在本机，重启后仍在。未固定的图片超出上限后会移到回收站。",
        ["StrInvalidFolder"] = "请选择可访问的文件夹，避开 Dryline 的图片存储目录和链接目录。",
        ["StrReveal"] = "新图片挂上时自动展开",
        ["StrPaused"] = "自动收录已暂停",
        ["StrPausedHint"] = "自动收录已暂停，可在托盘菜单恢复。",
        ["StrSourceUnavailable"] = "收录来源不可用",
        ["StrStorageFailed"] = "图片或更改未能保存。请检查磁盘空间和文件占用后重试。",
        ["StrAutoCopyFailed"] = "截图已挂上晾衣绳，但未能写入剪贴板。请单击卡片重试复制。",
        ["StrUndoBlocked"] = "未能撤销上次操作：请先腾出晾衣绳空位或检查文件占用后重试。",
        ["StrRecyclingDeferred"] = "部分图片还没进入回收站。Dryline 已暂存文件，下次启动会重试。",
        ["StrSectionData"] = "本地数据与卸载",
        ["StrClearHistory"] = "清空本地历史…",
        ["StrClearHistoryConfirm"] = "将永久删除 Dryline 本地保存的所有截图副本（包含已固定图片）、OCR 文字索引与备份，并关闭所有置顶贴图窗口。此操作不可撤销。\n\n不会删除系统回收站、你的原始截图文件夹或已另存为的图片。\n\n确定要清空本地历史吗？",
        ["StrClearHistoryDone"] = "已清空本地历史。",
        ["StrClearHistoryPartial"] = "已清空大部分本地历史，但有 {0} 个文件正被占用未能删除。关闭相关程序后可重试。",
        ["StrUninstallAction"] = "卸载 Dryline…",
        ["StrUninstallPackaged"] = "在 Windows 中卸载 ↗",
        ["StrUninstallConfirm"] = "将关闭开机自启、永久删除 Dryline 在本机保存的所有数据（%LOCALAPPDATA%\\Dryline 中的截图、OCR 索引、设置与日志），并退出程序。\n\n退出后会打开 Dryline.exe 所在文件夹，你只需删除该文件即可完成卸载。\n\n不会删除系统回收站、你的原始截图文件夹或已另存为的图片。\n\n确定要卸载 Dryline 吗？",
        ["StrSearchIndexing"] = "正在后台识别图片文字…",
        ["StrSearchNoOcrPack"] = "未安装可用的 Windows OCR 语言包",
        ["StrSearchNoMatches"] = "未找到匹配图片",
        ["StrPause"] = "暂停自动收录",
        ["StrResume"] = "恢复自动收录",
        ["StrActionCancel"] = "取消",
        ["StrActionSave"] = "保存",

        ["StrTrayTooltipFormat"] = "Dryline · {0} 截屏 · {1} 晾衣绳 · {2} 搜索",
        ["StrTrayHideLine"] = "收起晾衣绳",
        ["StrTrayShowLine"] = "展开晾衣绳",
        ["StrTrayCapture"] = "选区截图",
        ["StrTraySearch"] = "OCR 搜索",
        ["StrTraySettings"] = "偏好设置…",
        ["StrTrayUndo"] = "撤销上次操作",
        ["StrTrayExit"] = "退出 Dryline",

        ["StrCardCopyImage"] = "复制图片",
        ["StrCardDragFailed"] = "未能拖出这张图片，卡片已保留。",
        ["StrGestureClick"] = "单击",
        ["StrCardPreview"] = "预览大图",
        ["StrGestureDoubleClick"] = "双击",
        ["StrCardHold"] = "置顶贴图 (Hold)",
        ["StrGestureLongPress"] = "长按",
        ["StrCardPin"] = "固定到左侧 (Pin)",
        ["StrCardUnpin"] = "取消固定 (Unpin)",
        ["StrCardCopyPath"] = "复制文件路径",
        ["StrSaveImageAs"] = "另存为…",
        ["StrExportFailed"] = "图片未能另存。请选择 Dryline 存储目录以外的可写位置，保存为 PNG。",
        ["StrCardRevealExplorer"] = "在资源管理器中显示",
        ["StrCardMoveToTrash"] = "移到回收站",
        ["StrCardMoveToTrashBatchFormat"] = "移到回收站 ({0} 张)",
        ["StrGestureMiddleClick"] = "中键",
        ["StrCardUndo"] = "撤销上次操作",

        ["StrHoldCopyImage"] = "复制图片",
        ["StrHoldRehang"] = "挂回晾衣绳",
        ["StrHoldResetSize"] = "重置大小 (100%)",
        ["StrHoldResetOpacity"] = "恢复不透明 (100%)",
        ["StrHoldClose"] = "关闭贴图"
    };

    private static readonly IReadOnlyDictionary<string, string> EnStrings = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["StrSettingsWindowTitle"] = "Dryline Preferences",
        ["StrManageStartup"] = "Manage startup in Windows ↗",
        ["StrStoreUpdates"] = "Microsoft Store updates ↗",
        ["StrGitHubReleases"] = "GitHub releases ↗",
        ["StrCheckUpdate"] = "Check for updates",
        ["StrCheckingUpdate"] = "Checking…",
        ["StrOpenUpdate"] = "Get the update ↗",
        ["StrUpToDate"] = "Up to date",
        ["StrUpdateFailed"] = "Check failed, retry",
        ["StrLinkFailed"] = "Couldn’t open, retry",
        ["StrSettingsWriteFailed"] = "Changes were not saved. Check for a locked settings file or low disk space.",
        ["StrSectionAppearance"] = "Appearance & Reveal",
        ["StrLabelTheme"] = "Theme",
        ["StrThemeSystem"] = "System",
        ["StrThemeLight"] = "Light",
        ["StrThemeDark"] = "Dark",
        ["StrLabelLanguage"] = "Language",
        ["StrLanguageSystem"] = "System",
        ["StrLanguageChinese"] = "中文",
        ["StrLanguageEnglish"] = "English",
        ["StrLabelTriggerMode"] = "Top-Edge Trigger",
        ["StrTriggerShortDwell"] = "Short Dwell",
        ["StrTriggerEdgePush"] = "Edge Push",
        ["StrLabelDwellDelay"] = "Dwell Delay",
        ["StrSectionHotKeys"] = "Global Shortcuts",
        ["StrActionResetDefault"] = "Reset Defaults",
        ["StrHotKeyCapture"] = "Capture Region",
        ["StrHotKeyToggle"] = "Show / Hide Line",
        ["StrHotKeySearch"] = "OCR Search",
        ["StrHotKeyPressKeys"] = "Press keys…",
        ["StrHotKeyRecordingHint"] = "Press a new shortcut, Backspace to clear, or Esc to cancel.",
        ["StrHotKeyUnset"] = "Unset",
        ["StrHotKeyUnavailable"] = "Unavailable",
        ["StrHotKeyDuplicate"] = "Shortcuts must be distinct. Choose different keys for each action.",
        ["StrHotKeyConflictNotice"] = "Already used by another app: {0}.",
        ["StrDwellFallback"] = "Mouse input unavailable. Dwell at the top edge.",
        ["StrSectionBehavior"] = "Capacity & Behavior",
        ["StrLabelUnpinnedLimit"] = "Unpinned Limit",
        ["StrCapacityUnlimited"] = "Unlimited",
        ["StrBehaviorStartup"] = "Launch at startup",
        ["StrBehaviorAutoCopy"] = "Auto-copy captures to clipboard",
        ["StrWelcome"] = "Keep screenshots within reach",
        ["StrWelcomeHint"] = "Capture with {0}. Rest the pointer at the top center of your screen to bring the line back.",
        ["StrWelcomeNoKey"] = "The shortcut is unavailable. Take a screenshot here and change the shortcut in Preferences.",
        ["StrCaptureNow"] = "Take a screenshot",
        ["StrDone"] = "Done",
        ["StrSources"] = "Automatic intake",
        ["StrBehaviorWatchFolder"] = "Screenshot folder",
        ["StrChoose"] = "Choose folder…",
        ["StrNoFolder"] = "No folder selected",
        ["StrWatchClipboard"] = "Clipboard images",
        ["StrClipboardHint"] = "Includes images copied from browsers, chats and other apps.",
        ["StrLocalHistory"] = "Images stay on this PC across restarts. Older unpinned images go to the Recycle Bin when the line fills up.",
        ["StrInvalidFolder"] = "Choose an accessible folder outside Dryline’s image storage. Linked folders are not supported.",
        ["StrReveal"] = "Show the line when a new image arrives",
        ["StrPaused"] = "Automatic intake paused",
        ["StrPausedHint"] = "Automatic intake is paused. Resume it from the tray menu.",
        ["StrSourceUnavailable"] = "Source unavailable",
        ["StrStorageFailed"] = "Couldn’t save the image or changes. Check free space and locked files, then try again.",
        ["StrAutoCopyFailed"] = "Screenshot added to the line, but copying to the clipboard failed. Click the card to retry.",
        ["StrUndoBlocked"] = "Couldn’t undo the last action. Free up space on the line or check for locked files, then try again.",
        ["StrRecyclingDeferred"] = "Some images couldn’t reach the Recycle Bin. Dryline kept them and will retry at next launch.",
        ["StrSectionData"] = "Local Data & Uninstall",
        ["StrClearHistory"] = "Clear local history…",
        ["StrClearHistoryConfirm"] = "This permanently deletes all screenshots stored by Dryline (including pinned items), the local OCR text index and backups, and closes all floating Hold windows. This cannot be undone.\n\nIt will not touch the Windows Recycle Bin, your original screenshot folder, or exported copies.\n\nClear local history now?",
        ["StrClearHistoryDone"] = "Local history cleared.",
        ["StrClearHistoryPartial"] = "Most local history was cleared, but {0} file(s) could not be deleted because they are in use. Close any apps using them and try again.",
        ["StrUninstallAction"] = "Uninstall Dryline…",
        ["StrUninstallPackaged"] = "Uninstall in Windows ↗",
        ["StrUninstallConfirm"] = "This will disable launch at startup, permanently delete all local Dryline data (%LOCALAPPDATA%\\Dryline — screenshots, OCR index, settings, and logs), and quit Dryline.\n\nDryline will then reveal Dryline.exe in Explorer so you can delete the single file to finish uninstalling.\n\nIt will not touch the Windows Recycle Bin, your original screenshot folder, or exported copies.\n\nUninstall Dryline now?",
        ["StrSearchIndexing"] = "Indexing screenshot text…",
        ["StrSearchNoOcrPack"] = "No Windows OCR language pack installed",
        ["StrSearchNoMatches"] = "No matching screenshots",
        ["StrPause"] = "Pause automatic intake",
        ["StrResume"] = "Resume automatic intake",
        ["StrActionCancel"] = "Cancel",
        ["StrActionSave"] = "Save",

        ["StrTrayTooltipFormat"] = "Dryline · {0} Capture · {1} Line · {2} Search",
        ["StrTrayHideLine"] = "Hide Clothesline",
        ["StrTrayShowLine"] = "Show Clothesline",
        ["StrTrayCapture"] = "Capture Region",
        ["StrTraySearch"] = "OCR Search",
        ["StrTraySettings"] = "Preferences…",
        ["StrTrayUndo"] = "Undo Last Action",
        ["StrTrayExit"] = "Quit Dryline",

        ["StrCardCopyImage"] = "Copy Image",
        ["StrCardDragFailed"] = "Couldn’t drag this image. The card was kept.",
        ["StrGestureClick"] = "Click",
        ["StrCardPreview"] = "Quick Preview",
        ["StrGestureDoubleClick"] = "Double-click",
        ["StrCardHold"] = "Float on Top (Hold)",
        ["StrGestureLongPress"] = "Long press",
        ["StrCardPin"] = "Pin to Left",
        ["StrCardUnpin"] = "Unpin",
        ["StrCardCopyPath"] = "Copy File Path",
        ["StrSaveImageAs"] = "Save as…",
        ["StrExportFailed"] = "Couldn’t save the copy. Choose a writable location outside Dryline’s storage and save as PNG.",
        ["StrCardRevealExplorer"] = "Show in Explorer",
        ["StrCardMoveToTrash"] = "Move to Recycle Bin",
        ["StrCardMoveToTrashBatchFormat"] = "Move to Recycle Bin ({0})",
        ["StrGestureMiddleClick"] = "Middle-click",
        ["StrCardUndo"] = "Undo Last Action",

        ["StrHoldCopyImage"] = "Copy Image",
        ["StrHoldRehang"] = "Return to Line",
        ["StrHoldResetSize"] = "Reset Size (100%)",
        ["StrHoldResetOpacity"] = "Reset Opacity (100%)",
        ["StrHoldClose"] = "Close"
    };

    public static AppLanguageMode CurrentMode { get; private set; } = AppLanguageMode.System;
    public static bool IsChineseActive { get; private set; } = AppSettings.ResolveUseChinese(AppLanguageMode.System);

    public static event EventHandler<bool>? LanguageApplied;

    public static void Apply(AppLanguageMode mode)
    {
        CurrentMode = mode;
        ApplyResolved(AppSettings.ResolveUseChinese(mode));
    }

    public static void Preview(AppLanguageMode mode)
    {
        ApplyResolved(AppSettings.ResolveUseChinese(mode));
    }

    public static string Get(string key)
    {
        var table = IsChineseActive ? ZhStrings : EnStrings;
        if (table.TryGetValue(key, out var value))
        {
            return value;
        }

        return EnStrings.TryGetValue(key, out var fallback) ? fallback : key;
    }

    public static string Format(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Get(key), args);

    public static void PopulateResources(ResourceDictionary target, bool isChinese)
    {
        var table = isChinese ? ZhStrings : EnStrings;
        foreach (var (key, value) in table)
        {
            target[key] = value;
        }
    }

    private static void ApplyResolved(bool isChinese)
    {
        IsChineseActive = isChinese;
        var res = Application.Current?.Resources;
        if (res is not null)
        {
            PopulateResources(res, isChinese);
        }

        LanguageApplied?.Invoke(null, isChinese);
    }
}

using System.Diagnostics;
using System.IO;
using System.Windows.Automation;
using Xunit;

namespace App.Tests;

/// <summary>
/// 「オプション」メニューの、プラグインの実行場所の 2 項目 (「64bit プラグインを本体のプロセスで動かす」「32bit プラグインを 1 つのプロセスにまとめる」)。
/// 既定は 64bit を本体内 = on・32bit を共有 = off・保存した設定でチェック・押した直後に保存・プラグインがあれば再起動を勧める・本体内の設定で実際に本体へ読み込まれる、を確かめる。
/// </summary>
[Collection("App")]
public class PluginHostingMenuTests
{
    const string X64Item = "RunX64InProcessMenuItem";
    const string X86Item = "ShareX86HostMenuItem";
    const string Plugin64 = @"C:\Program Files\Steinberg\VSTPlugins\airwindows\BitShiftGain64.dll";

    static AutomationElement WaitFind(AppHarness app, string id)
    {
        for (int i = 0; i < 20; i++)
        {
            try { return app.Find(id); }
            catch (InvalidOperationException) { Thread.Sleep(150); }
        }
        return app.Find(id);
    }

    static void ExpandOptions(AppHarness app)
        => ((ExpandCollapsePattern)app.Find("OptionsMenu").GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();

    static bool IsChecked(AppHarness app, string id)
    {
        ExpandOptions(app);
        return ((TogglePattern)WaitFind(app, id).GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On;
    }

    static void Click(AppHarness app, string id)
    {
        ExpandOptions(app);
        ((InvokePattern)WaitFind(app, id).GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }

    static string PluginSettings(bool x64InProcess) => System.Text.Json.JsonSerializer.Serialize(new
    {
        RunX64PluginsInProcess = x64InProcess,
        Plugins = new[] { new { Path = Plugin64, Enabled = true } },
    });

    static bool HasModule(int pid, string fileName)
    {
        using var process = Process.GetProcessById(pid);
        foreach (ProcessModule module in process.Modules)
            if (string.Equals(module.ModuleName, fileName, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    [SkippableTheory]
    [InlineData("ja", "64bit プラグインを本体のプロセスで動かす", "32bit プラグインを 1 つのプロセスにまとめる")]
    [InlineData("en", "Run 64-bit plugins inside the app process", "Run all 32-bit plugins in one process")]
    public void The_options_menu_has_both_items_in_both_languages_and_they_open_inside_the_window(string language, string x64, string x86)
    {
        using var app = AppHarness.StartOrSkip(language: language);
        var window = app.WindowBounds;
        ExpandOptions(app);

        foreach (var (id, name) in new[] { (X64Item, x64), (X86Item, x86) })
        {
            var item = WaitFind(app, id);
            Assert.Equal(name, item.Current.Name);
            Assert.False(string.IsNullOrWhiteSpace(item.Current.HelpText), $"{id} にツールチップ (危険性の説明) がありません");
            var r = item.Current.BoundingRectangle;
            Assert.True(r.Left >= window.Left && r.Right <= window.Right, $"{id} がウィンドウの外にはみ出しています ({r} / {window})");
        }
    }

    [SkippableTheory]
    [InlineData(null, true, false)]
    [InlineData("""{"RunX64PluginsInProcess":false}""", false, false)]
    [InlineData("""{"ShareX86PluginHost":true}""", true, true)]
    public void The_items_are_checked_by_the_saved_setting_and_the_defaults_are_x64_on_x86_off(string? settings, bool x64, bool x86)
    {
        using var app = AppHarness.StartOrSkip(settings);

        Assert.Equal(x64, IsChecked(app, X64Item));
        Assert.Equal(x86, IsChecked(app, X86Item));
    }

    [SkippableFact]
    public void Choosing_the_items_saves_them_at_once_and_without_plugins_asks_nothing()
    {
        using var app = AppHarness.StartOrSkip();

        Click(app, X64Item);   // 既定はオンなので、押すとオフになる
        Assert.True(AppHarness.WaitFor(() => File.Exists(app.SettingsPath) && !app.SavedSettings().GetProperty("RunX64PluginsInProcess").GetBoolean()),
            "選んだ直後に、設定ファイルへ保存されません");
        Assert.Null(app.TryFindMessageBox(seconds: 1.5));   // プラグインが無ければ、再起動を勧めない

        Click(app, X86Item);
        Assert.True(AppHarness.WaitFor(() => app.SavedSettings().GetProperty("ShareX86PluginHost").GetBoolean()));
        Assert.True(!IsChecked(app, X64Item) && IsChecked(app, X86Item));
    }

    [SkippableFact]
    public void With_plugins_loaded_changing_an_item_offers_a_restart()
    {
        Skip.IfNot(File.Exists(Plugin64), "手元に Airwindows の BitShiftGain (64bit) がありません");
        using var app = AppHarness.StartOrSkip(PluginSettings(x64InProcess: true));
        Assert.True(AppHarness.WaitFor(() => app.PluginListItemCount() == 1, 20000), "プラグインが復元されません");

        Click(app, X64Item);   // オフにする

        var box = app.TryFindMessageBox();
        Assert.NotNull(box);
        Assert.Contains("再起動", AppHarness.MessageBoxText(box!));
        AppHarness.ClickMessageBoxButton(box!, "いいえ", "No");
        Assert.True(app.IsProcessRunning);
        Assert.False(app.SavedSettings().GetProperty("RunX64PluginsInProcess").GetBoolean());
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_64bit_plugin_is_loaded_into_the_app_only_when_the_setting_is_on(bool inProcess)
    {
        Skip.IfNot(File.Exists(Plugin64), "手元に Airwindows の BitShiftGain (64bit) がありません");
        using var app = AppHarness.StartOrSkip(PluginSettings(inProcess));
        Assert.True(AppHarness.WaitFor(() => app.PluginListItemCount() == 1, 20000), "プラグインが復元されません");

        Assert.Equal(inProcess, HasModule(app.ProcessId, Path.GetFileName(Plugin64)));
    }
}

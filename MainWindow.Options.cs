using System.Windows;
using System.Windows.Controls;

namespace Koromogae
{
    /// <summary>
    /// メニューバーの「オプション」: 最小化したときの動作 (タスクトレイへ格納するか、Windows 標準の最小化か) と、
    /// プラグインの実行場所 (64bit を本体内で動かすか・32bit を 1 つのプロセスにまとめるか) を選ぶ。
    /// </summary>
    public partial class MainWindow
    {
        void MinimizeToTrayMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem item) return;
            _minimizeToTray = item.IsChecked;
            CaptureSettings().Save();   // すぐ保存する (終了を待たない)。失敗は AppLog に記録される
            AppLog.Info($"最小化時にトレイへ格納する設定を変更しました: {_minimizeToTray}");
        }

        /// <summary>
        /// プラグインの実行場所の 2 項目。以後に読み込むプラグインから反映する。読み込み済みのプラグインを切り替えるには再起動が要るので、
        /// プラグインがあれば、言語の切り替えと同じく再起動を勧める (閉じるときにプラグインと状態を保存し、起動時に新しい場所で読み直す)。
        /// </summary>
        void PluginHostingMenuItem_Click(object sender, RoutedEventArgs e)
        {
            _runX64InProcess = RunX64InProcessMenuItem.IsChecked;
            _shareX86Host = ShareX86HostMenuItem.IsChecked;
            CaptureSettings().Save();
            AppLog.Info($"プラグインの実行場所の設定を変更しました: 64bit を本体内 = {_runX64InProcess}, 32bit を共有 = {_shareX86Host}");

            if (_engine.Chain.Slots.Count == 0) return;
            var answer = MessageBox.Show(this, Loc.T("Options.PluginHosting.RestartPrompt"), Title, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;

            App.RequestRestart();
            Close();
        }
    }
}

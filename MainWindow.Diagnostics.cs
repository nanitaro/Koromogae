using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Koromogae.Audio;
using Koromogae.Ui;

namespace Koromogae
{
    /// <summary>
    /// 入出力メーター、遅延の表示、音飛びなどの診断の表示 (タイマー。再生中で画面が見えていれば 80ms、それ以外は 500ms。<see cref="RefreshPolicy"/>)。
    /// 赤くする条件や保持時間は <see cref="LevelMeter"/> / <see cref="DiagnosticsAlert"/> が決める (ここは部品に反映するだけ)。
    /// </summary>
    public partial class MainWindow
    {
        static readonly Brush NormalBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x06, 0xB0, 0x25)));
        static readonly Brush ClipBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xE0, 0x20, 0x20)));

        static Brush Frozen(SolidColorBrush brush)
        {
            brush.Freeze();
            return brush;
        }

        readonly LevelMeter _inputMeter = LevelMeter.ForInput();
        readonly LevelMeter _outputMeter = LevelMeter.ForOutput();
        readonly DiagnosticsAlert _alert = new();
        DateTime _lastStatusUpdate;

        /// <summary>画面が見えている (非表示 (トレイ) でも最小化でもない) か。</summary>
        bool IsOnScreen => IsVisible && WindowState != WindowState.Minimized;

        /// <summary>タイマーの周期を、再生中か・画面が見えているかで決め直す (<see cref="RefreshPolicy"/>)。</summary>
        void UpdateTimerInterval()
        {
            var interval = RefreshPolicy.Interval(_engine.IsRunning, IsOnScreen);
            if (_timer.Interval != interval) _timer.Interval = interval;
        }

        void Timer_Tick(object? sender, EventArgs e)
        {
            var now = DateTime.UtcNow;
            if (RefreshPolicy.ShowsMeters(_engine.IsRunning, IsOnScreen)) UpdateMeters(now);

            foreach (var slot in _engine.Chain.Slots)
                slot.RefreshDisplayIfFaultChanged();

            if (RefreshPolicy.StatusDue(_lastStatusUpdate, now))
            {
                _lastStatusUpdate = now;
                UpdateLatencyText();
                UpdateRecordingStatus();
            }

            DiagnosticsText.Foreground = _alert.IsAlert(now) ? ClipBrush : Brushes.Black;
        }

        void UpdateMeters(DateTime now)
        {
            _inputMeter.Update(_engine.TakeInputPeak(), now);
            _outputMeter.Update(_engine.TakeOutputPeak(), now);
            ShowMeter(InputMeter, _inputMeter, now);
            ShowMeter(OutputMeter, _outputMeter, now);
        }

        /// <summary>メーターを 0 に戻す (再生を止めたとき。止めたあとはタイマーがメーターを更新しない)。</summary>
        void ResetMeters()
        {
            _inputMeter.Reset();
            _outputMeter.Reset();
            ShowMeter(InputMeter, _inputMeter, DateTime.UtcNow);
            ShowMeter(OutputMeter, _outputMeter, DateTime.UtcNow);
        }

        /// <summary>値は目に見えて変わったときだけ設定する (1 ピクセルに満たない変化で描き直さない)。ブラシは同じ物の再設定を WPF が無視する。</summary>
        static void ShowMeter(ProgressBar bar, LevelMeter meter, DateTime now)
        {
            if (Math.Abs(bar.Value - meter.Level) >= LevelMeter.Floor) bar.Value = meter.Level;
            bar.Foreground = meter.IsClipping(now) ? ClipBrush : NormalBrush;
        }

        void UpdateLatencyText()
        {
            LatencyText.Text = _engine.GetLatency() is { } latency ? latency.Format() : Loc.T("Play.Latency.Initial");

            var stats = _engine.IsRunning ? _engine.GetStats() : null;
            if (stats == null)
            {
                DiagnosticsText.Text = Loc.T("Play.Diag.Initial");
                _alert.Reset();
                return;
            }

            var diagnostics = stats.ToDiagnostics();
            DiagnosticsText.Text = diagnostics.Format();
            _alert.Update(diagnostics, DateTime.UtcNow);
            LogNewFaults(stats, diagnostics);
        }

        /// <summary>例外・停止は始まったときに 1 回だけ app.log へ残す (画面の更新ごとに書かない)。止まったまま終了しても記録が残る。</summary>
        void LogNewFaults(AudioStats stats, DiagnosticsInfo diagnostics)
        {
            var faults = _alert.TakeNewFaults(diagnostics);
            if (faults.HasFlag(DiagnosticsAlert.Faults.HandlerErrors))
            {
                string? first = stats.Input.FirstError ?? stats.Output.FirstError;
                AppLog.Warn($"コールバックの中で例外が起きました: {first} ({_engine.LogDescription})");
            }
            if (faults.HasFlag(DiagnosticsAlert.Faults.InputStall))
                AppLog.Warn($"入力のコールバックが止まっています ({diagnostics.InputStalledMs / 1000:F1} 秒): {_engine.LogDescription}");
            if (faults.HasFlag(DiagnosticsAlert.Faults.RecordDrop))
                AppLog.Warn($"録音の書き込みが追いつかず、音を捨てました ({diagnostics.RecordDroppedMs:F0} ms): {_engine.RecordingStatus?.WetPath}");
            if (faults.HasFlag(DiagnosticsAlert.Faults.OutputStall))
                AppLog.Warn($"出力のコールバックが止まっています ({diagnostics.OutputStalledMs / 1000:F1} 秒): {_engine.LogDescription}");
        }
    }
}

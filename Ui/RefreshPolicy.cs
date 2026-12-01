namespace Koromogae.Ui;

/// <summary>
/// 画面の更新タイマー (メーター・遅延・診断) の周期を決める。
/// メーターを動かす必要があるのは、再生中で画面が見えているときだけ。それ以外 (停止中・最小化・トレイ) は周期を長くして、
/// 不要な起動と描画を減らす。診断のログ・録音の自動停止の検出・ホスト停止の表示は、長い周期でも続ける。
/// このファイルは WPF に依存しない (単体テストでソースごとリンクしている)。
/// </summary>
public static class RefreshPolicy
{
    /// <summary>メーターを動かすときの周期。</summary>
    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(80);

    /// <summary>メーターを動かさないときの周期。遅延・診断・録音の表示の更新間隔と同じ。</summary>
    public static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(500);

    /// <summary>遅延・診断・録音の表示を更新する間隔 (内部バッファは平均値なので、頻繁に更新しても意味がない)。</summary>
    public static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>メーターを動かすか (再生中で、画面が見えている)。</summary>
    public static bool ShowsMeters(bool running, bool visible) => running && visible;

    /// <param name="running">再生中か。</param>
    /// <param name="visible">画面が見えているか (非表示 (トレイ) でも最小化でもない)。</param>
    public static TimeSpan Interval(bool running, bool visible) => ShowsMeters(running, visible) ? Fast : Slow;

    /// <summary>前回の更新から <see cref="StatusInterval"/> 経ったか。タイマーの周期が変わっても、同じ間隔で更新するため。</summary>
    /// <remarks>タイマーのずれで 500ms をわずかに下回っても、1 回飛ばさないよう、周期の半分 (40ms) の余裕をみる。</remarks>
    public static bool StatusDue(DateTime last, DateTime now) => now - last >= StatusInterval - Fast / 2;
}

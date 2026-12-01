namespace VstCore;

/// <summary>
/// このプロセス (本体) に直接ロードしたプラグインを <see cref="IVstEffect"/> として扱う (設定「64bit プラグインを本体内で動かす」が on のときだけ使う)。
/// <para>
/// 別プロセスのホスト (<see cref="RemotePlugin"/>) と違い、<b>クラッシュの分離がない</b>: プラグインのアクセス違反はアプリごと落ち、
/// 処理中に固まると呼び出し元 (音声スレッド) ごと止まる。ここで防げるのは、管理された例外 (プラグインの外側のコードの失敗) だけで、
/// そのときは <see cref="IsFaulted"/> にして以後は処理しない。
/// </para>
/// </summary>
public sealed class LocalEffect : IVstEffect
{
    readonly ILocalPlugin _plugin;
    volatile bool _faulted;
    bool _disposed;

    LocalEffect(ILocalPlugin plugin)
    {
        _plugin = plugin;
        RefreshLatency();
    }

    /// <summary><paramref name="pluginPath"/> を、このプロセスへロードする。ビット数はこのプロセスと同じでなければならない (VST2/VST3 の実装が拒否する)。</summary>
    public static LocalEffect Load(string pluginPath, int sampleRate) => new(PluginFactory.LoadLocal(pluginPath, sampleRate));

    public string Name => _plugin.Name;
    public string Path => _plugin.Path;
    public PluginBitness Bitness => _plugin.Bitness;
    public bool HasEditor => _plugin.HasEditor;
    public bool IsFaulted => _faulted;

    /// <summary>
    /// プラグインが申告する遅延 (サンプル数)。ロード時と <see cref="Prepare"/> 時に取得したキャッシュ
    /// (VST3 はメッセージスレッドへの呼び出しになるので、画面の更新のたびには呼ばない。<see cref="RemotePlugin"/> と同じ扱い)。
    /// </summary>
    public int LatencySamples { get; private set; }

    void RefreshLatency() => Guard(() => LatencySamples = Math.Max(0, _plugin.LatencySamples));

    public void Prepare(int sampleRate, int maxBlock)
    {
        Guard(() => _plugin.Prepare(sampleRate, maxBlock));
        RefreshLatency();   // サンプルレートで遅延が変わるプラグインがあるため
    }

    public void Process(float[] left, float[] right, int frames)
    {
        if (_faulted || _disposed) return;
        if (frames > PluginLimits.MaxBlock) frames = PluginLimits.MaxBlock;
        if (frames <= 0) return;
        try
        {
            _plugin.Process(left, right, frames);
        }
        catch (Exception ex)
        {
            // 音声スレッドでの割り当ては、この 1 回だけ (以後は処理しない)
            Fault("音声処理", ex);   // i18n:log
        }
    }

    public void OpenEditor() => Guard(_plugin.OpenEditor);
    public void CloseEditor() => Guard(_plugin.CloseEditor);

    public byte[]? GetState()
    {
        byte[]? result = null;
        Guard(() => result = _plugin.GetState());
        return result;
    }

    public void SetState(byte[] data) => Guard(() => _plugin.SetState(data));

    public ParameterInfo[] GetParameters()
    {
        var result = Array.Empty<ParameterInfo>();
        Guard(() => result = _plugin.GetParameters());
        return result;
    }

    public ParameterValue GetParameterValue(int index)
    {
        var result = default(ParameterValue);
        Guard(() => result = _plugin.GetParameterValue(index));
        return result;
    }

    public void SetParameter(int index, double normalized)
    {
        if (!double.IsFinite(normalized)) return;
        Guard(() => _plugin.SetParameter(index, Math.Clamp(normalized, 0.0, 1.0)));
    }

    public ProgramList GetPrograms()
    {
        var result = new ProgramList(Array.Empty<string>(), 0);
        Guard(() => result = _plugin.GetPrograms());
        return result;
    }

    public void SetProgram(int index) => Guard(() => _plugin.SetProgram(index));

    /// <summary>制御の呼び出し。例外は、別プロセスのときに「ホストの停止」になるのと同じく、このプラグインを停止扱いにする。</summary>
    void Guard(Action action)
    {
        if (_faulted || _disposed) return;
        try { action(); }
        catch (Exception ex) { Fault("制御の呼び出し", ex); }    // i18n:log
    }

    void Fault(string where, Exception ex)
    {
        if (_faulted) return;
        _faulted = true;
        HostLog.Error($"本体内のプラグインで例外が起きたため、停止扱いにします ({where}): {Name} ({Path})", ex);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _plugin.Dispose(); }
        catch (Exception ex) { HostLog.Error($"本体内のプラグインを破棄できません: {Path}", ex); }
    }
}

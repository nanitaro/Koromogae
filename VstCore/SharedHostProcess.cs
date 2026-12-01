using System.IO.Pipes;

namespace VstCore;

/// <summary>
/// 複数のプラグインで共有するプラグインホストのプロセス (本体側。設定「32bit プラグインを 1 つのプロセスにまとめる」)。
/// ホストの実行ファイルごとに 1 つ。<see cref="Acquire"/> / <see cref="Release"/> の参照カウントで寿命を決め、最後の 1 つが解放されたら終了させる。
/// プロセスが落ちていたら (プラグインのクラッシュ)、次の <see cref="Acquire"/> で起動し直す (落ちたプロセスを使っていたプラグインは、停止のまま)。
/// </summary>
internal sealed class SharedHostProcess
{
    static readonly object Gate = new();
    static readonly Dictionary<string, SharedHostProcess> Instances = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>受付用パイプの 1 回の呼び出し (セッションを開く) の期限。ホストはパイプ等を開くだけなので、超えたら異常として強制終了する。</summary>
    const int BrokerCallTimeoutMs = 10_000;

    readonly string _key;
    readonly NamedPipeClientStream _broker;
    readonly BinaryReader _reader;
    readonly BinaryWriter _writer;
    readonly object _brokerLock = new();
    int _refs;      // Gate の中だけで読み書きする

    public System.Diagnostics.Process Process { get; }

    SharedHostProcess(string key, System.Diagnostics.Process process, NamedPipeClientStream broker)
    {
        _key = key;
        Process = process;
        _broker = broker;
        _reader = new BinaryReader(broker);
        _writer = new BinaryWriter(broker);
    }

    /// <summary>
    /// <paramref name="hostExe"/> の共有ホストを借りる (無ければ・落ちていれば起動する)。使い終わったら必ず <see cref="Release"/> する。
    /// 起動・接続の失敗は、<see cref="RemotePlugin"/> と同じ文面の例外。
    /// </summary>
    public static SharedHostProcess Acquire(string hostExe, PluginBitness bitness)
    {
        string key = System.IO.Path.GetFullPath(hostExe);
        lock (Gate)
        {
            if (Instances.TryGetValue(key, out var existing))
            {
                if (!existing.HasExited)
                {
                    existing._refs++;
                    return existing;
                }
                // 落ちたプロセス。辞書からは外すが、まだ使っているプラグインがいる間は Process を破棄しない (最後の Release で破棄)
                Instances.Remove(key);
            }

            var started = Start(key, bitness);
            started._refs = 1;
            Instances[key] = started;
            return started;
        }
    }

    bool HasExited
    {
        get
        {
            try { return Process.HasExited; }
            catch { return true; }
        }
    }

    static SharedHostProcess Start(string hostExe, PluginBitness bitness)
    {
        string brokerId = Guid.NewGuid().ToString("N");
        var startInfo = new System.Diagnostics.ProcessStartInfo(hostExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = System.IO.Path.GetDirectoryName(hostExe)!,
        };
        startInfo.ArgumentList.Add(HostProtocol.SharedArgument);
        startInfo.ArgumentList.Add(brokerId);
        // 32bit ホストは x64 用の DOTNET_ROOT を引き継ぐと起動できない (RemotePlugin と同じ理由)
        if (bitness == PluginBitness.X86)
        {
            startInfo.Environment.Remove("DOTNET_ROOT");
            startInfo.Environment.Remove("DOTNET_ROOT_X64");
        }

        var process = System.Diagnostics.Process.Start(startInfo) ?? throw new InvalidOperationException(CoreLoc.T("Core.HostStartFailed"));
        var broker = new NamedPipeClientStream(".", HostProtocol.BrokerPipeName(brokerId), PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        try
        {
            RemotePlugin.ConnectWithHint(broker, process, bitness);
            HostLog.Info($"32bit プラグインの共有ホストを起動しました (PID {process.Id})");
            return new SharedHostProcess(hostExe, process, broker);
        }
        catch
        {
            broker.Dispose();
            try { process.Kill(true); } catch { }
            process.Dispose();
            throw;
        }
    }

    /// <summary>共有ホストに、セッション <paramref name="id"/> (パイプ・共有メモリ・イベントの名前) を開かせる。共有メモリは呼び出し側が先に作っておく。</summary>
    public void OpenSession(string id)
    {
        lock (_brokerLock)
        {
            using var timer = new Timer(_ =>
            {
                HostLog.Warn($"共有ホストの受付が {BrokerCallTimeoutMs} ms 応答しないため、強制終了します (PID {Process.Id})");
                try { Process.Kill(true); } catch { }
            }, null, BrokerCallTimeoutMs, Timeout.Infinite);
            try
            {
                _writer.Write(HostProtocol.CmdOpenSession);
                _writer.Write(id);
                _writer.Flush();
                if (!_reader.ReadBoolean())
                    throw new InvalidOperationException(HostProtocol.ReadString(_reader, "エラーメッセージ"));
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
            {
                throw new InvalidOperationException(CoreLoc.F("Core.HostExited", SafeExitCode(), ""), ex);
            }
        }
    }

    int SafeExitCode()
    {
        try { return Process.HasExited ? Process.ExitCode : -1; }
        catch { return -1; }
    }

    /// <summary>借りたものを返す。最後の 1 つなら、受付を閉じてプロセスを終了させる (3 秒で終わらなければ強制終了)。</summary>
    public void Release()
    {
        lock (Gate)
        {
            if (--_refs > 0) return;
            if (Instances.TryGetValue(_key, out var current) && ReferenceEquals(current, this)) Instances.Remove(_key);
        }

        try
        {
            lock (_brokerLock)
            {
                _writer.Write(HostProtocol.CmdExit);
                _writer.Flush();
            }
        }
        catch
        {
        }
        try { _broker.Dispose(); } catch { }

        try
        {
            if (!Process.WaitForExit(3000))
            {
                Process.Kill(true);
                Process.WaitForExit(1000);
            }
        }
        catch
        {
        }
        Process.Dispose();
    }

    /// <summary>いま共有ホストを使っているプラグインの数 (テスト用)。</summary>
    internal static int ReferenceCount(string hostExe)
    {
        lock (Gate)
            return Instances.TryGetValue(System.IO.Path.GetFullPath(hostExe), out var h) ? h._refs : 0;
    }
}

using System.IO.MemoryMappedFiles;
using System.IO.Pipes;

namespace VstCore;

/// <summary>
/// プラグインホストプロセス側 (32bit / 64bit)。
/// <list type="bullet">
/// <item>専用モード (<see cref="Run"/>、既定): 1 プロセスにつき 1 プラグインをホストする。</item>
/// <item>共有モード (<see cref="RunShared"/>、設定「32bit プラグインを 1 つのプロセスにまとめる」): 受付用パイプでセッションを受け取り、
/// 1 プロセスの中で複数のプラグインを、セッションごとのスレッドでホストする。1 つのセッションの異常 (プロトコル違反・音声スレッドが止まらない) で、
/// ほかのセッションを止めない。プロセスごと落ちたとき (プラグインのクラッシュ) は、全セッションが止まる。</item>
/// </list>
/// </summary>
public static unsafe class PluginHostServer
{
    /// <summary>共有モードで、受付用パイプに本体がつながるまで待つ最大 (本体が起動直後に落ちたとき、ホストを残さないため)。</summary>
    const int BrokerConnectTimeoutMs = 30_000;

    /// <summary>共有モードの終了時に、各セッションの終了を待つ最大 (ミリ秒)。</summary>
    const int SessionJoinTimeoutMs = 3_000;

    public static int Run(string id)
    {
        HostLog.InPluginHost = true;
        Session session;
        try { session = Session.Open(id, shared: false); }
        catch { return 2; }
        return session.Serve();
    }

    /// <summary>共有モード。受付用パイプが閉じられる (本体が全部のプラグインを解放した・本体が終了した) まで、セッションを受け付ける。</summary>
    public static int RunShared(string brokerId)
    {
        HostLog.InPluginHost = true;
        if (!HostProtocol.IsValidId(brokerId)) return 1;

        using var broker = new NamedPipeServerStream(HostProtocol.BrokerPipeName(brokerId), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        try
        {
            if (!broker.WaitForConnectionAsync().Wait(BrokerConnectTimeoutMs)) return 1;
        }
        catch
        {
            return 1;
        }

        using var reader = new BinaryReader(broker);
        using var writer = new BinaryWriter(broker);
        var sessions = new List<Thread>();
        int exitCode = 0;

        try
        {
            while (true)
            {
                int cmd;
                try { cmd = reader.ReadInt32(); }
                catch (Exception ex) when (ex is EndOfStreamException or IOException or ObjectDisposedException) { break; }

                if (cmd == HostProtocol.CmdExit) break;
                if (cmd != HostProtocol.CmdOpenSession) throw new HostProtocolException($"受付用パイプで未知のコマンド番号です: {cmd}");

                string id = HostProtocol.ReadString(reader, "セッション id");
                if (!HostProtocol.IsValidId(id)) throw new HostProtocolException("セッション id の形式が不正です");

                Session session;
                try
                {
                    session = Session.Open(id, shared: true);
                }
                catch (Exception ex)
                {
                    writer.Write(false);
                    writer.Write(HostProtocol.Clip(ex.Message));
                    writer.Flush();
                    continue;
                }

                var thread = new Thread(() => session.Serve()) { IsBackground = true, Name = "Plugin Session" };
                thread.SetApartmentState(ApartmentState.STA);   // 専用モードのメインスレッド ([STAThread]) と同じにする
                thread.Start();
                sessions.Add(thread);
                sessions.RemoveAll(t => !t.IsAlive);

                writer.Write(true);
                writer.Flush();
            }
        }
        catch (Exception ex) when (ex is HostProtocolException or FormatException)
        {
            HostLog.Warn($"共有ホストの受付用パイプで不正な値を受け取ったため、終了します: {ex.Message}");
            exitCode = 3;
        }
        catch (IOException)
        {
            // 本体が切断した
        }

        // 本体が全部のセッションを閉じた (または落ちた) あと。固まったまま終わらないセッションがあれば、待たずに終了する
        // (解放していないプラグインの足元を壊さないよう、using による後始末も通らない)
        var deadline = Environment.TickCount64 + SessionJoinTimeoutMs;
        bool allStopped = sessions.All(t => t.Join(TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64))));
        if (!allStopped)
        {
            HostLog.Warn("共有ホストの終了時に、終わらないセッションが残っているため、プロセスごと終了します");
            Environment.Exit(HostShutdown.ResolveExitCode(exitCode, audioThreadStopped: false));
        }
        return exitCode;
    }

    /// <summary>1 プラグインぶんの接続 (制御用パイプ・共有メモリ・イベント・音声スレッド・プラグイン)。</summary>
    sealed class Session
    {
        readonly string _id;
        readonly bool _shared;
        readonly NamedPipeServerStream _pipe;
        readonly MemoryMappedFile _mmf;
        readonly MemoryMappedViewAccessor _view;
        readonly EventWaitHandle _req;
        readonly EventWaitHandle _ack;
        readonly byte* _basePtr;

        Session(string id, bool shared, NamedPipeServerStream pipe, MemoryMappedFile mmf, MemoryMappedViewAccessor view,
            EventWaitHandle req, EventWaitHandle ack, byte* basePtr)
        {
            _id = id;
            _shared = shared;
            _pipe = pipe;
            _mmf = mmf;
            _view = view;
            _req = req;
            _ack = ack;
            _basePtr = basePtr;
        }

        /// <summary>セッションの名前付きオブジェクトを開く (共有メモリは本体が先に作っている)。失敗したら、開いたものを閉じて例外。</summary>
        public static Session Open(string id, bool shared)
        {
            NamedPipeServerStream? pipe = null;
            MemoryMappedFile? mmf = null;
            MemoryMappedViewAccessor? view = null;
            EventWaitHandle? req = null, ack = null;
            try
            {
                pipe = new NamedPipeServerStream(HostProtocol.PipeName(id), PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                mmf = MemoryMappedFile.OpenExisting(HostProtocol.MemoryName(id));
                view = mmf.CreateViewAccessor(0, HostProtocol.MemorySize);
                req = new EventWaitHandle(false, EventResetMode.AutoReset, HostProtocol.RequestName(id));
                ack = new EventWaitHandle(false, EventResetMode.AutoReset, HostProtocol.AckName(id));

                byte* basePtr = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
                basePtr += view.PointerOffset;
                return new Session(id, shared, pipe, mmf, view, req, ack, basePtr);
            }
            catch
            {
                ack?.Dispose();
                req?.Dispose();
                view?.Dispose();
                mmf?.Dispose();
                pipe?.Dispose();
                throw;
            }
        }

        /// <summary>本体の接続を待ち、切断・終了コマンドまでコマンドを処理する。戻り値は終了コード (専用モードではプロセスの終了コード)。</summary>
        public int Serve()
        {
            ILocalPlugin? plugin = null;
            Thread? audioThread = null;
            int stop = 0;
            int exitCode = 0;
            BinaryReader? reader = null;
            BinaryWriter? writer = null;

            try
            {
                _pipe.WaitForConnection();
                reader = new BinaryReader(_pipe);
                writer = new BinaryWriter(_pipe);

                while (true)
                {
                    int cmd;
                    try { cmd = reader.ReadInt32(); }
                    catch (EndOfStreamException) { break; }
                    catch (IOException) { break; }

                    if (cmd == HostProtocol.CmdExit) break;

                    // 各コマンドの引数は検証してから使う。相手の切断 (IOException) は正常終了、不正な値は接続ごと打ち切る
                    try
                    {
                        Handle(cmd, reader, writer, ref plugin, ref audioThread, () => Volatile.Read(ref stop) != 0);
                    }
                    catch (IOException)
                    {
                        break; // 相手が切断した
                    }
                }
            }
            catch (Exception ex) when (ex is HostProtocolException or FormatException)
            {
                exitCode = 3; // 不正な値を受け取った。ストリームの同期が取れないので、このセッションを終える (専用モードはプロセスごと)
                if (_shared) HostLog.Warn($"不正な値を受け取ったため、このプラグインの接続を切ります: {plugin?.Path ?? _id} ({ex.Message})");
            }
            catch (IOException)
            {
                // 接続を待つ間に相手が切断した
            }
            finally
            {
                Volatile.Write(ref stop, 1);
                _req.Set();
                bool audioStopped = HostShutdown.WaitForAudioThread(audioThread);
                if (audioStopped)
                {
                    plugin?.Dispose();
                    _view.SafeMemoryMappedViewHandle.ReleasePointer();
                    reader?.Dispose();
                    writer?.Dispose();
                    _pipe.Dispose();
                    _view.Dispose();
                    _mmf.Dispose();
                    _req.Dispose();
                    _ack.Dispose();
                }
                else if (_shared)
                {
                    // 音声スレッドがプラグイン内で処理中のまま。破棄/アンマップすると、そのスレッドが解放済みのメモリや
                    // アンロード済みのコードに触れてクラッシュする。ほかのセッションを巻き込まないよう、何も解放せずに放置する
                    // (共有ホストのプロセスが終わるときに OS が回収する)。制御用パイプだけは閉じて、本体へ切断を伝える
                    HostLog.Warn($"音声スレッドが止まらないため、このプラグインを解放せずに残します: {plugin?.Path ?? _id}");
                    try { _pipe.Dispose(); } catch { }
                    exitCode = HostShutdown.ResolveExitCode(exitCode, audioThreadStopped: false);
                }
                else
                {
                    // 専用モード: 何も解放せず、プロセス終了 (OS が全て回収する) に任せる
                    Environment.Exit(HostShutdown.ResolveExitCode(exitCode, audioThreadStopped: false));
                }
            }
            return exitCode;
        }

        /// <summary>1 つのコマンドを処理する。ロードしたプラグインと音声スレッドは、例外で抜けても後始末できるよう、すぐ呼び出し元へ書き戻す。</summary>
        void Handle(int cmd, BinaryReader reader, BinaryWriter writer, ref ILocalPlugin? plugin, ref Thread? audioThread, Func<bool> shouldStop)
        {
            switch (cmd)
            {
                case HostProtocol.CmdLoad:
                    {
                        if (plugin != null) throw new HostProtocolException("Load が 2 回送られました");
                        string path = HostProtocol.ReadString(reader, "プラグインのパス");
                        int sampleRate = HostProtocol.Check(reader.ReadInt32(), HostProtocol.MinSampleRate, HostProtocol.MaxSampleRate, "サンプルレート");
                        try
                        {
                            plugin = PluginFactory.LoadLocal(path, sampleRate);
                            var p = plugin;
                            IntPtr b = (IntPtr)_basePtr;
                            var req = _req;
                            var ack = _ack;
                            audioThread = new Thread(() => AudioLoop(p, (byte*)b, req, ack, shouldStop))
                            {
                                IsBackground = true,
                                Name = "Plugin Audio",
                                Priority = ThreadPriority.Highest,
                            };
                            audioThread.Start();

                            writer.Write(true);
                            writer.Write(plugin.Name);
                            writer.Write(plugin.HasEditor);
                        }
                        catch (Exception ex)
                        {
                            writer.Write(false);
                            writer.Write(ex.Message);
                        }
                        writer.Flush();
                        break;
                    }
                case HostProtocol.CmdPrepare:
                    {
                        int sampleRate = HostProtocol.Check(reader.ReadInt32(), HostProtocol.MinSampleRate, HostProtocol.MaxSampleRate, "サンプルレート");
                        int block = HostProtocol.Check(reader.ReadInt32(), 1, PluginLimits.MaxBlock, "ブロックサイズ");
                        plugin?.Prepare(sampleRate, block);
                        writer.Write(true);
                        writer.Flush();
                        break;
                    }
                case HostProtocol.CmdGetParameters:
                    {
                        // 受け取る側が拒否しない形に整えて送る (個数・文字列の長さ・文字列の合計・値の範囲。超える分は送らない)
                        var infos = plugin?.GetParameters() ?? Array.Empty<ParameterInfo>();
                        var budget = new ResponseBudget();
                        var send = new List<(string Name, string Unit, int Steps, double Default)>();
                        foreach (var p in infos.Take(HostProtocol.MaxItemCount))
                        {
                            string name = HostProtocol.Clip(p.Name), unit = HostProtocol.Clip(p.Unit);
                            if (!budget.TryTake(HostProtocol.Cost(name) + HostProtocol.Cost(unit))) break;
                            send.Add((name, unit, HostProtocol.SanitizeStepCount(p.StepCount), HostProtocol.SanitizeUnit(p.DefaultValue)));
                        }
                        writer.Write(send.Count);
                        foreach (var p in send)
                        {
                            writer.Write(p.Name);
                            writer.Write(p.Unit);
                            writer.Write(p.Steps);
                            writer.Write(p.Default);
                        }
                        writer.Flush();
                        break;
                    }
                case HostProtocol.CmdGetParameterValue:
                    {
                        // 引数は必ず先に読む (plugin?.X(読み取り) だと、未ロード時に読み取りが実行されず、双方が書き込み待ちで固まる)
                        int index = HostProtocol.ReadBounded(reader, HostProtocol.MaxItemCount - 1, "パラメータ番号");
                        var value = plugin?.GetParameterValue(index) ?? default;
                        writer.Write(HostProtocol.SanitizeUnit(value.Normalized));
                        writer.Write(HostProtocol.Clip(value.Display));
                        writer.Flush();
                        break;
                    }
                case HostProtocol.CmdSetParameter:
                    {
                        int index = HostProtocol.ReadBounded(reader, HostProtocol.MaxItemCount - 1, "パラメータ番号");
                        double value = reader.ReadDouble();
                        if (!double.IsFinite(value)) throw new HostProtocolException("パラメータ値が有限の数ではありません");
                        plugin?.SetParameter(index, value);
                        writer.Write(true);
                        writer.Flush();
                        break;
                    }
                case HostProtocol.CmdGetPrograms:
                    {
                        var list = plugin?.GetPrograms() ?? new ProgramList(Array.Empty<string>(), 0);
                        var budget = new ResponseBudget();
                        var names = new List<string>();
                        foreach (string raw in list.Names.Take(HostProtocol.MaxItemCount))
                        {
                            string name = HostProtocol.Clip(raw);
                            if (!budget.TryTake(HostProtocol.Cost(name))) break;     // 合計の上限を超える分は送らない
                            names.Add(name);
                        }
                        writer.Write(names.Count == 0 ? 0 : Math.Clamp(list.Current, 0, names.Count - 1));
                        writer.Write(names.Count);
                        foreach (string name in names) writer.Write(name);
                        writer.Flush();
                        break;
                    }
                case HostProtocol.CmdSetProgram:
                    {
                        int program = HostProtocol.ReadBounded(reader, HostProtocol.MaxItemCount - 1, "プログラム番号");
                        plugin?.SetProgram(program);
                        writer.Write(true);
                        writer.Flush();
                        break;
                    }
                case HostProtocol.CmdGetLatency:
                    writer.Write(plugin?.LatencySamples ?? 0);
                    writer.Flush();
                    break;
                case HostProtocol.CmdOpenEditor:
                    plugin?.OpenEditor();
                    writer.Write(true);
                    writer.Flush();
                    break;
                case HostProtocol.CmdCloseEditor:
                    plugin?.CloseEditor();
                    writer.Write(true);
                    writer.Flush();
                    break;
                case HostProtocol.CmdGetState:
                    {
                        byte[]? state = plugin?.GetState();
                        // 上限を超える状態は、相手に拒否されて接続が切れるより、状態なし(-1)として返す
                        if (state != null && state.Length > HostProtocol.MaxStateBytes) state = null;
                        writer.Write(state?.Length ?? -1);
                        if (state != null) writer.Write(state);
                        writer.Flush();
                        break;
                    }
                case HostProtocol.CmdSetState:
                    {
                        int len = HostProtocol.ReadBounded(reader, HostProtocol.MaxStateBytes, "状態データ長");
                        byte[] data = HostProtocol.ReadBlob(reader, len);
                        plugin?.SetState(data);
                        writer.Write(true);
                        writer.Flush();
                        break;
                    }
                default:
                    throw new HostProtocolException($"未知のコマンド番号です: {cmd}");
            }
        }
    }

    static void AudioLoop(ILocalPlugin plugin, byte* basePtr, EventWaitHandle req, EventWaitHandle ack, Func<bool> shouldStop)
    {
        float* inL = (float*)(basePtr + HostProtocol.InLOffset);
        float* inR = (float*)(basePtr + HostProtocol.InROffset);
        float* outL = (float*)(basePtr + HostProtocol.OutLOffset);
        float* outR = (float*)(basePtr + HostProtocol.OutROffset);

        while (true)
        {
            req.WaitOne();
            if (shouldStop()) break;
            int frames = *(int*)basePtr;
            if (frames < 0) break;
            plugin.ProcessCore(inL, inR, outL, outR, frames);
            ack.Set();
        }
    }
}

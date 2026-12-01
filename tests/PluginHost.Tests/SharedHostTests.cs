using System.Diagnostics;
using VstCore;
using Xunit;

namespace PluginHost.Tests;

/// <summary>
/// 設定「32bit プラグインを 1 つのプロセスにまとめる」の共有ホスト (<see cref="SharedHostProcess"/> と <c>PluginHostServer.RunShared</c>)。
/// 1 つのプロセスを共有すること、1 つの応答なし・不正な応答ではほかを巻き込まないこと、プロセスが落ちると全部が停止になること、
/// 全部を解放するとプロセスが残らないこと、落ちたあとは起動し直すことを確かめる。
/// 共有ホストは実行ファイルごとに 1 つなので、このクラスのテストは直列に動く前提 (xUnit はクラスの中を直列に実行する)。
/// </summary>
public class SharedHostTests
{
    static RemotePlugin StartFake(string mode) => RemotePlugin.Start(TestEnvironment.FakeHostExe, mode, PluginBitness.X86, 48000, shared: true);

    static RemotePlugin StartReal(string path)
    {
        var bitness = PeInfo.GetBitness(path);
        return RemotePlugin.Start(TestEnvironment.HostExe(bitness), path, bitness, 48000, shared: true);
    }

    static bool HasModule(Process process, string fileName)
    {
        process.Refresh();
        foreach (ProcessModule module in process.Modules)
            if (string.Equals(module.ModuleName, fileName, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    // ================= 偽ホスト (プロトコルの振る舞い) =================

    [Fact]
    public void Plugins_share_one_process_and_it_exits_after_the_last_one_is_disposed()
    {
        var a = StartFake("ok");
        var b = StartFake("ok");
        Assert.True(a.IsSharedHost);
        Assert.Equal(a.ProcessId, b.ProcessId);
        Assert.Equal(2, SharedHostProcess.ReferenceCount(TestEnvironment.FakeHostExe));
        using var host = Process.GetProcessById(a.ProcessId);

        a.Dispose();
        Assert.False(host.WaitForExit(300), "1 つ目を解放しただけで、共有ホストが終了しました");
        Assert.False(b.IsFaulted);
        Assert.Equal(new byte[] { 1, 2, 3 }, b.GetState());

        b.Dispose();
        Assert.True(host.WaitForExit(5000), "全部を解放したあとも、共有ホストのプロセスが残っています");
        Assert.Equal(0, SharedHostProcess.ReferenceCount(TestEnvironment.FakeHostExe));
    }

    [Fact]
    public void A_hung_plugin_is_disconnected_without_killing_the_shared_process()
    {
        using var hung = StartFake("state_hang");
        using var bystander = StartFake("ok");
        hung.CallTimeoutMs = 500;
        using var host = Process.GetProcessById(hung.ProcessId);

        var timer = Stopwatch.StartNew();
        Assert.Null(hung.GetState());   // 期限で接続を切って戻る
        Assert.True(timer.ElapsedMilliseconds < 5000, $"応答しないプラグインの呼び出しが {timer.ElapsedMilliseconds} ms 戻りませんでした");
        Assert.True(hung.IsFaulted);

        Assert.False(host.HasExited, "共有ホストのプロセスが強制終了されました (ほかのプラグインを巻き込む)");
        Assert.False(bystander.IsFaulted);
        Assert.Equal(new byte[] { 1, 2, 3 }, bystander.GetState());
    }

    [Fact]
    public void An_invalid_response_disconnects_only_that_plugin()
    {
        using var bad = StartFake("params_huge");
        using var bystander = StartFake("ok");
        using var host = Process.GetProcessById(bad.ProcessId);

        Assert.Empty(bad.GetParameters());
        Assert.True(bad.IsFaulted);

        Assert.False(host.HasExited);
        Assert.False(bystander.IsFaulted);
        Assert.Equal(2, bystander.GetParameters().Length);
    }

    [Fact]
    public void A_crash_of_the_shared_process_stops_every_plugin_in_it_and_the_next_load_starts_a_new_one()
    {
        int oldPid;
        using (var a = StartFake("ok"))
        using (var b = StartFake("ok"))
        {
            oldPid = a.ProcessId;
            using (var process = Process.GetProcessById(oldPid)) { process.Kill(); process.WaitForExit(5000); }

            Assert.True(SpinWait.SpinUntil(() => a.IsFaulted && b.IsFaulted, 2000), "共有ホストが落ちたのに、停止になっていません");

            using var c = StartFake("ok");   // 落ちたプロセスは使わず、起動し直す
            Assert.NotEqual(oldPid, c.ProcessId);
            Assert.False(c.IsFaulted);
            Assert.Equal(new byte[] { 1, 2, 3 }, c.GetState());
        }
        Assert.Equal(0, SharedHostProcess.ReferenceCount(TestEnvironment.FakeHostExe));
    }

    [Fact]
    public void Dedicated_and_shared_plugins_use_different_processes()
    {
        using var shared = StartFake("ok");
        using var dedicated = RemotePlugin.Start(TestEnvironment.FakeHostExe, "ok", PluginBitness.X86, 48000);
        Assert.False(dedicated.IsSharedHost);
        Assert.NotEqual(shared.ProcessId, dedicated.ProcessId);
    }

    // ================= 本物のホストと実プラグイン =================

    [SkippableFact]
    public void Real_32bit_plugins_load_into_one_shared_host_and_process_audio()
    {
        Skip.If(TestEnvironment.Vst2x86 == null || TestEnvironment.Vst3x86 == null, "32bit の VST2 と VST3 が必要です");

        using var a = StartReal(TestEnvironment.Vst2x86!);
        using var b = StartReal(TestEnvironment.Vst2x86!);   // 同じプラグインを 2 つ
        using var c = StartReal(TestEnvironment.Vst3x86!);
        Assert.Equal(a.ProcessId, b.ProcessId);
        Assert.Equal(a.ProcessId, c.ProcessId);
        Assert.NotEqual(Environment.ProcessId, a.ProcessId);

        using var host = Process.GetProcessById(a.ProcessId);
        Assert.Equal("VstPluginHost", host.ProcessName);
        Assert.True(HasModule(host, Path.GetFileName(TestEnvironment.Vst2x86!)));

        // それぞれ独立に処理と状態を持つ
        foreach (var fx in new[] { a, b, c }) fx.Prepare(48000, 256);
        var left = new float[256];
        var right = new float[256];
        foreach (var fx in new[] { a, b, c })
        {
            for (int i = 0; i < left.Length; i++) left[i] = right[i] = 0.25f;
            fx.Process(left, right, left.Length);
            Assert.False(fx.IsFaulted, $"{fx.Name} が停止しました");
        }
        a.SetParameter(0, 0.1);
        b.SetParameter(0, 0.9);
        Assert.NotEqual(a.GetParameterValue(0).Normalized, b.GetParameterValue(0).Normalized);
        Assert.NotNull(c.GetState());
    }

    [SkippableFact]
    public void Disposing_one_real_plugin_keeps_the_others_running_and_the_last_one_stops_the_host()
    {
        Skip.If(TestEnvironment.Vst2x86 == null, "32bit の VST2 (BitShiftGain32.dll) が必要です");

        var a = StartReal(TestEnvironment.Vst2x86!);
        var b = StartReal(TestEnvironment.Vst2x86!);
        using var host = Process.GetProcessById(a.ProcessId);

        a.Dispose();
        Assert.False(host.WaitForExit(300));
        Assert.False(b.IsFaulted);
        Assert.Single(b.GetParameters());

        b.Dispose();
        Assert.True(host.WaitForExit(5000), "全部を解放したあとも、共有ホストのプロセスが残っています");
    }
}

using System.Diagnostics;
using VstCore;
using Xunit;

namespace PluginHost.Tests;

/// <summary>
/// 設定「64bit プラグインを本体のプロセスで動かす」の <see cref="LocalEffect"/>。プラグインがこのプロセスに読み込まれて、
/// 別プロセスのときと同じ操作 (処理・パラメータ・状態・破棄) ができることを確かめる。
/// (クラッシュの分離がないことは仕様なので、テストしない。既定の分離は <see cref="OutOfProcessTests"/>。)
/// VST3 をこのプロセスで読むと <see cref="HostObject.LiveObjects"/> (静的な数) が変わるので、<see cref="HostMessageTests"/> と同じコレクションで直列に動かす。
/// </summary>
[Collection("HostObjects")]
public class InProcessTests
{
    static bool HasModule(string fileName)
    {
        using var self = Process.GetCurrentProcess();
        foreach (ProcessModule module in self.Modules)
            if (string.Equals(module.ModuleName, fileName, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    [SkippableFact]
    public void A_64bit_vst2_runs_inside_this_process()
    {
        Skip.If(TestEnvironment.Vst2x64 == null, "64bit の VST2 (BitShiftGain64.dll) が見つかりません");

        using var fx = LocalEffect.Load(TestEnvironment.Vst2x64!, 48000);

        Assert.True(HasModule(Path.GetFileName(TestEnvironment.Vst2x64!)), "プラグインの DLL がこのプロセスに読み込まれていません");
        Assert.Equal(PluginBitness.X64, fx.Bitness);
        Assert.False(fx.IsFaulted);
        Assert.Single(fx.GetParameters());

        fx.Prepare(48000, 256);
        var left = new float[256];
        var right = new float[256];
        for (int i = 0; i < left.Length; i++) left[i] = right[i] = 0.25f;
        fx.Process(left, right, left.Length);
        Assert.False(fx.IsFaulted);
        Assert.All(left, v => Assert.True(float.IsFinite(v)));

        fx.SetParameter(0, 0.75);
        Assert.Equal(0.75, fx.GetParameterValue(0).Normalized, 3);
    }

    [SkippableFact]
    public void The_state_of_a_64bit_vst3_round_trips_inside_this_process()
    {
        Skip.If(TestEnvironment.Vst3x64 == null, "64bit の VST3 (ConvologyXT_64.vst3) が見つかりません");

        byte[]? state;
        using (var fx = LocalEffect.Load(TestEnvironment.Vst3x64!, 48000))
        {
            Assert.True(fx.HasEditor);
            state = fx.GetState();
            Assert.NotNull(state);
        }

        using var again = LocalEffect.Load(TestEnvironment.Vst3x64!, 48000);
        again.SetState(state!);
        Assert.False(again.IsFaulted);
        again.Prepare(48000, 256);
        var left = new float[256];
        var right = new float[256];
        again.Process(left, right, left.Length);
        Assert.False(again.IsFaulted);
    }

    [SkippableFact]
    public void A_32bit_plugin_cannot_be_loaded_into_this_64bit_process()
    {
        Skip.If(TestEnvironment.Vst2x86 == null, "32bit の VST2 (BitShiftGain32.dll) が見つかりません");
        Assert.ThrowsAny<Exception>(() => LocalEffect.Load(TestEnvironment.Vst2x86!, 48000));
    }

    [Fact]
    public void A_missing_file_fails_to_load()
    {
        Assert.ThrowsAny<Exception>(() => LocalEffect.Load(@"C:\does-not-exist\nothing.dll", 48000));
    }
}

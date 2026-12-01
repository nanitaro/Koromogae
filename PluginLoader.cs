using System.IO;
using VstCore;

namespace Koromogae;

/// <summary>
/// プラグインをどこで動かすか (設定「オプション」の 2 項目)。既定 (どちらも false) は、32bit / 64bit を問わず 1 プラグイン = 1 プロセス。
/// </summary>
/// <param name="X64InProcess">64bit のプラグインを、本体のプロセスに直接ロードする (クラッシュの分離なし)。</param>
/// <param name="ShareX86Host">32bit のプラグインを、全部まとめて 1 つのホストプロセスで動かす (1 つが落ちると 32bit が全部止まる)。</param>
public readonly record struct PluginHosting(bool X64InProcess, bool ShareX86Host)
{
    public static PluginHosting Isolated => default;
}

public static class PluginLoader
{
    internal static string HostPath(PluginBitness bitness) => Path.Combine(
        AppContext.BaseDirectory, bitness == PluginBitness.X86 ? "PluginHost32" : "PluginHost64", "VstPluginHost.exe");

    /// <summary>
    /// プラグインを、そのビット数と <paramref name="hosting"/> に合った場所にロードする。
    /// 既定 (<see cref="PluginHosting.Isolated"/>) は、32bit / 64bit を問わず、プラグイン 1 つにつき 1 プロセスなので、1 つがクラッシュしても、このアプリや他のプラグインは落ちない。
    /// </summary>
    public static IVstEffect Load(string path, int sampleRate, PluginHosting hosting = default)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new FileNotFoundException(Loc.T("Err.FileNotFound"), path);

        var bitness = PeInfo.GetBitness(path);
        if (bitness == PluginBitness.Unknown)
            throw new BadImageFormatException(Loc.T("Err.NotPluginDll"));

        if (bitness == PluginBitness.X64 && hosting.X64InProcess)
            return LocalEffect.Load(path, sampleRate);

        bool shared = bitness == PluginBitness.X86 && hosting.ShareX86Host;
        return RemotePlugin.Start(HostPath(bitness), path, bitness, sampleRate, shared);
    }
}

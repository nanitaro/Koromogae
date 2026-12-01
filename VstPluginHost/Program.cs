using VstCore;

namespace VstPluginHost;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // 専用モード: <id> (1 プロセス = 1 プラグイン)。共有モード: --shared <受付 id> (複数のプラグインを 1 プロセスで)
        bool shared = args.Length == 2 && args[0] == "--shared";
        if (args.Length != 1 && !shared) return 1;
        try
        {
            return shared ? PluginHostServer.RunShared(args[1]) : PluginHostServer.Run(args[0]);
        }
        catch
        {
            return 2;
        }
    }
}

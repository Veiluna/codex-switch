using System;
using System.IO;
using System.Threading;

internal static class UpdateDesktopFixture
{
    public static int Main()
    {
        string root = Environment.GetEnvironmentVariable("CODEX_HOME");
#if OLD
        using (var stop = EventWaitHandle.OpenExisting(Environment.GetEnvironmentVariable("UPDATE_TEST_STOP")))
            return stop.WaitOne(45000) ? 0 : 1;
#else
        File.AppendAllText(Path.Combine(root, "restarts.txt"), typeof(UpdateDesktopFixture).Assembly.Location + Environment.NewLine);
        return 0;
#endif
    }
}

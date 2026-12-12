using System;
using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;

namespace CodexSwitch.Setup
{
    internal static class SetupProgram
    {
        private static string Usage { get { return Path.GetFileName(Application.ExecutablePath) + " [install [--quiet] [--components desktop|cli|desktop,cli] | uninstall [--quiet] | update --pid PID --started TICKS --desktop EXE --ready TOKEN]"; } }
        internal static void RunUpdate(string[] args, InstallService service, Action handoffAccepted = null)
        {
            int pid;
            long started;
            Guid token;
            if (args.Length != 9 || args[0] != "update" || args[1] != "--pid" || args[3] != "--started" || args[5] != "--desktop" || args[7] != "--ready" ||
                !Int32.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out pid) || pid <= 0 ||
                !Int64.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out started) || started <= 0 ||
                !Guid.TryParseExact(args[8], "N", out token) || token.ToString("N") != args[8])
                throw new ArgumentException("更新参数无效。");

            string desktop = args[6];
            using (var ready = EventWaitHandle.OpenExisting(@"Local\CodexSwitch.UpdateReady." + args[8]))
            using (var approve = EventWaitHandle.OpenExisting(@"Local\CodexSwitch.UpdateApprove." + args[8]))
            using (var source = Process.GetProcessById(pid)) {
                // Retain a process handle before inspecting its identity or waiting for exit.
                if (source.Handle == IntPtr.Zero || source.HasExited || source.StartTime.ToUniversalTime().Ticks != started ||
                    !String.Equals(source.MainModule.FileName, desktop, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("无法确认发起更新的桌面程序，请重试。");
                service.Update(desktop, delegate {
                    if (source.HasExited) throw new InvalidOperationException("发起更新的桌面程序已退出。");
                    // A later, unrelated desktop exit must never authorize installation.
                    if (!ready.Set() || !approve.WaitOne(30000))
                        throw new InvalidOperationException("未收到桌面程序的更新确认，更新已停止。");
                    if (handoffAccepted != null) handoffAccepted();
                    if (!source.WaitForExit(30000)) throw new InvalidOperationException("等待桌面程序退出超时，更新已停止。");
                });
            }
        }
        internal static bool TryParseArguments(string[] args, out bool uninstall, out bool quiet, out bool help, out InstallComponents? components)
        {
            uninstall = false; quiet = false; help = false; components = null;
            if (args.Length == 0) return true;
            if (args.Length == 1 && (args[0] == "--help" || args[0] == "-h")) { help = true; return true; }
            uninstall = args[0] == "uninstall";
            if (!uninstall && args[0] != "install") return false;
            for (int i = 1; i < args.Length; i++) {
                if (args[i] == "--quiet" && !quiet) quiet = true;
                else if (args[i] == "--components" && !uninstall && !components.HasValue && i + 1 < args.Length) {
                    try { components = InstallService.ParseComponents(args[++i]); }
                    catch (InvalidOperationException) { return false; }
                } else return false;
            }
            return true;
        }
        [STAThread]
        internal static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "update") {
                bool accepted = false;
                try {
                    var service = new InstallService();
                    RunUpdate(args, service, delegate { accepted = true; });
                    if (!String.IsNullOrEmpty(service.UpdateCleanupWarning)) Console.Error.WriteLine(service.UpdateCleanupWarning);
                    return 0;
                }
                catch (ArgumentException error) { Console.Error.WriteLine(error.Message); return 2; }
                catch (Exception error) {
                    if (accepted) MessageBox.Show(error.Message, "Codex Switch 更新", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    else Console.Error.WriteLine(error.Message);
                    return 1;
                }
            }
            bool uninstall, quiet, help;
            InstallComponents? components;
            if (!TryParseArguments(args, out uninstall, out quiet, out help, out components)) {
                Console.Error.WriteLine("参数无效。用法：" + Usage);
                return 2;
            }
            if (help) { Console.WriteLine(Usage); return 0; }
            try
            {
                var service = new InstallService();
                if (!quiet)
                    return SetupForm.Run(service, uninstall, components);
                if (uninstall) service.Uninstall(); else if (components.HasValue) service.Install(components.Value); else service.Install();
                Console.WriteLine(uninstall ? "Codex Switch 已卸载。" : "Codex Switch 已安装。");
                return 0;
            }
            catch (Exception ex)
            {
                if (quiet) Console.Error.WriteLine(ex.Message);
                else MessageBox.Show(ex.Message, "Codex Switch 安装程序", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}

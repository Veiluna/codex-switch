using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace CodexSwitch
{
    internal sealed class UpdateHandoff
    {
        private readonly string root;
        private readonly int timeout;

        internal UpdateHandoff(string root, int timeout = 15000)
        {
            // The installer allows 30 seconds for approval, then starts a separate exit timer.
            if (timeout <= 0 || timeout > 15000) throw new ArgumentOutOfRangeException("timeout");
            this.root = root;
            this.timeout = timeout;
        }

        internal UpdateApproval Start(string installer)
        {
            string token = Guid.NewGuid().ToString("N");
            bool created;
            using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset,
                @"Local\CodexSwitch.UpdateReady." + token, out created))
            using (var desktop = Process.GetCurrentProcess())
            {
                if (!created) throw new InvalidOperationException();
                var start = new ProcessStartInfo(installer) {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(installer),
                    Arguments = String.Format(CultureInfo.InvariantCulture,
                        "update --pid {0} --started {1} --desktop \"{2}\" --ready {3}",
                        desktop.Id, desktop.StartTime.ToUniversalTime().Ticks, desktop.MainModule.FileName, token)
                };
                start.EnvironmentVariables["CODEX_HOME"] = root;
                var approval = new UpdateApproval(token, timeout);
                try
                {
                    approval.Launch(start, ready);
                    return approval;
                }
                catch { approval.Dispose(); throw; }
            }
        }
    }

    // Keep the original process handle and the approval event alive until the UI can close.
    internal sealed class UpdateApproval : IDisposable
    {
        private readonly EventWaitHandle approve;
        private readonly int timeout;
        private readonly Stopwatch elapsed = new Stopwatch();
        private Process child;
        private bool approved;

        internal UpdateApproval(string token, int timeout)
        {
            this.timeout = timeout;
            bool created;
            approve = new EventWaitHandle(false, EventResetMode.ManualReset,
                @"Local\CodexSwitch.UpdateApprove." + token, out created);
            if (!created) { approve.Dispose(); throw new InvalidOperationException(); }
        }

        internal void Launch(ProcessStartInfo start, EventWaitHandle ready)
        {
            elapsed.Start();
            child = Process.Start(start);
            if (child == null) throw new InvalidOperationException();
            while (!child.HasExited)
            {
                if (elapsed.ElapsedMilliseconds >= timeout) throw new TimeoutException();
                if (ready.WaitOne(100)) return;
            }
            throw new InvalidOperationException();
        }

        internal bool TryApprove()
        {
            try
            {
                if (approved || child == null || child.HasExited || elapsed.ElapsedMilliseconds >= timeout) return false;
                approved = approve.Set();
                return approved;
            }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

        public void Dispose()
        {
            approve.Dispose();
            if (child == null) return;
            try
            {
                if (!approved && !child.HasExited)
                {
                    child.Kill();
                    if (!child.WaitForExit(2000)) throw new TimeoutException();
                }
            }
            finally { child.Dispose(); child = null; }
        }
    }
}

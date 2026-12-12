using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace CodexSwitch
{
    internal sealed class UpdatePanel : TableLayoutPanel
    {
        private const string CheckError = "无法检查更新，请稍后重试。";
        private readonly Func<ReleaseCheckResult> check;
        private readonly Func<ReleaseArtifact, Action<long, long>, CancellationToken, VerifiedInstaller> download;
        private readonly Func<string, UpdateApproval> handoff;
        private readonly Action<bool> setBusy;
        private readonly Label status;
        private readonly Button checkButton, downloadButton, cancelButton, dismissButton;
        private readonly System.Windows.Forms.Timer hideTimer = new System.Windows.Forms.Timer { Interval = 4000 };
        private ReleaseCheckResult result;
        private CancellationTokenSource pending;
        private bool handingOff, closeAfterCancel;

        internal bool InProgress { get { return pending != null; } }

        internal UpdatePanel(Func<ReleaseCheckResult> check,
            Func<ReleaseArtifact, Action<long, long>, CancellationToken, VerifiedInstaller> download,
            Func<string, UpdateApproval> handoff, Action<bool> setBusy)
        {
            this.check = check;
            this.download = download;
            this.handoff = handoff;
            this.setBusy = setBusy;
            Dock = DockStyle.Fill;
            BackColor = NativeStyle.Surface;
            Padding = new Padding(20, 0, 24, 0);
            Margin = new Padding(0, 0, 0, 1);
            ColumnCount = 7;
            RowCount = 1;
            for (int column = 0; column < ColumnCount; column++)
                ColumnStyles.Add(column == 2 ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.AutoSize));
            RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var brand = NativeStyle.Label("Codex Switch", 15, true);
            brand.Name = "BrandLabel";
            brand.AutoSize = true;
            brand.TextAlign = ContentAlignment.MiddleLeft;
            Controls.Add(brand, 0, 0);
            var version = NativeStyle.Label(ReleaseCheck.CurrentVersion == null ? "版本未知" : "v" + ReleaseCheck.CurrentVersion, 9, false);
            version.Name = "CurrentVersionLabel";
            version.AutoSize = true;
            version.TextAlign = ContentAlignment.MiddleLeft;
            version.Margin = new Padding(8, 2, 0, 0);
            Controls.Add(version, 1, 0);

            status = NativeStyle.Label("", 10, false);
            status.Name = "UpdateStatus";
            status.TextAlign = ContentAlignment.MiddleRight;
            status.Margin = new Padding(12, 0, 8, 0);
            status.AutoEllipsis = true;
            status.Visible = false;
            Controls.Add(status, 2, 0);

            downloadButton = NativeStyle.Button("DownloadUpdateButton", "立即更新", true);
            downloadButton.AccessibleDescription = "下载并校验安装器，更新后自动重启 Codex Switch";
            downloadButton.Anchor = AnchorStyles.Right;
            downloadButton.Size = new Size(88, 32);
            downloadButton.Margin = Padding.Empty;
            downloadButton.Visible = false;
            Controls.Add(downloadButton, 3, 0);
            cancelButton = NativeStyle.TextButton("CancelUpdateButton", "取消下载", BackColor, NativeStyle.Primary);
            cancelButton.Visible = false;
            Controls.Add(cancelButton, 4, 0);
            dismissButton = NativeStyle.TextButton("DismissUpdateButton", "收起", BackColor, NativeStyle.Muted);
            dismissButton.AccessibleName = "收起更新提示";
            dismissButton.Margin = new Padding(6, 0, 0, 0);
            dismissButton.Visible = false;
            Controls.Add(dismissButton, 5, 0);
            // Keep this last column fixed so another click cannot trigger an installation.
            checkButton = NativeStyle.TextButton("CheckUpdateButton", "检查更新", BackColor, NativeStyle.Primary);
            checkButton.Margin = new Padding(8, 0, 0, 0);
            checkButton.MinimumSize = new Size(84, 32);
            Controls.Add(checkButton, 6, 0);
            checkButton.Click += delegate { StartCheck(); };
            downloadButton.Click += delegate { Download(); };
            cancelButton.Click += delegate { Cancel(false); };
            dismissButton.Click += delegate {
                if (dismissButton.Focused) checkButton.Focus();
                ClearResult();
            };
            hideTimer.Tick += delegate {
                hideTimer.Stop();
                if (result != null && result.Status == ReleaseCheckStatus.UpToDate) ClearResult();
            };
        }

        private void ClearResult()
        {
            hideTimer.Stop();
            result = null;
            status.Visible = downloadButton.Visible = dismissButton.Visible = false;
            status.Text = "";
        }

        private void StartCheck()
        {
            if (!checkButton.Enabled || !IsHandleCreated) return;
            ClearResult();
            checkButton.Enabled = false;
            status.ForeColor = NativeStyle.Muted;
            status.Text = "正在检查更新…";
            status.Visible = true;

            var worker = new Thread(delegate()
            {
                ReleaseCheckResult checkedRelease;
                try { checkedRelease = check(); }
                catch { checkedRelease = null; }
                var completed = checkedRelease ?? new ReleaseCheckResult(ReleaseCheckStatus.Error, ReleaseCheck.CurrentVersion, null, null, CheckError);
                try
                {
                    BeginInvoke((MethodInvoker)delegate {
                        if (IsDisposed || Disposing) return;
                        result = completed;
                        ShowResult();
                        checkButton.Enabled = true;
                    });
                }
                catch (InvalidOperationException) { } // The panel's handle can disappear during window close.
            });
            worker.IsBackground = true;
            worker.Start();
        }

        private void ShowResult()
        {
            bool available = result.Status == ReleaseCheckStatus.UpdateAvailable && ReleaseCheck.IsOfficialArtifact(result.Artifact);
            bool upToDate = result.Status == ReleaseCheckStatus.UpToDate;
            string detail = result.ErrorMessage ?? CheckError;
            if (available) detail = "发现新版本";
            else if (result.Status == ReleaseCheckStatus.UpdateAvailable) detail = "缺少校验信息，请重新检查。";
            else if (upToDate) detail = "已是最新版本。";
            ShowStatus(detail, !available && !upToDate);
            // Measure after inheriting the form font. Reserve the cancel hit area beside
            // the download button so a second click never starts or cancels a download.
            if (available) dismissButton.MinimumSize = cancelButton.PreferredSize;
            downloadButton.Visible = available;
            dismissButton.Visible = !upToDate;
            if (upToDate) hideTimer.Start();
        }

        private void ShowStatus(string detail, bool error = false)
        {
            status.ForeColor = error ? NativeStyle.Error : NativeStyle.Muted;
            string target = result.Status == ReleaseCheckStatus.UpdateAvailable && result.LatestVersion != null
                ? "v" + result.LatestVersion : "";
            status.Text = target.Length == 0 ? detail : target + "  ·  " + detail;
        }

        internal void Cancel(bool close)
        {
            if (!InProgress || handingOff) return;
            closeAfterCancel |= close;
            cancelButton.Enabled = false;
            ShowStatus("正在取消更新…");
            pending.Cancel();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                hideTimer.Dispose();
                if (InProgress && !handingOff) pending.Cancel();
            }
            base.Dispose(disposing);
        }

        private void Download()
        {
            if (InProgress || !downloadButton.Enabled || !downloadButton.Visible || !IsHandleCreated) return;
            var asset = result.Artifact;
            pending = new CancellationTokenSource();
            var request = pending;
            setBusy(true);
            checkButton.Enabled = downloadButton.Visible = dismissButton.Visible = false;
            cancelButton.Enabled = cancelButton.Visible = true;
            ShowStatus("正在下载 0%");
            ThreadPool.QueueUserWorkItem(delegate { RunUpdate(asset, request); });
        }

        private void RunUpdate(ReleaseArtifact asset, CancellationTokenSource request)
        {
            VerifiedInstaller installer = null;
            UpdateApproval approval = null;
            try
            {
                Action<long, long> progress = (received, total) => BeginInvoke((MethodInvoker)delegate {
                    if (IsDisposed || Disposing || pending != request || handingOff || request.IsCancellationRequested) return;
                    ShowStatus(received == total ? "正在校验安装包…" : "正在下载 " + received * 100 / total + "%");
                });
                installer = download(asset, progress, request.Token);
                request.Token.ThrowIfCancellationRequested();
                Invoke((MethodInvoker)delegate {
                    request.Token.ThrowIfCancellationRequested();
                    if (IsDisposed || Disposing || pending != request) throw new OperationCanceledException();
                    handingOff = true;
                    cancelButton.Visible = false;
                    ShowStatus("正在等待安装器就绪…");
                });
                approval = handoff(installer.Path);
                BeginInvoke((MethodInvoker)delegate {
                    // Readiness can expire while this callback sits in the UI queue.
                    if (!IsDisposed && !Disposing && pending == request && !request.IsCancellationRequested &&
                        approval.TryApprove())
                    {
                        installer.MarkHandedOff();
                        installer.Dispose();
                        approval.Dispose();
                        FinishUpdate(request, true);
                    }
                    else ThreadPool.QueueUserWorkItem(delegate { AbortUpdate(request, installer, approval); });
                });
            }
            catch { AbortUpdate(request, installer, approval); }
        }

        private void AbortUpdate(CancellationTokenSource request, VerifiedInstaller installer, UpdateApproval approval)
        {
            try
            {
                using (installer) { if (approval != null) approval.Dispose(); }
            }
            catch { } // Never expose paths, URLs or child-process diagnostics.
            try { BeginInvoke((MethodInvoker)delegate { FinishUpdate(request, false); }); }
            catch (InvalidOperationException) { request.Dispose(); }
        }

        private void FinishUpdate(CancellationTokenSource request, bool approved)
        {
            if (IsDisposed || Disposing || pending != request) { request.Dispose(); return; }
            if (request.IsCancellationRequested) ShowStatus("已取消更新。");
            else if (!approved) ShowStatus(handingOff ? "安装器未就绪，请重试。" : "下载或校验失败，请重试。", true);
            pending = null;
            request.Dispose();
            handingOff = false;
            cancelButton.Visible = false;
            setBusy(false);
            if (approved || closeAfterCancel) FindForm().Close();
            else checkButton.Enabled = downloadButton.Visible = dismissButton.Visible = true;
        }
    }
}

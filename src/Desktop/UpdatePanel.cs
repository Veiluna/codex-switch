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
        private readonly Button checkButton, downloadButton, cancelButton;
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
            Dock = DockStyle.Top;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = Padding.Empty;
            ColumnCount = 1;
            RowCount = 4;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var brandRow = new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=2, RowCount=1, Margin=Padding.Empty };
            brandRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            brandRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            brandRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var brand = NativeStyle.Label("Codex Switch", 15, true);
            brand.Name = "BrandLabel";
            brand.Dock = DockStyle.Top;
            brand.Height = 32;
            brand.TextAlign = ContentAlignment.MiddleLeft;
            checkButton = TextButton("CheckUpdateButton", "检查更新");
            brandRow.Controls.Add(brand, 0, 0);
            brandRow.Controls.Add(checkButton, 1, 0);
            Controls.Add(brandRow, 0, 0);

            status = NativeStyle.Label("", 10, false);
            status.Name = "UpdateStatus";
            status.Dock = DockStyle.Top;
            status.AutoSize = true;
            status.Padding = new Padding(0, 0, 0, 6);
            status.Visible = false;
            Controls.Add(status, 0, 1);
            SizeChanged += delegate { status.MaximumSize = new Size(ClientSize.Width, 0); };

            downloadButton = TextButton("DownloadUpdateButton", "立即更新");
            downloadButton.AccessibleDescription = "下载并校验安装器，更新后自动重启 Codex Switch";
            downloadButton.Anchor = AnchorStyles.Left;
            downloadButton.Margin = new Padding(0, 0, 0, 8);
            downloadButton.Visible = false;
            Controls.Add(downloadButton, 0, 2);
            cancelButton = TextButton("CancelUpdateButton", "取消下载");
            cancelButton.Anchor = AnchorStyles.Left;
            cancelButton.Margin = downloadButton.Margin;
            cancelButton.Visible = false;
            Controls.Add(cancelButton, 0, 3);
            checkButton.Click += delegate { StartCheck(); };
            downloadButton.Click += delegate { Download(); };
            cancelButton.Click += delegate { Cancel(false); };
        }

        private static Button TextButton(string name, string text)
        {
            var button = new Button
            {
                Name = name,
                Text = text,
                AccessibleName = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(0, 32),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Margin = Padding.Empty,
                BackColor = NativeStyle.Sidebar,
                ForeColor = NativeStyle.Primary
            };
            if (SystemInformation.HighContrast) button.FlatStyle = FlatStyle.System;
            else
            {
                button.FlatStyle = FlatStyle.Flat;
                button.FlatAppearance.BorderSize = 0;
                button.FlatAppearance.BorderColor = NativeStyle.Primary;
                button.FlatAppearance.MouseOverBackColor = Color.FromArgb(228, 233, 239);
                button.FlatAppearance.MouseDownBackColor = Color.FromArgb(217, 225, 233);
                button.GotFocus += delegate { button.FlatAppearance.BorderSize = 1; };
                button.LostFocus += delegate { button.FlatAppearance.BorderSize = 0; };
            }
            return button;
        }

        private void StartCheck()
        {
            if (!checkButton.Enabled || !IsHandleCreated) return;
            checkButton.Enabled = false;
            result = null;
            downloadButton.Visible = false;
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
            if (available) detail = "有新版本可用。";
            else if (result.Status == ReleaseCheckStatus.UpdateAvailable) detail = "缺少校验信息，请重新检查。";
            else if (upToDate) detail = "已是最新版本。";
            ShowStatus(detail, !available && !upToDate);
            downloadButton.Visible = available;
        }

        private void ShowStatus(string detail, bool error = false)
        {
            status.ForeColor = error ? NativeStyle.Error : NativeStyle.Muted;
            status.Text = detail + Environment.NewLine + "当前版本 " + (result.CurrentVersion ?? "未知") +
                Environment.NewLine + "最新版本 " + (result.LatestVersion ?? "未知");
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
            if (disposing && InProgress && !handingOff) pending.Cancel();
            base.Dispose(disposing);
        }

        private void Download()
        {
            if (InProgress || !downloadButton.Enabled || !downloadButton.Visible || !IsHandleCreated) return;
            var asset = result.Artifact;
            pending = new CancellationTokenSource();
            var request = pending;
            setBusy(true);
            checkButton.Enabled = downloadButton.Visible = false;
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
            else checkButton.Enabled = downloadButton.Visible = true;
        }
    }
}

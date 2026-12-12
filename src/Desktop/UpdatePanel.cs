using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace CodexSwitch
{
    internal sealed class UpdatePanel : TableLayoutPanel
    {
        private const string CheckError = "无法检查更新，请稍后重试。";
        private readonly Func<ReleaseCheckResult> check;
        private readonly Action<string> openBrowser;
        private readonly Label status;
        private readonly Button checkButton, downloadButton;
        private ReleaseCheckResult result;

        internal UpdatePanel(Func<ReleaseCheckResult> check, Action<string> openBrowser)
        {
            this.check = check;
            this.openBrowser = openBrowser;
            Dock = DockStyle.Top;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = Padding.Empty;
            ColumnCount = 1;
            RowCount = 3;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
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

            downloadButton = TextButton("DownloadUpdateButton", "下载安装包");
            downloadButton.AccessibleDescription = "在默认浏览器中下载安装包";
            downloadButton.Anchor = AnchorStyles.Left;
            downloadButton.Margin = new Padding(0, 0, 0, 8);
            downloadButton.Visible = false;
            Controls.Add(downloadButton, 0, 2);
            checkButton.Click += delegate { StartCheck(); };
            downloadButton.Click += delegate { Download(); };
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

        private void ShowResult(string browserError = null)
        {
            bool available = result.Status == ReleaseCheckStatus.UpdateAvailable && !String.IsNullOrEmpty(result.DownloadUrl);
            bool upToDate = result.Status == ReleaseCheckStatus.UpToDate;
            string detail = result.ErrorMessage ?? CheckError;
            if (available) detail = "有新版本可用。";
            else if (upToDate) detail = "已是最新版本。";
            string current = result.CurrentVersion ?? "未知";
            string latest = result.LatestVersion ?? "未知";
            status.ForeColor = (!available && !upToDate) || browserError != null ? NativeStyle.Error : NativeStyle.Muted;
            status.Text = (browserError ?? detail) + Environment.NewLine + "当前版本 " + current + Environment.NewLine + "最新版本 " + latest;
            downloadButton.Visible = available;
        }

        private void Download()
        {
            var selected = result;
            if (selected == null || selected.Status != ReleaseCheckStatus.UpdateAvailable || String.IsNullOrEmpty(selected.DownloadUrl)) return;
            string browserError = null;
            try { openBrowser(selected.DownloadUrl); }
            catch { browserError = "无法打开浏览器，请重试下载。"; }
            if (!IsDisposed && !Disposing && result == selected) ShowResult(browserError);
        }

        internal static void OpenBrowser(string url)
        {
            using (Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { }
        }
    }
}

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CodexSwitch
{
    internal static class NativeUiTests
    {
        private static int checks;
        [DllImport("user32.dll",EntryPoint="GetWindowLongW")] private static extern int GetWindowLong(IntPtr window,int index);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window,IntPtr device,int flags);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window,out RectangleEdges edges);
        [StructLayout(LayoutKind.Sequential)] private struct RectangleEdges { internal int Left,Top,Right,Bottom; }
        private static void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
        private static void CheckFullyVisible(RichTextBox text,string message)
        {
            var first=text.GetPositionFromCharIndex(0); var last=text.GetPositionFromCharIndex(Math.Max(0,text.TextLength-1));
            Check(first.Y>=0 && last.Y+text.Font.Height<=text.ClientSize.Height,message+" (first="+first+", last="+last+", height="+text.Height+", line="+text.Font.Height+")");
        }
        private static void Capture(Form form,string path)
        {
            form.Activate(); form.Refresh(); Application.DoEvents(); Thread.Sleep(150); Application.DoEvents();
            // PrintWindow renders this DPI-unaware process in its logical client coordinates.
            // Capture only the test window's own rendering, never pixels from another foreground app.
            RectangleEdges client; GetClientRect(form.Handle,out client);
            using(var image=new Bitmap(client.Right-client.Left,client.Bottom-client.Top))
            {
                using(var graphics=Graphics.FromImage(image))
                {
                    IntPtr device=graphics.GetHdc();
                    try { Check(PrintWindow(form.Handle,device,1),"窗口自身截图失败"); }
                    finally { graphics.ReleaseHdc(device); }
                }
                image.Save(path);
            }
        }
        private static string ArtifactPath(string path,string suffix)
        { return System.IO.Path.Combine(Environment.GetEnvironmentVariable("CODEX_SWITCH_UI_EXTRA_ARTIFACTS")??System.IO.Path.GetDirectoryName(path),System.IO.Path.GetFileNameWithoutExtension(path)+suffix+".png"); }
        private static void PumpUntil(Func<bool> predicate)
        {
            DateTime end = DateTime.UtcNow.AddSeconds(8);
            while (!predicate() && DateTime.UtcNow < end) { Application.DoEvents(); Thread.Sleep(10); }
            Check(predicate(), "等待界面结果超时");
        }
        private static void RaiseActivated(Form form)
        { typeof(Form).GetMethod("OnActivated",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(form,new object[]{EventArgs.Empty}); }
        private sealed class FakeService : IDesktopAccounts
        {
            public bool CurrentReadFailed { get; set; }
            internal CatalogEntry[] Entries;
            internal int ListCount, SwitchCount, SaveCount, DeleteCount;
            internal string Target, DeletedSnapshot, SwitchedSnapshot;
            internal string SwitchMessage;
            internal OperationResult SwitchResult;
            internal bool FailList, DelaySwitch, LastApproved;
            internal string[] ConfirmPhases, ConfirmTargets;
            internal volatile bool[] ApprovalResults;
            internal Func<string,string,bool> LastApproval;
            internal Action BeforeApprovals;
            internal readonly ManualResetEvent Release = new ManualResetEvent(false);
            public CatalogEntry[] List() { ListCount++; if (FailList) throw new Exception("synthetic"); return Entries; }
            public OperationResult Save(string name) { SaveCount++; return new OperationResult(SaveCount > 1, "Saved", SaveCount > 1 ? "已保存" : "名称已存在"); }
            public OperationResult Delete(string name, string snapshot) { DeleteCount++; DeletedSnapshot = snapshot; return new OperationResult(true, "Deleted", "已删除"); }
            public OperationResult Switch(string name,string snapshot,Func<string,string,bool> confirm)
            {
                SwitchedSnapshot=snapshot;
                Check(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "切换服务必须在STA线程");
                Target=name; LastApproval=confirm; Interlocked.Increment(ref SwitchCount);
                if (DelaySwitch) Release.WaitOne(6000);
                if(BeforeApprovals!=null) BeforeApprovals();
                LastApproved=true;
                var results=new bool[ConfirmPhases==null?0:ConfirmPhases.Length];
                for(int index=0;index<results.Length;index++)
                {
                    results[index]=confirm(ConfirmPhases[index],ConfirmTargets==null?name:ConfirmTargets[index]);
                    LastApproved&=results[index];
                }
                ApprovalResults=results;
                return SwitchResult??new OperationResult(LastApproved, LastApproved ? "Switched" : "Cancelled", SwitchMessage??(LastApproved ? "切换完成" : "已取消切换"));
            }
            public void Dispose() { Release.Dispose(); }
        }
        private static CatalogEntry Entry(string name, bool current, bool saved)
                { return new CatalogEntry { Name = name, IsCurrent = current, IsSaved = saved, SnapshotId = "snapshot-"+name, AccountId = "fixture-"+name, QuotaText = "5小时窗口：上次剩余 0%", Windows = new QuotaWindow[0] }; }
        private static MainForm AccountsForm(FakeService service)
        {
            return new MainForm(service,delegate { return null; },delegate { throw new InvalidOperationException(); },delegate { throw new InvalidOperationException(); });
        }
        private static void CheckApprovals(MainForm form,FakeService fake,string[] phases,bool[] expected,string[] targets=null)
        {
            fake.ConfirmPhases=phases; fake.ConfirmTargets=targets;
            ((Button)form.Controls.Find("SwitchButton",true)[0]).PerformClick();
            Check(form.OperationBusy,"点击切换按钮未启动操作");
            PumpUntil(delegate { return !form.OperationBusy; });
            Check(fake.ApprovalResults!=null && fake.ApprovalResults.Length==expected.Length,"授权回调未完成");
            for(int index=0;index<expected.Length;index++)
                Check(fake.ApprovalResults[index]==expected[index],"阶段 "+(phases[index]??"<null>")+" 在第 "+index+" 步返回错误");
        }
        private static void CheckSwitchRisk(MainForm form)
        {
            var risk=(Label)form.Controls.Find("SwitchRiskLabel",true)[0];
            var button=(Button)form.Controls.Find("SwitchButton",true)[0];
            Check(risk.Visible && risk.Text.Contains("正常退出") && risk.Text.Contains("超时会自动强制结束") &&
                risk.Text.Contains("中断任务") && risk.Text.Contains("丢失未保存的内容"),"切换前未完整提示正常退出超时后自动强制结束、任务中断和未保存内容丢失");
            var size=TextRenderer.MeasureText(risk.Text,risk.Font,new Size(risk.Width-1,Int32.MaxValue),TextFormatFlags.NoPadding|TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix);
            var buttonOrigin=button.PointToScreen(Point.Empty); var riskOrigin=risk.PointToScreen(Point.Empty);
            Check(size.Width<=risk.Width-1 && size.Height<=risk.Height && buttonOrigin.Y>=riskOrigin.Y+risk.Height && buttonOrigin.Y-riskOrigin.Y-risk.Height<=button.Height,"切换风险提示被裁切或离开了切换按钮");
            Check(button.AccessibleDescription==risk.Text && form.AccountList.AccessibleDescription.Contains(risk.Text),"切换风险提示不能通过键盘入口读取");
        }
        private static Rectangle ScreenBounds(Control control)
        { return control.RectangleToScreen(control.ClientRectangle); }
        private static void CheckAccountLayout(MainForm form)
        {
            var heading=ScreenBounds(form.DetailName);
            var link=ScreenBounds(form.Controls.Find("ViewFullDetailsButton",true)[0]);
            var remove=ScreenBounds(form.Controls.Find("DeleteButton",true)[0]);
            var activate=ScreenBounds(form.Controls.Find("SwitchButton",true)[0]);
            var sidebar=ScreenBounds(form.AccountList);
            var save=ScreenBounds(form.Controls.Find("SaveButton",true)[0]);
            Check(save.Bottom<=ScreenBounds(form.SearchInput).Top && save.Right==sidebar.Right &&
                ScreenBounds(form).Bottom-sidebar.Bottom<40,"保存当前登录应在搜索框右上方，列表应延伸至侧栏底部");
            var accounts=ScreenBounds(form.Controls.Find("AccountsLabel",true)[0]);
            Check(accounts.Right<=save.Left && accounts.Top<save.Bottom && accounts.Bottom>save.Top,"账号标题与保存按钮应并排");
            Check(heading.Right<=link.Left && link.Top>=heading.Top && link.Bottom<=heading.Bottom,
                "完整详情入口应与所选账号标题并排");
            Check(remove.Right+activate.Width<=activate.Left && remove.Top==activate.Top && remove.Left==heading.Left,
                "删除应与右侧切换操作拉开距离，并对齐左侧正文");
            var hint=form.Controls.Find("SwitchShortcutLabel",true);
            Check(hint.Length==1 && hint[0].Visible && hint[0].Text.Contains("列表") && hint[0].Text.Contains("Enter")
                && ScreenBounds(hint[0]).Right<=activate.Left,"需显示列表切换快捷键且不遮挡主按钮");
            var count=ScreenBounds(form.Controls.Find("CountLabel",true)[0]);
            var current=ScreenBounds(form.Controls.Find("CurrentLoginLabel",true)[0]);
            Check(count.Top==current.Top && !count.IntersectsWith(current) && count.Bottom<=sidebar.Top &&
                ScreenBounds(form.SearchInput).Bottom<=count.Top,"搜索、账号计数和登录状态应紧凑排列在列表上方");
            Check(ScreenBounds(form).Contains(activate) && ScreenBounds(form).Contains(link) &&
                ScreenBounds(form).Contains(ScreenBounds(form.Controls.Find("SaveButton",true)[0])),
                "主操作或保存按钮未完整显示");
        }
        private static void RunSwitchApprovalTests()
        {
            var target=Entry("approval-target",false,true);
            var fake=new FakeService { Entries=new[]{Entry("approval-current",true,true),target} };
            using(var form=AccountsForm(fake))
            {
                form.Show(); Application.DoEvents(); form.SelectEntry(target.Name);
                CheckAccountLayout(form);
                CheckSwitchRisk(form);
                form.Size=form.MinimumSize; form.PerformLayout(); Application.DoEvents();
                CheckAccountLayout(form);
                CheckSwitchRisk(form);
                CheckApprovals(form,fake,new[]{"Close","Close"},new[]{true,false});
                CheckApprovals(form,fake,new[]{"Force","Close"},new[]{false,false});
                CheckApprovals(form,fake,new[]{null,"Close"},new[]{false,false});
                CheckApprovals(form,fake,new[]{"Unexpected","Close"},new[]{false,false});
                CheckApprovals(form,fake,new[]{"Close","Close"},new[]{false,false},new[]{"other-target",target.Name});
                CheckApprovals(form,fake,new[]{"Close","Force","Force"},new[]{true,false,false},new[]{target.Name,"other-target",target.Name});
                CheckApprovals(form,fake,new[]{"Close","Force","Force"},new[]{true,true,false});
                CheckApprovals(form,fake,new[]{"Close","Close","Force"},new[]{true,false,false});
                CheckApprovals(form,fake,new[]{"Close"},new[]{true});
                var previous=fake.LastApproval;
                Check(!previous("Force",target.Name),"已返回的切换授权仍能放行强制结束");
                fake.DelaySwitch=true; fake.ConfirmPhases=new[]{"Close","Force"};
                int nextSwitch=fake.SwitchCount+1;
                string originalSnapshot=target.SnapshotId;
                EventHandler refreshSnapshot=delegate { if(!form.AccountList.Enabled) target.SnapshotId="new-snapshot"; };
                form.AccountList.EnabledChanged+=refreshSnapshot;
                form.AccountList.Focus();
                var key=new KeyEventArgs(Keys.Enter);
                typeof(ListBox).GetMethod("OnKeyDown",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(form.AccountList,new object[]{key});
                Check(key.SuppressKeyPress && form.OperationBusy,"账号列表 Enter 未启动切换或未消费按键");
                PumpUntil(delegate { return fake.SwitchCount==nextSwitch; });
                Check(target.SnapshotId!=originalSnapshot,"测试未在工作线程启动前更换选中的快照");
                form.AccountList.EnabledChanged-=refreshSnapshot;
                Check(!previous("Force",target.Name),"旧授权被下一次切换复用");
                fake.Release.Set(); PumpUntil(delegate { return !form.OperationBusy; });
                Check(fake.LastApproved && fake.Target==target.Name && fake.SwitchedSnapshot==originalSnapshot,"按 Enter 未仅授权触发时的目标快照");
                Check(form.SelectedEntry.Name==target.Name && form.AccountList.Focused,"按 Enter 切换后丢失目标选区或列表焦点");
                target.SnapshotId=null;
                ((Button)form.Controls.Find("SwitchButton",true)[0]).PerformClick();
                Check(!form.OperationBusy && fake.SwitchCount==nextSwitch && form.StatusText.Contains("刷新"),"缺少目标快照时不应向切换服务发出授权");
                target.SnapshotId=originalSnapshot;
            }
            using(var resume=new ManualResetEvent(false))
            {
                fake=new FakeService { Entries=new[]{target}, ConfirmPhases=new[]{"Close","Force"}, BeforeApprovals=delegate { resume.WaitOne(6000); } };
                using(var form=AccountsForm(fake))
                {
                    form.Show(); Application.DoEvents(); form.SelectEntry(target.Name);
                    ((Button)form.Controls.Find("SwitchButton",true)[0]).PerformClick();
                    PumpUntil(delegate { return fake.SwitchCount==1; });
                    form.Dispose(); resume.Set();
                    PumpUntil(delegate { return fake.ApprovalResults!=null; });
                    Check(!fake.ApprovalResults[0] && !fake.ApprovalResults[1],"窗体销毁后仍放行了关闭操作");
                }
            }
        }
        private static void CheckQuotaBar(MainForm form,string label,double? expected)
        {
            var controls=form.Controls.Find("QuotaBars",true);
            Check(controls.Length==1 && controls[0].Visible,"有观测比例时应显示额度条");
            var bars=controls[0];
            int offset=form.QuotaText.Text.IndexOf(label,StringComparison.Ordinal);
            Check(offset>=0,"缺少对应的可复制额度行 "+label);
            int y=form.QuotaText.GetPositionFromCharIndex(offset).Y+form.QuotaText.Font.Height*3/4+
                ScreenBounds(form.QuotaText).Top-ScreenBounds(bars).Top;
            Check(y>=0 && y<bars.Height,"额度条未与摘要对齐");
            using(var pixels=new Bitmap(bars.Width,bars.Height))
            {
                bars.DrawToBitmap(pixels,bars.ClientRectangle);
                int track=0,fill=0;
                for(int x=0;x<bars.Width;x++)
                {
                    int color=pixels.GetPixel(x,y).ToArgb();
                    if(color!=NativeStyle.Surface.ToArgb()) track++;
                    if(color==NativeStyle.Primary.ToArgb()) fill++;
                }
                if(expected.HasValue)
                    Check(track>=120 && Math.Abs(fill-track*expected.Value/100)<=4,"额度条应按上次剩余比例绘制 "+label+" "+fill+"/"+track);
                else Check(track==0,"未知比例不得绘制成 0% "+label);
            }
        }
        private static void RunQuotaBarTests()
        {
            var now=DateTimeOffset.UtcNow;
            var account=Entry("额度演示",false,true);
            account.CapturedAtUtc=now.AddMinutes(-10);
            var week=new QuotaWindow { LimitWindowSeconds=604800,UsedPercent=27.5,ResetAtUtc=now.AddDays(1) };
            var shortWindow=new QuotaWindow { LimitWindowSeconds=18000,UsedPercent=100,ResetAtUtc=now.AddMinutes(1),Exhausted=true };
            account.Windows=new[]{shortWindow,week,new QuotaWindow { Label="其他窗口" }};
            using(var form=AccountsForm(new FakeService { Entries=new[]{account,Entry("新账号",false,true)} }))
            {
                form.Show(); Application.DoEvents();
                CheckQuotaBar(form,"周额度",72.5);
                CheckQuotaBar(form,"5 小时额度",0);
                CheckQuotaBar(form,"其他窗口",null);
                form.UpdateReminders(now.AddMinutes(2));
                CheckQuotaBar(form,"5 小时额度",0);
                Check(form.QuotaText.Text.Contains("已到点") && form.QuotaText.Text.Contains("剩余 0%"),"到点不应伪造恢复");
                account.SnapshotFailure="最近更新失败，保留上次记录。"; shortWindow.ResetAtUtc=now.AddMinutes(-1);
                account.QuotaSummary="Credits 余额：未知"; form.RefreshAccounts(account.Name);
                string artifact=Environment.GetEnvironmentVariable("CODEX_SWITCH_UI_ARTIFACT");
                if(!String.IsNullOrEmpty(artifact)) Capture(form,ArtifactPath(artifact,"-mixed"));
                var bars=form.Controls.Find("QuotaBars",true)[0];
                form.SelectEntry("新账号");
                Check(!bars.Visible && !form.QuotaText.Text.Contains("周额度"),"切换到无快照账号后残留额度");
                form.SelectEntry(account.Name);
                form.SearchBox.Text="没有这样的账号";
                Check(!bars.Visible && form.FullDetailsText.Contains("搜索") && !form.QuotaText.Text.Contains("周额度"),"筛选为空后未清除额度与提示");
                form.SearchBox.Clear();
                week.UsedPercent=shortWindow.UsedPercent=null; form.RefreshAccounts(account.Name);
                Check(!bars.Visible && form.QuotaText.Text.Contains("剩余 未知"),"缺少读数不能画成真实零值");
            }
        }
        private static VerifiedInstaller FakeInstaller(bool executable=false)
        {
            string directory=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fixture-cache");
            var cache=ReleaseCache.Open(directory,true);
            string path=Path.Combine(directory,Guid.NewGuid().ToString("N")+"-CodexSwitch-Setup-0.4.7-x64.exe");
            if(executable) File.Copy(Application.ExecutablePath,path);
            else File.WriteAllText(path,"fake-data");
            return new VerifiedInstaller(path,ReleaseCache.OpenInstaller(path),cache);
        }
        private static int InstallerFixture(string[] args)
        {
            string root=Environment.GetEnvironmentVariable("CODEX_HOME");
            Check(args.Length==9 && args[0]=="update" && args[1]=="--pid" && args[3]=="--started" &&
                args[5]=="--desktop" && args[7]=="--ready","交接参数错误");
            using(var desktop=Process.GetProcessById(Int32.Parse(args[2])))
            using(var ready=EventWaitHandle.OpenExisting(@"Local\CodexSwitch.UpdateReady."+args[8]))
            {
                Check(desktop.StartTime.ToUniversalTime().Ticks==Int64.Parse(args[4]) && desktop.MainModule.FileName==args[6],"交接的桌面进程身份错误");
                File.WriteAllText(Path.Combine(root,"started"),Application.ExecutablePath);
                if(File.Exists(Path.Combine(root,"silent"))) { Thread.Sleep(10000); return 2; }
                using(var approve=EventWaitHandle.OpenExisting(@"Local\CodexSwitch.UpdateApprove."+args[8]))
                {
                    if(File.Exists(Path.Combine(root,"early-exit")))
                    {
                        using(var child=Process.GetCurrentProcess()) File.WriteAllText(Path.Combine(root,"pid"),child.Id.ToString());
                        ready.Set();
                        Check(SpinWait.SpinUntil(()=>File.Exists(Path.Combine(root,"stop")),5000),"夹具未收到提前退出请求");
                        return 4;
                    }
                    ready.Set();
                    if(!approve.WaitOne(10000)) return 3;
                    File.WriteAllText(Path.Combine(root,"pending"),Application.ExecutablePath);
                    File.Move(Path.Combine(root,"pending"),Path.Combine(root,"approved"));
                    return 0;
                }
            }
        }
        private static void RunHandoffTests()
        {
            const string url="https://github.com/Veiluna/codex-switch/releases/download/v0.4.7/CodexSwitch-Setup-0.4.7-x64.exe";
            string root=Directory.CreateDirectory(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fake home")).FullName;
            string silent=Path.Combine(root,"silent"), started=Path.Combine(root,"started"), approved=Path.Combine(root,"approved");
            string path=null;
            using(var launching=new ManualResetEvent(false))
            using(var resume=new ManualResetEvent(false))
            using(var ready=new ManualResetEvent(false))
            using(var form=new MainForm(new FakeService { Entries=new[]{Entry("update",true,true)} },
                delegate { return new ReleaseCheckResult(ReleaseCheckStatus.UpdateAvailable,"0.4.6","0.4.7",url,null,
                    new ReleaseArtifact(new Version(0,4,7),"CodexSwitch-Setup-0.4.7-x64.exe",url,100,"sha256:"+new string('a',64))); },
                delegate { var installer=FakeInstaller(true); path=installer.Path; return installer; },
                delegate(string file) {
                    launching.Set();
                    if(!resume.WaitOne(5000)) throw new TimeoutException();
                    var approval=new UpdateHandoff(root,File.Exists(Path.Combine(root,"early-exit")) ? 15000 : 1500).Start(file);
                    ready.Set();
                    return approval;
                }))
            {
                form.Show(); Application.DoEvents();
                var check=(Button)form.Controls.Find("CheckUpdateButton",true)[0];
                var download=(Button)form.Controls.Find("DownloadUpdateButton",true)[0];
                var status=(Label)form.Controls.Find("UpdateStatus",true)[0];
                check.PerformClick(); PumpUntil(delegate { return download.Visible; });
                File.WriteAllText(silent,"");
                resume.Set(); download.PerformClick();
                PumpUntil(delegate { return !form.OperationBusy; });
                Check(File.ReadAllText(started)==path && !ready.WaitOne(0) && !File.Exists(path) && !form.IsDisposed &&
                    status.Text.Contains("重试") && download.Visible,"无 ready 信号时应终止夹具并保留重试");
                File.Delete(silent); launching.Reset(); resume.Reset();
                download.PerformClick(); PumpUntil(delegate { return launching.WaitOne(0); });
                resume.Set();
                Check(ready.WaitOne(5000),"未收到安装器 ready");
                Thread.Sleep(1700); // Keep the UI message queue stalled past the desktop approval deadline.
                PumpUntil(delegate { return form.IsDisposed || !form.OperationBusy; });
                Check(!form.IsDisposed && !File.Exists(approved) && !File.Exists(path) && !File.Exists(path+".handed-off") &&
                    status.Text.Contains("重试") && download.Visible,"迟到的 UI 回调不得关闭窗口、批准安装或标记交接");
                File.WriteAllText(Path.Combine(root,"early-exit"),"");
                launching.Reset(); resume.Reset(); ready.Reset();
                download.PerformClick(); PumpUntil(delegate { return launching.WaitOne(0); });
                resume.Set();
                Check(ready.WaitOne(5000),"提前退出夹具未就绪");
                using(var child=Process.GetProcessById(Int32.Parse(File.ReadAllText(Path.Combine(root,"pid")))))
                {
                    Check(child.Handle!=IntPtr.Zero && child.MainModule.FileName==path,"未绑定本次安装器夹具");
                    File.WriteAllText(Path.Combine(root,"stop"),"");
                    Check(child.WaitForExit(5000) && child.ExitCode==4,"安装器未按约定提前退出");
                }
                PumpUntil(delegate { return form.IsDisposed || !form.OperationBusy; });
                Check(!form.IsDisposed && !File.Exists(path) && !File.Exists(path+".handed-off") &&
                    status.Text.Contains("重试") && download.Visible,"安装器提前退出后不得继续关闭窗口");
                File.Delete(Path.Combine(root,"early-exit"));
                download.PerformClick(); PumpUntil(delegate { return form.IsDisposed; });
                Check(SpinWait.SpinUntil(()=>File.Exists(approved),5000) && File.ReadAllText(approved)==path &&
                    File.Exists(path+".handed-off"),"重试时只有当前安装器可收到交接确认");
            }
        }
        private static void CheckToolbar(MainForm form, Rectangle expectedList)
        {
            var brand=form.Controls.Find("BrandLabel",true)[0];
            var check=form.Controls.Find("CheckUpdateButton",true)[0];
            var bar=ScreenBounds(brand.Parent);
            var client=ScreenBounds(form);
            Check(bar.Left==client.Left && bar.Right==client.Right && bar.Top==client.Top && bar.Height<=64 &&
                ScreenBounds(check).Left>ScreenBounds(form.DetailName).Left,"检查更新应位于固定的全宽顶栏右侧");
            var version=form.Controls.Find("CurrentVersionLabel",true)[0];
            Check(version.Visible && version.Text=="v"+ReleaseCheck.CurrentVersion && ScreenBounds(version).Left>=ScreenBounds(brand).Right &&
                version.Width>=version.PreferredSize.Width,"顶栏品牌旁应显示运行中的版本");
            var status=(Label)form.Controls.Find("UpdateStatus",true)[0];
            if(status.Visible)
                Check(!status.Text.Contains("\n") && !status.Text.Contains("\r") && !status.Text.Contains(ReleaseCheck.CurrentVersion) &&
                    status.Width>=TextRenderer.MeasureText(status.Text,status.Font).Width && bar.Contains(ScreenBounds(status)),
                    "检查结果应在顶栏完整显示一行且不重复当前版本");
            Check(form.RectangleToClient(ScreenBounds(form.AccountList))==expectedList && form.AccountList.Height>=form.AccountList.ItemHeight*2,
                "更新状态改变了账号列表位置或可用高度");
        }
        private static void RunUpdateTests()
        {
            string current=ReleaseCheck.CurrentVersion;
            var installed=new Version(current);
            var next=new Version(installed.Major,installed.Minor,installed.Build+1);
            string fileName="CodexSwitch-Setup-"+next+"-x64.exe";
            string downloadUrl="https://github.com/Veiluna/codex-switch/releases/download/v"+next+"/"+fileName;
            var fake=new FakeService { Entries=new[]{Entry("update-current",true,true),Entry("update-target",false,true)} };
            using(var started=new ManualResetEvent(false))
            using(var release=new ManualResetEvent(false))
            {
                int checkCount=0, downloads=0, handoffs=0, uiThread=Thread.CurrentThread.ManagedThreadId;
                Thread checkThread=null;
                string installerPath=null;
                bool backgroundDownload=false,backgroundLaunch=false,wasLocked=false,cancelled=false;
                Func<ReleaseCheckResult> check=delegate {
                    checkThread=Thread.CurrentThread;
                    int request=Interlocked.Increment(ref checkCount);
                    if(request==1)
                    {
                        started.Set();
                        release.WaitOne(6000);
                    }
                    if(request==2 || request==9) return new ReleaseCheckResult(ReleaseCheckStatus.UpToDate,current,current,null,null);
                    if(request==3) return new ReleaseCheckResult(ReleaseCheckStatus.Error,current,null,null,"暂时无法连接更新服务，请稍后重试。");
                    if(request==4) throw new Exception("synthetic-sensitive-error");
                    if(request==6) return null;
                    if(request==8) return new ReleaseCheckResult(ReleaseCheckStatus.UpdateAvailable,current,next.ToString(),downloadUrl,null);
                    return new ReleaseCheckResult(ReleaseCheckStatus.UpdateAvailable,current,next.ToString(),downloadUrl,null,
                        new ReleaseArtifact(next,fileName,downloadUrl,100,"sha256:"+new string('a',64)));
                };
                Func<ReleaseArtifact,Action<long,long>,CancellationToken,VerifiedInstaller> download=delegate(ReleaseArtifact asset,Action<long,long> progress,CancellationToken token) {
                    backgroundDownload=Thread.CurrentThread.ManagedThreadId!=uiThread && asset.DownloadUrl==downloadUrl;
                    int request=Interlocked.Increment(ref downloads);
                    if(request==1)
                    {
                        progress(42,100);
                        cancelled=token.WaitHandle.WaitOne(6000);
                        // Even if verification finishes just as the user cancels, never launch.
                        progress(100,100);
                    }
                    if(request==2) throw new IOException("synthetic-download-error");
                    if(request==3) { progress(100,100); release.WaitOne(6000); }
                    var installer=FakeInstaller(request==4);
                    installerPath=installer.Path;
                    return installer;
                };
                Func<string,UpdateApproval> handoff=delegate(string path) {
                    backgroundLaunch=Thread.CurrentThread.ManagedThreadId!=uiThread && path==installerPath;
                    try { using(File.OpenWrite(path)) { } }
                    catch(IOException) { wasLocked=true; }
                    if(Interlocked.Increment(ref handoffs)==1) throw new TimeoutException("synthetic-handshake-error");
                    release.WaitOne(6000);
                    return new UpdateHandoff(AppDomain.CurrentDomain.BaseDirectory).Start(path);
                };
                using(var form=new MainForm(fake,check,download,handoff))
                {
                    form.Show(); Application.DoEvents();
                    var checkButton=(Button)form.Controls.Find("CheckUpdateButton",true)[0];
                    var downloadButton=(Button)form.Controls.Find("DownloadUpdateButton",true)[0];
                    var cancelButton=(Button)form.Controls.Find("CancelUpdateButton",true)[0];
                    var status=(Label)form.Controls.Find("UpdateStatus",true)[0];
                    Check(checkButton.Visible && checkButton.TabStop && checkButton.Text=="检查更新" && checkButton.AccessibleName=="检查更新","检查更新应为可使用键盘访问的独立按钮");
                    Check(checkButton.Parent!=form.RefreshButton.Parent && checkButton.FindForm()==form,"检查更新与搜索框的刷新按钮混用");
                    var brand=(Label)form.Controls.Find("BrandLabel",true)[0];
                    Check(checkButton.Parent==brand.Parent && checkButton.Left>=brand.Right && brand.Width>=brand.PreferredWidth,"检查更新应在品牌行右侧且不截断品牌标题");
                    form.SearchBox.Text="update"; form.SelectEntry("update-target");
                    form.RefreshButton.PerformClick(); RaiseActivated(form);
                    var defaultSize=form.Size;
                    var defaultList=form.RectangleToClient(ScreenBounds(form.AccountList));
                    CheckToolbar(form,defaultList);
                    var dismiss=(Button)form.Controls.Find("DismissUpdateButton",true)[0];
                    var checkBounds=checkButton.Bounds;
                    form.Size=form.MinimumSize; Application.DoEvents();
                    var minimumList=form.RectangleToClient(ScreenBounds(form.AccountList));
                    form.Size=defaultSize; Application.DoEvents();
                    Check(checkCount==0 && downloads==0 && !status.Visible && !downloadButton.Visible && !cancelButton.Visible,"启动、刷新账号或激活窗口不得自动检查更新");
                    string accountStatus=form.StatusText;
                    int reads=fake.ListCount;
                    var selected=form.SelectedEntry;
                    try
                    {
                        checkButton.PerformClick();
                        PumpUntil(delegate { return started.WaitOne(0); });
                        Check(checkThread.ManagedThreadId!=uiThread && checkThread.IsBackground,"更新检查必须在可安全退出的后台线程运行");
                        checkButton.PerformClick();
                        Check(checkCount==1 && !checkButton.Enabled && status.Text.Contains("正在检查") && !downloadButton.Visible,"等待期间应显示进度并拒绝重复检查");
                        Check(form.SearchBox.Enabled && form.RefreshButton.Enabled && !form.OperationBusy,"更新检查影响了账号操作");
                        CheckToolbar(form,defaultList);
                        Check(!dismiss.Visible,"检查期间不应有收起入口");
                        form.WindowState=FormWindowState.Minimized; Application.DoEvents();
                        release.Set();
                        Check(checkThread.Join(6000),"更新检查线程没有结束");
                        Application.DoEvents();
                        Check(!form.Visible && form.TrayIcon.Visible && downloads==0,"完成更新检查不应恢复托盘窗口或开始下载");
                        form.TrayIcon.ContextMenuStrip.Items[0].PerformClick(); Application.DoEvents();
                        Check(checkButton.Enabled && downloadButton.Visible && downloadButton.Text=="立即更新" && downloadButton.AccessibleName=="立即更新" &&
                            status.Text.Contains("v"+next) && dismiss.Visible && dismiss.TabStop &&
                            checkButton.Bounds==checkBounds && !checkBounds.IntersectsWith(downloadButton.Bounds),
                            "发现新版应显示目标版本、收起和独立下载入口，避免在检查按钮原位误点更新");
                        CheckToolbar(form,defaultList);
                        Check(form.StatusText==accountStatus && form.SearchBox.Text=="update" && Object.ReferenceEquals(selected,form.SelectedEntry) && fake.ListCount==reads,
                            "更新检查或托盘往返改变了账号选择、搜索、操作状态或读取次数");
                        form.Size=form.MinimumSize; form.PerformLayout(); Application.DoEvents();
                        CheckToolbar(form,minimumList);
                        Check(ScreenBounds(status).Right<=ScreenBounds(downloadButton).Left &&
                            ScreenBounds(brand.Parent).Contains(ScreenBounds(downloadButton)) &&
                            ScreenBounds(brand.Parent).Contains(ScreenBounds(dismiss)),"最小窗口应完整显示更新提示、下载及收起按钮");
                        string artifact=Environment.GetEnvironmentVariable("CODEX_SWITCH_UI_ARTIFACT");
                        if(!String.IsNullOrEmpty(artifact)) Capture(form,ArtifactPath(artifact,"-update"));
                        fake.DelaySwitch=true; form.InvokeSelectedAccount();
                        downloadButton.PerformClick();
                        Check(!downloadButton.Enabled && downloads==0,"账号切换期间不得更新");
                        fake.Release.Set(); PumpUntil(delegate { return !form.OperationBusy; });
                        var updateBounds=ScreenBounds(downloadButton);
                        var minimumCheck=ScreenBounds(checkButton);
                        downloadButton.PerformClick(); downloadButton.PerformClick(); checkButton.PerformClick();
                        PumpUntil(delegate { return status.Text.Contains("42%"); });
                        form.InvokeSelectedAccount(); form.DeleteSelectedAccount();
                        CheckToolbar(form,minimumList);
                        Check(backgroundDownload && downloads==1 && checkCount==1 && cancelButton.Visible && !dismiss.Visible && form.OperationBusy &&
                            !form.RefreshButton.Enabled && !form.AccountList.Enabled && !form.Controls.Find("SaveButton",true)[0].Enabled &&
                            fake.SwitchCount==1 && fake.DeleteCount==0,"下载期间必须阻止重复更新、切换及其他账号操作");
                        var cancelBounds=ScreenBounds(cancelButton);
                        Check(!cancelBounds.IntersectsWith(updateBounds) && !cancelBounds.IntersectsWith(minimumCheck) &&
                            ScreenBounds(checkButton)==minimumCheck && !checkButton.Enabled,
                            "下载期间取消入口不能占用立即更新或检查更新的位置，检查按钮应原位禁用");
                        if(!String.IsNullOrEmpty(artifact)) Capture(form,ArtifactPath(artifact,"-downloading"));
                        cancelButton.PerformClick();
                        PumpUntil(delegate { return !form.OperationBusy; });
                        Check(cancelled && handoffs==0 && installerPath!=null && !File.Exists(installerPath) && status.Text.Contains("已取消") &&
                            downloadButton.Visible && dismiss.Visible && form.RefreshButton.Enabled,"取消后迟到的下载结果不得启动安装器或保留文件");
                        Check(!cancelBounds.IntersectsWith(ScreenBounds(downloadButton)) && ScreenBounds(downloadButton)==updateBounds &&
                            ScreenBounds(checkButton)==minimumCheck && checkButton.Enabled,
                            "取消后重试和检查入口应恢复原位，不能因连点取消而重新下载");
                        downloadButton.PerformClick(); PumpUntil(delegate { return !form.OperationBusy; });
                        Check(handoffs==0 && status.Text.Contains("重试") && status.Text.Contains("v"+next) && dismiss.Visible &&
                            !status.Text.Contains("synthetic") && downloadButton.Visible,"下载失败应隐藏异常细节并恢复重试");
                        release.Reset(); downloadButton.PerformClick();
                        PumpUntil(delegate { return status.Text.Contains("校验"); });
                        Check(handoffs==0 && form.OperationBusy && !dismiss.Visible,"校验完成前不得收起或启动安装器");
                        release.Set(); PumpUntil(delegate { return !form.OperationBusy; });
                        Check(handoffs==1 && backgroundLaunch && wasLocked && !File.Exists(installerPath) && !form.IsDisposed &&
                            status.Text.Contains("重试") && !status.Text.Contains("synthetic") && downloadButton.Visible,"握手失败必须保留旧窗口及重试入口");

                        form.SearchBox.Focus(); form.SearchBox.Select(0,3);
                        var searchBounds=ScreenBounds(form.SearchBox);
                        var refreshBounds=ScreenBounds(form.RefreshButton);
                        selected=form.SelectedEntry;
                        accountStatus=form.StatusText;
                        checkButton.PerformClick();
                        Check(!downloadButton.Visible,"再次检查应立即隐藏旧下载入口");
                        PumpUntil(delegate { return checkButton.Enabled; });
                        var elapsed=Stopwatch.StartNew();
                        Check(!downloadButton.Visible && status.Visible && status.Text.Contains("已是最新版本"),"无更新应短暂显示检查结果");
                        Check(ScreenBounds(form.SearchBox)==searchBounds && ScreenBounds(form.RefreshButton)==refreshBounds &&
                            Object.ReferenceEquals(selected,form.SelectedEntry) && form.StatusText==accountStatus,
                            "检查结果不应移动搜索框或刷新图标，也不应改变所选账号或操作提示");
                        CheckToolbar(form,minimumList);
                        if(!String.IsNullOrEmpty(artifact)) Capture(form,ArtifactPath(artifact,"-up-to-date"));
                        PumpUntil(delegate { return !status.Visible; });
                        Check(elapsed.ElapsedMilliseconds>=3000 && !dismiss.Visible && form.SearchBox.Focused &&
                            form.SearchBox.SelectedText=="upd","最新提示应约 4 秒自行消失，保留搜索焦点和选区");
                        Check(ScreenBounds(form.SearchBox)==searchBounds && ScreenBounds(form.RefreshButton)==refreshBounds &&
                            Object.ReferenceEquals(selected,form.SelectedEntry) && form.StatusText==accountStatus,
                            "自动收起不应移动搜索框或刷新图标，也不应改变所选账号或操作提示");
                        CheckToolbar(form,minimumList);
                        checkButton.PerformClick(); PumpUntil(delegate { return checkButton.Enabled; });
                        Check(!downloadButton.Visible && dismiss.Visible && status.Text.Contains("暂时无法连接更新服务"),"失败应显示净化错误并允许重试");
                        CheckToolbar(form,minimumList);
                        if(!String.IsNullOrEmpty(artifact)) Capture(form,ArtifactPath(artifact,"-update-error"));
                        dismiss.PerformClick();
                        Check(!status.Visible && !dismiss.Visible && checkButton.Enabled,"收起失败提示后应可重新检查");
                        checkButton.PerformClick(); PumpUntil(delegate { return checkButton.Enabled; });
                        string unexpectedError="无法检查更新，请稍后重试。";
                        Check(!downloadButton.Visible && status.Text==unexpectedError,"意外异常应保留当前版本且不臆造最新版本");
                        checkButton.PerformClick(); PumpUntil(delegate { return checkButton.Enabled; });
                        Check(checkCount==5 && downloadButton.Visible && downloads==3,"失败后的重试应恢复下载入口且不得自动开始下载");
                        dismiss.PerformClick(); downloadButton.PerformClick();
                        Check(!status.Visible && !downloadButton.Visible && !dismiss.Visible && downloads==3,"收起新版提示后不得误触旧下载");
                        checkButton.PerformClick(); PumpUntil(delegate { return checkButton.Enabled; });
                        Check(!downloadButton.Visible && status.Text==unexpectedError,"空结果应隐藏旧下载入口、显示可重试的通用错误并保留当前版本");
                        checkButton.PerformClick(); PumpUntil(delegate { return checkButton.Enabled; });
                        Check(checkCount==7 && downloadButton.Visible && downloads==3,"空结果后的重试应恢复下载入口且不得自动开始下载");
                        checkButton.PerformClick(); PumpUntil(delegate { return checkButton.Enabled; });
                        Check(!downloadButton.Visible && status.Text.Contains("校验") && status.Text.Contains("v"+next),"缺少校验信息时只显示版本和重试提示");
                        checkButton.PerformClick(); PumpUntil(delegate { return checkButton.Enabled; });
                        Check(status.Text.Contains("已是最新版本"),"连续检查前应显示短时提示");
                        elapsed.Restart();
                        checkButton.PerformClick(); PumpUntil(delegate { return checkButton.Enabled; });
                        PumpUntil(delegate { return elapsed.ElapsedMilliseconds>=4300; });
                        Check(status.Visible && status.Text.Contains("v"+next) && downloadButton.Visible && dismiss.Visible,
                            "较早的最新提示计时结束不得收起新结果");
                        release.Reset(); downloadButton.PerformClick();
                        PumpUntil(delegate { return handoffs==2; });
                        form.Close();
                        Check(!form.IsDisposed && form.OperationBusy && !cancelButton.Visible && status.Text.Contains("安装器"),"安装器确认就绪前禁止关闭或重复取消");
                        release.Set(); PumpUntil(delegate { return form.IsDisposed; });
                        Check(downloads==4 && handoffs==2 && File.Exists(installerPath+".handed-off"),"安装器确认就绪后应标记交接并退出");
                    }
                    finally { release.Set(); }
                }
            }
            using(var started=new ManualResetEvent(false))
            using(var release=new ManualResetEvent(false))
            {
                Thread checkThread=null;
                bool downloadRequested=false;
                using(var form=new MainForm(new FakeService { Entries=new[]{Entry("update-close",true,true)} },
                    delegate {
                        checkThread=Thread.CurrentThread;
                        started.Set();
                        release.WaitOne(6000);
                        return new ReleaseCheckResult(ReleaseCheckStatus.UpdateAvailable,current,next.ToString(),downloadUrl,null);
                      },delegate { downloadRequested=true; return null; },delegate { downloadRequested=true; return null; }))
                {
                    form.Show(); Application.DoEvents();
                    ((Button)form.Controls.Find("CheckUpdateButton",true)[0]).PerformClick();
                    try
                    {
                        PumpUntil(delegate { return started.WaitOne(0); });
                        form.Close();
                        Check(form.IsDisposed && !form.TrayIcon.Visible,"检查网络时关闭窗口不应被阻拦");
                    }
                    finally { release.Set(); }
                    Check(checkThread.Join(6000),"窗口关闭后，检查线程没有结束");
                    Application.DoEvents();
                    Check(!downloadRequested,"窗口关闭后的结果不得安装");
                }
            }
        }
        private static void RunTrayTests()
        {
            var fake=new FakeService { Entries=new[]{Entry("tray-current",true,true),Entry("tray-target",false,true)} };
            using(var form=AccountsForm(fake))
            {
                form.Show(); Application.DoEvents();
                var tray=form.TrayIcon; var menu=tray.ContextMenuStrip; IntPtr handle=form.Handle;
                Check(form.ShowIcon && form.Icon!=null && tray.Icon==form.Icon,"主窗口和托盘必须使用程序图标");
                Check(!tray.Visible && tray.Text=="Codex Switch","正常窗口不应常驻托盘或泄露账号信息");
                Check(menu.Items.Count==2 && menu.Items[0].Text=="打开 Codex Switch" && menu.Items[1].Text=="退出","托盘菜单缺少打开或退出");
                form.SearchBox.Text="tray"; form.SelectEntry("tray-target"); var selected=form.SelectedEntry;
                int reads=fake.ListCount;
                for(int cycle=0;cycle<2;cycle++)
                {
                    form.WindowState=FormWindowState.Minimized; Application.DoEvents();
                    Check(!form.Visible && tray.Visible,"最小化未隐藏窗口并显示托盘图标");
                    if(cycle==0) menu.Items[0].PerformClick();
                    else typeof(NotifyIcon).GetMethod("OnDoubleClick",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(tray,new object[]{EventArgs.Empty});
                    Application.DoEvents();
                    Check(form.Visible && form.WindowState==FormWindowState.Normal && !tray.Visible,"托盘打开或双击未恢复普通窗口：cycle="+cycle+", visible="+form.Visible+", state="+form.WindowState+", tray="+tray.Visible);
                    Check(form.Handle==handle && Object.ReferenceEquals(tray,form.TrayIcon) && Object.ReferenceEquals(selected,form.SelectedEntry) && form.SearchBox.Text=="tray" && fake.ListCount==reads,"托盘往返重建窗口、重复图标或丢失浏览状态");
                }
                form.WindowState=FormWindowState.Maximized; Application.DoEvents();
                form.WindowState=FormWindowState.Minimized; Application.DoEvents(); menu.Items[0].PerformClick(); Application.DoEvents();
                Check(form.Visible && form.WindowState==FormWindowState.Maximized && !tray.Visible,"托盘未恢复最大化状态");
                fake.DelaySwitch=true;
                form.InvokeSelectedAccount(); PumpUntil(delegate { return fake.SwitchCount==1; });
                form.WindowState=FormWindowState.Minimized; Application.DoEvents(); menu.Items[1].PerformClick(); Application.DoEvents();
                Check(!form.IsDisposed && form.OperationBusy && form.Visible && !tray.Visible && form.StatusText.Contains("操作进行中"),"忙碌时托盘退出必须保留操作并显示等待说明");
                fake.Release.Set(); PumpUntil(delegate { return !form.OperationBusy; });
                fake.Release.Reset(); fake.ConfirmPhases=new[]{"Close","Force"};
                form.InvokeSelectedAccount(); PumpUntil(delegate { return fake.SwitchCount==2; });
                form.WindowState=FormWindowState.Minimized; Application.DoEvents(); fake.Release.Set();
                PumpUntil(delegate { return !form.OperationBusy; });
                Check(fake.LastApproved && !form.Visible && tray.Visible,"托盘中的切换应完成 Close 和 Force，无需恢复窗口");
                form.WindowState=FormWindowState.Minimized; Application.DoEvents(); menu.Items[1].PerformClick(); Application.DoEvents();
                Check(form.IsDisposed && !tray.Visible && menu.IsDisposed,"托盘退出未关闭窗口并释放通知图标和菜单");
            }
            using(var form=AccountsForm(new FakeService { Entries=new[]{Entry("close-current",true,true)} }))
            {
                form.Show(); Application.DoEvents(); var tray=form.TrayIcon; var menu=tray.ContextMenuStrip;
                form.Close(); Application.DoEvents();
                Check(form.IsDisposed && !tray.Visible && menu.IsDisposed,"窗口 X 应正常退出并释放托盘资源");
            }
        }
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                if(args.Length!=0) return InstallerFixture(args);
                Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                Control.CheckForIllegalCrossThreadCalls = true;
                RunQuotaBarTests();
                RunHandoffTests();
                RunSwitchApprovalTests();
                RunUpdateTests();
                RunTrayTests();
                string longName = new string('长', 96);
                var current = Entry("alpha", true, true);
                var beta = Entry("beta", false, true);
                beta.Email="research.demo@example.invalid"; beta.LoginType="ChatGPT"; beta.Plan="Plus"; beta.AccountId="workspace-demo-0000-1111-2222-333344445555";
                var quotaNow=new DateTimeOffset(2026,11,21,8,0,0,TimeSpan.Zero);
                var timed=Entry("计时演示",false,true);
                timed.CapturedAtUtc=quotaNow.AddHours(-1); timed.QuotaSummary="Credits 余额：12.50";
                timed.Windows=new[]{new QuotaWindow { LimitWindowSeconds=18000, UsedPercent=64, ResetAtUtc=quotaNow.AddHours(2).AddMinutes(30) },
                    new QuotaWindow { LimitWindowSeconds=604800, UsedPercent=28, ResetAtUtc=quotaNow.AddHours(26).AddMinutes(30) }};
                using(var minuteForm=AccountsForm(new FakeService { Entries=new[]{timed} }))
                {
                    minuteForm.Show(); Application.DoEvents(); minuteForm.UpdateReminders(quotaNow);
                    Check(minuteForm.QuotaText.Text.IndexOf("周额度",StringComparison.Ordinal)<minuteForm.QuotaText.Text.IndexOf("5 小时额度",StringComparison.Ordinal) && minuteForm.QuotaText.Text.Contains("01天02小时30分钟"),"桌面必须周优先、5小时第二且倒计时显示天小时分钟");
                    minuteForm.QuotaText.Focus(); minuteForm.QuotaText.Select(0,4); string selection=minuteForm.QuotaText.SelectedText;
                    int minuteChanges=0; minuteForm.QuotaText.TextChanged+=delegate { minuteChanges++; };
                    minuteForm.UpdateReminders(quotaNow.AddSeconds(20));
                    Check(minuteChanges==0,"分钟显示未变化时不得重写额度摘要");
                    minuteForm.UpdateReminders(quotaNow.AddMinutes(1));
                    Check(minuteChanges==1 && minuteForm.QuotaText.Text.Contains("01天02小时29分钟") && minuteForm.QuotaText.SelectedText==selection && minuteForm.QuotaText.Focused,"分钟倒计时未局部更新或破坏正文复制选区与焦点");
                    minuteForm.Size=minuteForm.MinimumSize; minuteForm.PerformLayout(); Application.DoEvents();
                    for(int first=0;first<2;first++)
                    {
                        timed.Windows[first].ResetAtUtc=quotaNow.AddMinutes(1);
                        timed.Windows[1-first].ResetAtUtc=quotaNow.AddHours(3);
                        minuteForm.UpdateReminders(quotaNow);
                        string copied=first==0?"周额度：剩余 72%":"36%";
                        int offset=minuteForm.QuotaText.Text.IndexOf(copied,StringComparison.Ordinal);
                        Check(offset>=0,"到点前未展示目标文字 "+copied);
                        minuteForm.QuotaText.Select(offset,copied.Length);
                        minuteForm.UpdateReminders(quotaNow.AddMinutes(1));
                        Check(minuteForm.QuotaText.Focused && minuteForm.QuotaText.SelectedText==copied,
                            "另一个窗口到点后复制选区偏移 "+copied+" / "+minuteForm.QuotaText.SelectedText);
                        Check(minuteForm.QuotaText.Text.Contains("已到点") && minuteForm.QuotaText.Text.Contains("Credits 余额：12.50") &&
                            minuteForm.QuotaText.Text.Contains("02小时59分钟"),"最小窗口到点后应同时保留余额、到点提示和另一行倒计时");
                    }
                    minuteForm.UpdateReminders(quotaNow.AddHours(200));
                    Check(minuteForm.QuotaText.Text.Contains("00天00小时00分钟") && minuteForm.QuotaText.Text.Contains("已到点"),"倒计时到点必须展示00天00小时00分钟和时间提醒");
                    minuteForm.Close(); Application.DoEvents();
                }
                var workspaceTarget=Entry("目标工作区",false,true); workspaceTarget.UserId="fixture-user"; workspaceTarget.AccountId="workspace-target";
                var workspaceFixture=new FakeService { Entries=new[]{current,workspaceTarget}, SwitchResult=new OperationResult(false,"WorkspaceSelectionRequired","请在 Codex 桌面端选择目标工作区。","fixture-user","workspace-target") };
                using(var workspaceForm=AccountsForm(workspaceFixture))
                {
                    workspaceForm.Show(); Application.DoEvents(); int ordinaryReads=workspaceFixture.ListCount;
                    RaiseActivated(workspaceForm); Check(workspaceFixture.ListCount==ordinaryReads,"普通激活不得强制重读账号列表");
                    workspaceForm.SelectEntry(workspaceTarget.Name); workspaceForm.InvokeSelectedAccount(); PumpUntil(delegate { return !workspaceForm.OperationBusy; });
                    Check(workspaceForm.StatusText.Contains("选择") && !workspaceForm.StatusText.Contains("已从本机登录信息确认"),"工作区尚待客户端选择时不得显示已完成");
                    workspaceFixture.FailList=true; RaiseActivated(workspaceForm);
                    Check(workspaceForm.StatusText.Contains("失败") && !workspaceForm.StatusText.Contains("已从本机登录信息确认"),"核对读取失败不得冒充目标身份成功"); workspaceFixture.FailList=false;
                    var wrongCurrent=Entry("另一个用户",true,true); wrongCurrent.UserId="another-user"; wrongCurrent.AccountId="workspace-target"; wrongCurrent.LoginType="ChatGPT"; wrongCurrent.CurrentIdentityVerified=true;
                    workspaceFixture.Entries=new[]{wrongCurrent,workspaceTarget}; int pendingReads=workspaceFixture.ListCount; RaiseActivated(workspaceForm);
                    Check(workspaceFixture.ListCount==pendingReads+1 && !workspaceForm.StatusText.Contains("已从本机登录信息确认"),"同工作区不同用户不得确认成功");
                    wrongCurrent.UserId="fixture-user"; wrongCurrent.AccountId="another-workspace"; RaiseActivated(workspaceForm);
                    Check(!workspaceForm.StatusText.Contains("已从本机登录信息确认"),"同用户不同工作区不得确认成功");
                    wrongCurrent.UserId="fixture-user"; wrongCurrent.AccountId="workspace-target"; wrongCurrent.LoginType="API key"; wrongCurrent.CurrentIdentityVerified=true; RaiseActivated(workspaceForm);
                    Check(!workspaceForm.StatusText.Contains("已从本机登录信息确认"),"API-key 活动登录即使携带相同目标 IDs 也不得确认工作区切换成功");
                    int apiRefreshReads=workspaceFixture.ListCount; workspaceForm.RefreshButton.PerformClick();
                    Check(workspaceFixture.ListCount==apiRefreshReads+1 && !workspaceForm.StatusText.Contains("已从本机登录信息确认") && workspaceForm.StatusText.Contains("仍未确认"),"手动刷新不得用 API-key 展示身份确认 pending 工作区");
                    wrongCurrent.LoginType="ChatGPT"; wrongCurrent.CurrentIdentityVerified=false; RaiseActivated(workspaceForm);
                    Check(!workspaceForm.StatusText.Contains("已从本机登录信息确认"),"未核实真实活动 claims 的展示身份不得确认工作区切换成功");
                    wrongCurrent.CurrentIdentityVerified=true;
                    RaiseActivated(workspaceForm);
                    Check(workspaceForm.StatusText.Contains("已从本机登录信息确认") && workspaceForm.EntryAt(0).IsCurrent,"回到切换器时未自动重读并确认实际目标身份");
                    int completedReads=workspaceFixture.ListCount; RaiseActivated(workspaceForm);
                    Check(workspaceFixture.ListCount==completedReads,"工作区确认成功后未清除待核对状态");
                    workspaceForm.SelectEntry(workspaceTarget.Name); workspaceForm.InvokeSelectedAccount(); PumpUntil(delegate { return !workspaceForm.OperationBusy; });
                    int manualReads=workspaceFixture.ListCount; workspaceForm.RefreshButton.PerformClick();
                    Check(workspaceFixture.ListCount==manualReads+1 && workspaceForm.StatusText.Contains("已从本机登录信息确认"),"待核对工作区时手动刷新必须一次读取并确认真实活动身份");
                    workspaceFixture.SwitchResult=new OperationResult(false,"WorkspaceSelectionRequired","身份未知，请重新核对。","未知","workspace-target");
                    workspaceForm.SelectEntry(workspaceTarget.Name); workspaceForm.InvokeSelectedAccount(); PumpUntil(delegate { return !workspaceForm.OperationBusy; });
                    int unknownReads=workspaceFixture.ListCount; RaiseActivated(workspaceForm);
                    Check(workspaceFixture.ListCount==unknownReads && !workspaceForm.StatusText.Contains("已从本机登录信息确认"),"未知身份不得建立自动成功核对状态");
                    workspaceForm.Close(); Application.DoEvents();
                }
                var unreadableFixture=new FakeService { Entries=new[]{beta}, CurrentReadFailed=true };
                using(var unreadable=AccountsForm(unreadableFixture))
                {
                    unreadable.Show(); Application.DoEvents();
                    Check(unreadable.CurrentText=="无法识别当前登录","初启活动登录不可读时误报未登录");
                    Check(unreadable.AccountList.Items.Count==1 && unreadable.SelectedEntry.Name=="beta","活动登录不可读时已保存账号不可浏览");
                    Check(unreadable.Controls.Find("SwitchButton",true)[0].Enabled,"活动登录不可读时禁用了已保存目标");
                    Check(!unreadable.Controls.Find("SaveButton",true)[0].Enabled,"活动登录不可读时允许保存未知凭据");
                    unreadableFixture.CurrentReadFailed=false; unreadable.RefreshAccounts(null);
                    Check(unreadable.CurrentText=="未登录","刷新后未重新读取当前登录失败状态");
                    unreadable.Close(); Application.DoEvents();
                }
                using(var unreadableEmpty=AccountsForm(new FakeService { Entries=new CatalogEntry[0], CurrentReadFailed=true }))
                {
                    unreadableEmpty.Show(); Application.DoEvents();
                    Check(unreadableEmpty.DetailName.Text=="无法识别当前登录","无存档时当前读取失败仍显示未登录引导");
                    Check(unreadableEmpty.FullDetailsText.Contains(unreadableEmpty.StatusText) && unreadableEmpty.Controls.Find("ViewFullDetailsButton",true)[0].Visible,"空态也必须能用完整详情读取操作状态");
                    unreadableEmpty.Close(); Application.DoEvents();
                }
                beta.CapturedAtUtc = DateTimeOffset.UtcNow.AddHours(-2); beta.SnapshotFailure = "最近更新失败（测试）";
                beta.Windows = new[] { new QuotaWindow { Label="5小时窗口", Exhausted=true, ResetAtUtc=DateTimeOffset.UtcNow.AddSeconds(30) }, new QuotaWindow { Label="周窗口", ResetAtUtc=DateTimeOffset.UtcNow.AddDays(1) } };
                var fake = new FakeService { Entries = new[] { current, beta, Entry(longName,false,true) } };
                using (var form = AccountsForm(fake))
                {
                    form.Show(); Application.DoEvents();
                    foreach(string name in new[]{"DetailNameLabel","AccountDetails","QuotaText"})
                    {
                        var preview=(RichTextBox)form.Controls.Find(name,true)[0];
                        Check(preview.ScrollBars==RichTextBoxScrollBars.None,"主详情不得带独立滚动条："+name);
                        Check((GetWindowLong(preview.Handle,-16)&0x300000)==0,"主详情实际窗口仍带滚动条："+name);
                    }
                    var complete=form.Controls.Find("ViewFullDetailsButton",true);
                    Check(complete.Length==1 && complete[0].Visible && complete[0].TabStop,"完整详情入口必须可见且可通过键盘访问");
                    Check(form.AccountList.Items.Count == 3 && form.EntryAt(0).IsCurrent, "当前账号未置顶或重复");
                    form.SearchBox.Text="beta";
                    Check(form.AccountList.Items.Count == 2 && form.EntryAt(0).Name=="alpha", "搜索必须保留当前登录");
                    form.SearchBox.Text="alpha"; Check(form.AccountList.Items.Count==1, "当前匹配不能重复");
                    form.SearchBox.Text="none"; Check(form.AccountList.Items.Count==1 && form.CountText.Contains("没有匹配"), "零匹配仍需当前行");
                    form.SearchBox.Clear(); form.SelectEntry("beta");
                    Check(form.EntryAt(0).IsCurrent && !form.SelectedEntry.IsCurrent, "浏览高亮与当前登录混淆");
                    Check(fake.SwitchCount==0 && form.AcceptButton==null, "浏览或搜索不能切换");
                    Check(form.QuotaText.Text.Contains("最近更新失败") && form.QuotaText.Text.Contains("上次成功"), "快照成功时间与失败状态丢失");
                    // Timer ticks are observable through native invalidation and text events.
                    var tick=DateTimeOffset.UtcNow;
                    form.UpdateReminders(tick); Application.DoEvents();
                    int listInvalidations=0, detailChanges=0;
                    form.AccountList.Invalidated+=delegate { listInvalidations++; };
                    form.QuotaText.TextChanged+=delegate { detailChanges++; };
                    form.QuotaText.Focus(); form.QuotaText.Select(0,4);
                    string copied=form.QuotaText.SelectedText;
                    for(int second=1;second<10;second++) form.UpdateReminders(tick.AddMilliseconds(second*10));
                    Check(listInvalidations==0 && detailChanges==0,"显示未变化的周期提醒不应重绘列表或重写右栏");
                    Check(form.SelectedEntry.Name=="beta" && form.QuotaText.Focused && form.QuotaText.SelectedText==copied,"周期提醒丢失浏览目标、正文焦点或复制选区");
                    int reads=fake.ListCount;
                    form.UpdateReminders(DateTimeOffset.UtcNow.AddMinutes(1));
                    Check(form.QuotaText.Text.Contains("上次已用尽") && form.QuotaText.Text.Contains("5小时窗口"), "耗尽到点提醒未显示");
                    Check(!form.QuotaText.Text.Contains("周窗口：已到点"), "不同窗口不应一并到点");
                    Check(fake.ListCount==reads, "到点提醒不得重复读磁盘");
                    Rectangle changedRegion=Rectangle.Empty; int dueInvalidations=0;
                    form.AccountList.Invalidated+=delegate(object sender,InvalidateEventArgs e) { changedRegion=e.InvalidRect; dueInvalidations++; };
                    form.UpdateReminders(tick); dueInvalidations=0;
                    form.UpdateReminders(tick.AddMinutes(1));
                    Check(dueInvalidations==1 && changedRegion==form.AccountList.GetItemRectangle(1),"到点变化必须只使对应账号行失效");
                    form.QuotaText.Focus(); form.QuotaText.Select(0,4); copied=form.QuotaText.SelectedText;
                    int resizeChanges=detailChanges;
                    form.QuotaText.Width-=1; form.QuotaText.Width+=1;
                    Check(detailChanges==resizeChanges && form.QuotaText.SelectedText==copied,"摘要仍完整可见的布局变化不应重写文本或清除选区");
                    form.UpdateReminders(DateTimeOffset.UtcNow); Application.DoEvents();
                    listInvalidations=0; int refreshDetails=detailChanges;
                    form.RefreshAccounts(null);
                    Check(listInvalidations==0 && detailChanges==refreshDetails,"内容未变的显式刷新不得重建列表或改写右栏");
                    reads=fake.ListCount;
                    Check(form.RefreshButton.Parent==form.SearchInput && form.RefreshButton.AccessibleName=="刷新账号列表", "刷新图标不在搜索框内或缺读屏名称");
                    form.RefreshButton.PerformClick(); Check(fake.ListCount==reads+1,"刷新图标未重读本机目录");
                    Check(form.Controls.Find("QuotaButton",true).Length==0, "不能保留手动额度刷新入口");
                    form.SearchBox.Focus(); Application.DoEvents(); Check(form.SearchInput.Padding.All==2, "聚焦边框不明显");
                    form.SelectEntry(longName); Check(form.DetailName.CompleteText==longName && form.FullDetailsText.Contains(longName), "长名称的完整详情被截断");
                    form.SelectEntry("beta"); form.SearchBox.Text="beta"; form.RefreshAccounts(null);
                    Check(form.SearchBox.Text=="beta" && form.SelectedEntry.Name=="beta", "刷新丢失搜索或浏览目标");
                    fake.FailList=true; form.RefreshAccounts(null);
                    Check(form.AccountList.Items.Count==2 && form.StatusText.Contains("失败"), "读取失败应保留列表并显示错误"); fake.FailList=false;
                    form.ConfirmDelete=delegate { return false; }; form.DeleteSelectedAccount(); Check(fake.DeleteCount==0,"取消删除调用了服务");
                    form.ConfirmDelete=delegate { return true; }; form.DeleteSelectedAccount(); Check(fake.DeletedSnapshot=="snapshot-beta","删除未使用展示快照身份");
                    fake.DelaySwitch=true; fake.ConfirmPhases=new[]{"Close","Force"}; fake.SwitchMessage="切换完成。"+new string('状',180)+"状态尾部";
                    form.InvokeSelectedAccount(); PumpUntil(delegate { return fake.SwitchCount==1; });
                    bool pumped=false; form.BeginInvoke((MethodInvoker)delegate { pumped=true; }); PumpUntil(delegate { return pumped; });
                    Check(form.OperationBusy,"等待查询期间未保持忙碌"); fake.Release.Set(); PumpUntil(delegate { return !form.OperationBusy; });
                    Check(fake.LastApproved && fake.SaveCount==0,"单次切换授权或保存边界错误");
                    Check(fake.SwitchedSnapshot=="snapshot-beta","切换未使用用户看到的存档快照身份");
                    Check(form.StatusText==fake.SwitchMessage && form.FullDetailsText.Contains(fake.SwitchMessage),"长操作状态必须完整保留在可键盘访问的全文入口");
                    fake.DelaySwitch=false; fake.ConfirmPhases=null;
                    using(var save=new SaveDialog(fake))
                    {
                        save.Show(form); save.NameBox.Text="retry"; save.SaveButton.PerformClick(); Application.DoEvents();
                        Check(save.Visible && save.ErrorText.Text=="名称已存在" && save.NameInput.HasError,"保存错误不可见");
                        save.NameBox.Text="next"; Check(!save.NameInput.HasError,"修改名称未清理错误");
                        save.SaveButton.PerformClick(); Application.DoEvents(); Check(save.DialogResult==DialogResult.OK,"保存失败后不能重试");
                    }
                    using(var dialog=new ConfirmDeleteDialog(longName)) { Check(dialog.AcceptButton==dialog.CancelButton,"删除必须默认取消"); Check(dialog.MessageText.Text.Contains(longName),"删除确认丢失名称"); }
                    using(var save=new SaveDialog(fake,"fixture@example.invalid"))
                    {
                        Check(save.NameBox.Text=="fixture@example.invalid","邮箱未预填为可编辑名称");
                        int saveCount=fake.SaveCount; save.Show(form); save.Close(); Application.DoEvents(); Check(fake.SaveCount==saveCount,"取消保存调用了服务");
                    }
                    // Two quota windows and a normal workspace ID must be readable at the actual minimum window size.
                    beta.SnapshotFailure=null;
                    string fixtureQuota="{\"rate_limit\":{\"primary_window\":{\"used_percent\":64,\"limit_window_seconds\":18000,\"reset_at\":2000000000},\"secondary_window\":{\"used_percent\":28,\"limit_window_seconds\":604800,\"reset_at\":2000000001},\"allowed\":true},\"credits\":{\"balance\":\"12.50\",\"unlimited\":false,\"has_credits\":true}}";
                    long fixtureReset=(long)(DateTimeOffset.UtcNow.AddHours(26).AddMinutes(30)-new DateTimeOffset(1970,1,1,0,0,0,TimeSpan.Zero)).TotalSeconds;
                    fixtureQuota=fixtureQuota.Replace("2000000000",(fixtureReset-24*3600).ToString(System.Globalization.CultureInfo.InvariantCulture)).Replace("2000000001",fixtureReset.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    beta.Windows=QuotaReader.Windows(fixtureQuota); beta.QuotaSummary="Credits 余额：12.50";
                    beta.QuotaText="快照时间："+beta.CapturedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")+Environment.NewLine+
                        QuotaReader.Format(fixtureQuota,null).Replace("本次查询","历史快照");
                    form.SearchBox.Clear(); form.SelectEntry("beta"); form.RefreshAccounts("beta"); form.RefreshButton.PerformClick();
                    form.Size=form.MinimumSize; form.PerformLayout(); Application.DoEvents();
                    CheckFullyVisible((RichTextBox)form.Controls.Find("AccountDetails",true)[0],"最小窗口普通邮箱、套餐或账号 ID 被裁切");
                    CheckFullyVisible(form.QuotaText,"最小窗口普通额度或重置时间被裁切");
                    CheckFullyVisible(form.DetailName,"最小窗口普通账号名称被裁切");
                    var identityPreview=(DetailPreview)form.Controls.Find("AccountDetails",true)[0];
                    Check(identityPreview.Text.Replace("\r","")==identityPreview.CompleteText.Replace("\r",""),
                        "最小窗口身份行不完整，正文高度 "+identityPreview.ClientSize.Height+"，可见字符数 "+identityPreview.TextLength);
                    Check(!form.QuotaText.Text.EndsWith("…") && form.QuotaText.Text.Contains("剩余 36%") && form.QuotaText.Text.Contains("剩余 72%") && form.QuotaText.Text.Contains("Credits 余额：12.50") && form.QuotaText.Text.Contains("周额度："),
                        "最小窗口真实格式余额或第二次重置不可直读，正文高度 "+form.QuotaText.ClientSize.Height+"，可见字符数 "+form.QuotaText.TextLength);
                    form.SelectEntry("alpha");
                    CheckFullyVisible((RichTextBox)form.Controls.Find("AccountDetails",true)[0],"最小窗口当前账号身份行被裁切");
                    Check(identityPreview.Text.Contains(current.AccountId) && identityPreview.Text.Contains("当前登录") && !identityPreview.Text.EndsWith("…"),
                        "当前登录的身份提示不能挤掉账号 ID");
                    form.SelectEntry("beta");
                    foreach(int clientHeight in new[]{659,660,680})
                    {
                        form.ClientSize=new Size(980,clientHeight); form.PerformLayout(); Application.DoEvents();
                        Check(!form.QuotaText.Text.EndsWith("…") && form.QuotaText.Text.Contains("Credits 余额：12.50") && form.QuotaText.Text.Contains("周额度："),"布局高度边界丢失普通额度："+clientHeight);
                        CheckFullyVisible(form.QuotaText,"布局高度边界裁切额度："+clientHeight);
                    }
                    string normalQuota=beta.QuotaText;
                    beta.QuotaText=normalQuota.Replace("Credits 余额：12.50","Credits 余额：未知").Replace("剩余 36%","剩余 0%");
                    beta.QuotaSummary="Credits 余额：未知"; beta.Windows[1].UsedPercent=100;
                    beta.SnapshotFailure="最近更新失败（虚构）"; form.RefreshAccounts("beta");
                    Check(form.QuotaText.Text.Contains("最近更新失败") && form.QuotaText.Text.Contains("Credits 余额：未知") && form.QuotaText.Text.Contains("剩余 0%"),"额度摘要丢失失败、未知或真实零值");
                    Check(form.FullDetailsText.Contains("周额度：") && form.FullDetailsText.Contains("Credits 无限额") && form.FullDetailsText.Contains("剩余比例按"),"完整详情丢失摘要之外的原始字段或重置语义");
                    beta.QuotaText=normalQuota; beta.SnapshotFailure=null; beta.QuotaSummary="Credits 余额：12.50"; beta.Windows[1].UsedPercent=64; form.RefreshAccounts("beta");
                    form.Size=form.MinimumSize; form.PerformLayout(); Application.DoEvents();
                    CheckAccountLayout(form);
                    using(var shortDialog=new FullDetailsDialog("短详情"))
                    {
                        shortDialog.Show(form); Application.DoEvents();
                        Check((GetWindowLong(shortDialog.DetailsText.Handle,-16)&0x300000)==0,"短详情模态不应显示滚动条");
                        Check(shortDialog.DetailsText.Focused,"完整详情打开后应聚焦可复制正文");
                        shortDialog.Close(); Application.DoEvents();
                    }
                    var expanded=Entry(new string('长',96),false,true); expanded.Email=new string('e',300)+"@example.invalid";
                    expanded.AccountId=new string('i',260); expanded.QuotaText=new string('额',500);
                    expanded.LoginType=new string('类',120); expanded.Plan=new string('套',160);
                    expanded.Windows=new QuotaWindow[30];
                    for(int index=0;index<expanded.Windows.Length;index++) expanded.Windows[index]=new QuotaWindow { Label="测试窗口 "+index,ResetAtUtc=DateTimeOffset.UtcNow.AddHours(index+1) };
                    string artifact=Environment.GetEnvironmentVariable("CODEX_SWITCH_UI_ARTIFACT");
                    if(!String.IsNullOrEmpty(artifact))
                    {
                        current.Name="个人账号"; current.Email="personal@example.invalid"; current.LoginType="ChatGPT"; current.Plan="Plus";
                        beta.Name="课题研究"; var team=Entry("项目协作",false,true); team.Email="team@example.invalid";
                        fake.Entries=new[]{current,beta,team}; form.RefreshAccounts(current.Name);
                        form.AccountList.Focus(); Capture(form,ArtifactPath(artifact,"-current"));
                        fake.Entries=new CatalogEntry[0]; form.RefreshAccounts(null); Capture(form,ArtifactPath(artifact,"-empty"));
                        fake.Entries=new[]{current,beta,team}; form.RefreshAccounts(beta.Name);
                        form.AccountList.Focus(); Capture(form,ArtifactPath(artifact,"-minimum"));
                        form.ClientSize=new Size(980,660); Capture(form,artifact);
                        beta.Name="beta";
                    }
                    fake.Entries=new[]{current,expanded}; form.RefreshAccounts(expanded.Name);
                    Check(identityPreview.Text.Contains("登录类型") && identityPreview.Text.Contains("套餐") &&
                        identityPreview.Text.Contains("账号 ID") && form.FullDetailsText.Contains(expanded.Plan) &&
                        form.FullDetailsText.Contains(expanded.LoginType),"长身份字段不得挤走其他栏目或丢失完整内容");
                    Check(form.DetailName.CompleteText==expanded.Name && form.DetailName.Text.Length>1 && form.DetailName.Text.EndsWith("…"),"长名称未用完整行摘要或丢失原文："+form.DetailName.Text+", size="+form.DetailName.ClientSize+", first="+form.DetailName.GetPositionFromCharIndex(0));
                    CheckFullyVisible(form.DetailName,"长名称摘要仍露出半行");
                    CheckFullyVisible(form.QuotaText,"长额度摘要仍露出半行");
                    if(!String.IsNullOrEmpty(artifact)) { form.AccountList.Focus(); Capture(form,ArtifactPath(artifact,"-long")); }
                    bool modalChecked=false;
                    form.BeginInvoke((MethodInvoker)delegate {
                        var modal=Application.OpenForms["FullAccountDetailsDialog"] as FullDetailsDialog;
                        Check(modal!=null && modal.Modal,"完整详情入口未打开模态窗口");
                        Check(modal.DetailsText.Text.Contains(expanded.Name) && modal.DetailsText.Text.Contains(expanded.Email) && modal.DetailsText.Text.Contains(expanded.AccountId) && modal.DetailsText.Text.Contains("测试窗口 29") && modal.DetailsText.Text.Contains(form.StatusText),"完整详情丢失长字段、尾部额度或操作状态");
                        Check(modal.DetailsText.ReadOnly && modal.DetailsText.ShortcutsEnabled,"完整详情必须支持选择复制");
                        Check(modal.DetailsText.Focused,"完整详情未把焦点移到正文");
                        Check((GetWindowLong(modal.DetailsText.Handle,-16)&0x200000)!=0,"超长模态未提供单一滚动区域");
                        modal.DetailsText.SelectAll(); Check(modal.DetailsText.SelectedText==modal.DetailsText.Text,"完整详情无法全选复制");
                        modal.DetailsText.Select(0,0); modal.DetailsText.ScrollToCaret();
                        if(!String.IsNullOrEmpty(artifact)) Capture(modal,ArtifactPath(artifact,"-full"));
                        modalChecked=true;
                        typeof(Form).GetMethod("ProcessDialogKey",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(modal,new object[]{Keys.Escape});
                    });
                    ((LinkLabel)complete[0]).Select();
                    // Use the native link's Enter key path to exercise keyboard activation and Esc return.
                    typeof(LinkLabel).GetMethod("OnKeyDown",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).Invoke(complete[0],new object[]{new KeyEventArgs(Keys.Enter)}); Application.DoEvents();
                    Check(modalChecked && Application.OpenForms["FullAccountDetailsDialog"]==null,"Esc 未关闭完整详情");
                    Check(complete[0].Focused,"关闭完整详情后未恢复到入口焦点");
                    fake.Entries=new[]{current,beta}; form.RefreshAccounts("beta");
                    form.ClientSize=new Size(940,650); form.PerformLayout(); Application.DoEvents();
                    Check(form.RefreshButton.Width>=32 && form.RefreshButton.Height>=32,"图标命中区域不足");
                    var bounds=form.RefreshButton.RectangleToScreen(form.RefreshButton.ClientRectangle);
                    Check(form.RectangleToScreen(form.ClientRectangle).Contains(bounds),"刷新控件超出窗体");
                    Check(form.QuotaText.Height>=80,"最小窗口快照详情高度不足");
                    Check(form.Controls.Find("SwitchButton",true)[0].Parent.ClientRectangle.Contains(form.Controls.Find("SwitchButton",true)[0].Bounds),"主操作被裁切");
                    fake.Entries=new[]{Entry("当前登录（未保存）",true,false),beta}; form.RefreshAccounts(null);
                    Check(form.EntryAt(0).ToString()!=null && form.CurrentText.Contains("未保存"),"未知当前未明确展示");
                    fake.Entries=new[]{beta}; form.RefreshAccounts(null); Check(form.CurrentText=="未登录","登录缺失与未知当前未区分");
                    form.Close(); Application.DoEvents();
                }
                Console.WriteLine("PASS Native UI: "+checks+" checks"); return 0;
            }
            catch(Exception ex) { Console.Error.WriteLine("FAIL: "+ex); return 1; }
        }
    }
}

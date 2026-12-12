using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace CodexSwitch.Setup
{
    [Flags]
    internal enum InstallComponents { Desktop = 1, Cli = 2, All = Desktop | Cli }

    // Only the in-assembly test harness supplies this configuration. Registry paths
    // are accepted only with a matching installer state; deletion stays leaf-owned.
    internal sealed class InstallConfiguration
    {
        internal string InstallDirectory;
        internal string ProgramsDirectory;
        internal string HelperDirectory;
        internal string UninstallKey;
        internal string EnvironmentKey;
        internal string LegacyKey;
        internal string MutexName;
        internal Version Version;
        internal Func<string, byte[]> LoadPayload;
        internal Action<string, string> CreateShortcut;
        internal Action<string> Fault { get; set; }
        internal bool CheckMachineLegacy;
        internal bool BroadcastEnvironment;

        internal static InstallConfiguration Default()
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            return new InstallConfiguration {
                InstallDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "CodexSwitch"),
                ProgramsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                HelperDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexSwitch", "Setup"),
                UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\CodexSwitch.Native",
                EnvironmentKey = "Environment",
                LegacyKey = @"Software\CodexSwitch\Installer",
                MutexName = @"Local\CodexSwitch.Setup." + WindowsIdentity.GetCurrent().User.Value,
                Version = assembly.GetName().Version,
                LoadPayload = delegate(string name) {
                    using (Stream input = assembly.GetManifestResourceStream(name)) {
                        if (input == null) throw new InvalidOperationException("安装包缺少程序资源，请重新下载安装程序。");
                        using (MemoryStream output = new MemoryStream()) { input.CopyTo(output); return output.ToArray(); }
                    }
                },
                CreateShortcut = MakeShortcut,
                CheckMachineLegacy = true,
                BroadcastEnvironment = true
            };
        }

        private static void MakeShortcut(string path, string target)
        {
            object shell = null;
            object shortcut = null;
            try {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                dynamic automation = shell;
                shortcut = automation.CreateShortcut(path);
                dynamic link = shortcut;
                link.TargetPath = target;
                link.WorkingDirectory = Path.GetDirectoryName(target);
                link.Description = "Codex 账号切换";
                link.Save();
            } finally {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }
    }

    internal sealed class InstallService
    {
        private const string Owner = "CodexSwitch.NativeInstaller.1";
        private const string StateName = ".codex-switch-install.xml";
        private static readonly string[] PayloadNames = { "CodexSwitch.exe", "codex-switch.exe", "uninstall.exe" };
        private static readonly string[] RegistrationNames = { "NativeInstallerOwner", "DisplayName", "DisplayVersion", "Publisher", "InstallLocation", "UninstallString", "QuietUninstallString", "DisplayIcon", "InstalledComponents", "NoModify", "NoRepair", "EstimatedSize" };
        private readonly InstallConfiguration configuration;
        internal string DirectoryPath { get { return FindInstalledDirectory(); } }
        internal bool HasInstalledLocation { get { bool installed; FindInstalledDirectory(out installed); return installed; } }
        // A running uninstall helper is renamed to this unique cache filename. Only
        // this obsolete instance is retained without any deferred deletion process.
        internal string RetainedHelperPath { get; private set; }
        internal string UpdateCleanupWarning { get; private set; }
        internal InstallService() : this(InstallConfiguration.Default()) { }
        internal InstallService(InstallConfiguration configuration)
        {
            if (configuration == null) throw new ArgumentNullException("configuration");
            this.configuration = configuration;
        }

        internal InstallComponents GetDefaultComponents()
        {
            string directory = DirectoryPath;
            ValidateRoot(directory);
            string path = Path.Combine(directory, StateName);
            return File.Exists(path) ? InstallState.Read(File.ReadAllBytes(path)).Components : InstallComponents.All;
        }
        internal void Install() { Execute(false, null, null); }
        internal void Install(InstallComponents components) { Execute(false, components, null); }
        internal void Install(InstallComponents components, string directory) { Execute(false, components, directory); }
        internal void Uninstall() { Execute(true, null, null); }
        internal void Update(string desktop, Action waitForDesktop)
        {
            if (String.IsNullOrEmpty(desktop) || waitForDesktop == null) throw new ArgumentException("更新参数无效。");
            Execute(false, null, null, desktop, waitForDesktop);
        }

        private string FindInstalledDirectory()
        {
            bool installed;
            return FindInstalledDirectory(out installed);
        }
        private string FindInstalledDirectory(out bool installed)
        {
            installed = false;
            ValidateRoot(configuration.InstallDirectory);
            RegistrySnapshot registration = RegistrySnapshot.Read(configuration.UninstallKey, RegistrationNames);
            string candidate = registration.Value("InstallLocation") as string;
            if (Object.Equals(registration.Value("NativeInstallerOwner"), Owner) && candidate != null) {
                try {
                    ValidateRoot(candidate);
                    string statePath = Path.Combine(candidate, StateName);
                    if (File.Exists(statePath)) {
                        InstallState state = InstallState.Read(File.ReadAllBytes(statePath));
                        if (StateMatchesDirectory(state, candidate)) { installed = true; return CanonicalDirectory(candidate); }
                    }
                } catch (IOException) { } catch (UnauthorizedAccessException) { } catch (InvalidOperationException) { } catch (ArgumentException) { }
            }
            if (!registration.Exists) {
                try {
                    string statePath = Path.Combine(configuration.InstallDirectory,StateName);
                    if (File.Exists(statePath)) installed = StateMatchesDirectory(InstallState.Read(File.ReadAllBytes(statePath)),configuration.InstallDirectory);
                } catch (IOException) { } catch (UnauthorizedAccessException) { } catch (InvalidOperationException) { } catch (ArgumentException) { }
            }
            return CanonicalDirectory(configuration.InstallDirectory);
        }
        private bool StateMatchesDirectory(InstallState state, string directory)
        {
            // Legacy states have no location binding and are only trusted in the
            // historical default directory; they cannot redirect a fresh helper.
            return SameDirectory(state.Directory ?? configuration.InstallDirectory, directory);
        }
        private static string CanonicalDirectory(string directory) { return Path.GetFullPath(directory).TrimEnd('\\'); }
        private static bool SameDirectory(string left, string right) { return String.Equals(CanonicalDirectory(left), CanonicalDirectory(right), StringComparison.OrdinalIgnoreCase); }

        internal static string ComponentText(InstallComponents components)
        {
            if (components == InstallComponents.Desktop) return "desktop";
            if (components == InstallComponents.Cli) return "cli";
            if (components == InstallComponents.All) return "desktop,cli";
            throw new InvalidOperationException("请至少选择一个有效组件。");
        }
        internal static InstallComponents ParseComponents(string text)
        {
            if (text == "desktop") return InstallComponents.Desktop;
            if (text == "cli") return InstallComponents.Cli;
            if (text == "desktop,cli" || text == "cli,desktop") return InstallComponents.All;
            throw new InvalidOperationException("请至少选择一个有效组件：desktop、cli 或 desktop,cli。");
        }
        private static bool Includes(InstallComponents components, string name)
        {
            return name == "uninstall.exe" || (components & (name == "CodexSwitch.exe" ? InstallComponents.Desktop : InstallComponents.Cli)) != 0;
        }
        private void Execute(bool uninstall, InstallComponents? requested, string directory, string updateDesktop = null, Action waitForDesktop = null)
        {
            bool acquired = false;
            try {
                if (directory != null) ValidateRoot(directory);
                ValidateRoot(configuration.ProgramsDirectory);
                ValidateRoot(configuration.HelperDirectory);
                using (Mutex mutex = new Mutex(false, configuration.MutexName)) {
                    try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired) throw new InvalidOperationException("另一个安装或卸载操作正在进行，请等待完成后重试。");
                    try { ExecuteLocked(uninstall, requested, directory, updateDesktop, waitForDesktop); }
                    finally { mutex.ReleaseMutex(); }
                }
            } catch (Exception error) {
                if (error is InstallFailure) throw;
                throw new InstallFailure((uninstall ? "卸载" : "安装") + "未完成：" + Explain(error), error);
            }
        }

        private void ExecuteLocked(bool uninstall, InstallComponents? requested, string directory, string updateDesktop, Action waitForDesktop)
        {
            UpdateCleanupWarning = null;
            CheckLegacy();
            string sourceDirectory = FindInstalledDirectory();
            string installDirectory = directory == null ? sourceDirectory : CanonicalDirectory(directory);
            ValidateRoot(sourceDirectory);
            ValidateRoot(installDirectory);
            if (SameDirectory(installDirectory, configuration.HelperDirectory) || SameDirectory(installDirectory, configuration.ProgramsDirectory))
                throw new InvalidOperationException("安装路径不能是安装缓存或开始菜单目录。");
            string statePath = Path.Combine(sourceDirectory, StateName);
            byte[] stateBytes = File.Exists(statePath) ? File.ReadAllBytes(statePath) : null;
            InstallState oldState = stateBytes == null ? null : InstallState.Read(stateBytes);
            RegistrySnapshot registration = RegistrySnapshot.Read(configuration.UninstallKey, RegistrationNames);
            object registeredOwner = registration.Value("NativeInstallerOwner");
            if (registration.Exists && !Object.Equals(registeredOwner, Owner))
                throw new InvalidOperationException("卸载登记不属于本安装程序，请先核对已有安装。");
            if (oldState == null && registration.Exists)
                throw new InvalidOperationException("安装归属记录缺失，已停止操作以保护现有程序，请保留文件并重新下载安装程序。");
            if (oldState != null && (!StateMatchesDirectory(oldState, sourceDirectory) ||
                (registration.Exists && (!(registration.Value("InstallLocation") is string) || !SameDirectory((string)registration.Value("InstallLocation"), sourceDirectory)))))
                throw new InvalidOperationException("安装归属路径与卸载登记冲突，已停止操作以保护现有文件。");
            if (uninstall && oldState == null) return;
            if (updateDesktop != null) {
                if (oldState == null || !registration.Exists || (oldState.Components & InstallComponents.Desktop) == 0 ||
                    !String.Equals(Path.Combine(sourceDirectory, "CodexSwitch.exe"), updateDesktop, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("此桌面程序不属于当前已登记的安装，无法自动更新。");
                if (configuration.Version.CompareTo(oldState.Version) <= 0)
                    throw new InvalidOperationException("安装包版本须高于已安装版本。");
                if (!Object.Equals(registration.Value("DisplayVersion"), oldState.Version.ToString(3)) ||
                    (registration.Value("InstalledComponents") != null && !Object.Equals(registration.Value("InstalledComponents"), ComponentText(oldState.Components))))
                    throw new InvalidOperationException("版本或组件登记与安装归属记录不一致。");
                using (var image = File.OpenRead(updateDesktop)) {
                    if (Hash(image) != oldState.Hashes["CodexSwitch.exe"])
                        throw new InvalidOperationException("已安装的桌面程序与归属记录不一致。");
                }
                waitForDesktop();
                ValidateRoot(sourceDirectory);
                if (!registration.Same(RegistrySnapshot.Read(configuration.UninstallKey, RegistrationNames)) ||
                    !File.Exists(statePath) || Hash(File.ReadAllBytes(statePath)) != Hash(stateBytes))
                    throw new InvalidOperationException("等待退出期间安装记录已改变，请重新检查更新。");
            }
            if (!uninstall && oldState != null && oldState.Version.CompareTo(configuration.Version) > 0)
                throw new InvalidOperationException("已安装较新版本，请使用同版或更新的安装程序。");

            InstallComponents selected = uninstall ? (InstallComponents)0 : requested ?? (oldState == null ? InstallComponents.All : oldState.Components);
            if (!uninstall) ComponentText(selected); // Validate before any mutation.
            bool desktop = (selected & InstallComponents.Desktop) != 0;
            bool cli = (selected & InstallComponents.Cli) != 0;
            bool oldDesktop = oldState != null && (oldState.Components & InstallComponents.Desktop) != 0;
            bool oldCli = oldState != null && (oldState.Components & InstallComponents.Cli) != 0;
            bool moving = oldState != null && !SameDirectory(sourceDirectory, installDirectory);
            string targetStatePath = Path.Combine(installDirectory, StateName);
            string shortcutDirectory = Path.Combine(configuration.ProgramsDirectory, "Codex Switch");
            string shortcutPath = Path.Combine(shortcutDirectory, "Codex Switch.lnk");
            ValidateRoot(shortcutDirectory);
            PathValue pathBefore = cli || oldCli ? PathValue.Read(configuration.EnvironmentKey) : new PathValue(false, "", RegistryValueKind.ExpandString);
            InstallState next = uninstall ? null : new InstallState();
            Dictionary<string, byte[]> payload = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            if (!uninstall) {
                next.Version = configuration.Version;
                next.Components = selected;
                next.Directory = installDirectory;
                next.DirectoryOwned = moving || oldState == null ? !Directory.Exists(installDirectory) : oldState.DirectoryOwned;
                next.PathOwned = !moving && oldState != null && oldState.PathOwned;
                next.PathBefore = oldState != null ? oldState.PathBefore : pathBefore;
                next.PathAfter = oldState != null ? oldState.PathAfter : null;
                foreach (string name in PayloadNames) {
                    if (!Includes(selected, name)) continue;
                    byte[] bytes = configuration.LoadPayload("Payload." + name);
                    if (bytes == null || bytes.Length == 0) throw new InvalidOperationException("安装包包含空程序资源，请重新下载。");
                    payload.Add(name, bytes);
                    next.Hashes.Add(name, Hash(bytes));
                }
            }

            bool installDirectoryExisted = Directory.Exists(installDirectory);
            bool shortcutDirectoryExisted = Directory.Exists(shortcutDirectory);
            bool helperDirectoryExisted = Directory.Exists(configuration.HelperDirectory);
            PathValue pathWritten = null;
            RegistrySnapshot registrationWritten = null;
            bool registryChanged = false;
            using (FileTransaction files = new FileTransaction(configuration.Fault)) {
                try {
                    foreach (string name in PayloadNames) {
                        if (!Includes(selected, name) && (oldState == null || !oldState.Hashes.ContainsKey(name))) continue;
                        string target = PayloadTarget(name, moving ? sourceDirectory : installDirectory);
                        bool runningHelper = uninstall && name == "uninstall.exe" && String.Equals(Assembly.GetExecutingAssembly().Location, target, StringComparison.OrdinalIgnoreCase);
                        if (!moving || name == "uninstall.exe" || oldState.Hashes.ContainsKey(name)) files.Acquire(target, oldState == null || !oldState.Hashes.ContainsKey(name) ? null : oldState.Hashes[name], runningHelper);
                        if (moving && name != "uninstall.exe" && Includes(selected,name)) files.Acquire(PayloadTarget(name,installDirectory),null);
                    }
                    files.Acquire(statePath, stateBytes == null ? null : Hash(stateBytes));
                    if (moving || (oldState == null && !SameDirectory(sourceDirectory,installDirectory))) files.Acquire(targetStatePath,null);
                    if (desktop || oldDesktop) files.Acquire(shortcutPath, oldState == null ? null : oldState.ShortcutHash);

                    if (!uninstall) {
                        Directory.CreateDirectory(installDirectory);
                        if (desktop) Directory.CreateDirectory(shortcutDirectory);
                        Directory.CreateDirectory(configuration.HelperDirectory);
                        foreach (string name in PayloadNames) {
                            if (payload.ContainsKey(name)) files.Replace(PayloadTarget(name,installDirectory), payload[name]);
                            else if (oldState != null && oldState.Hashes.ContainsKey(name)) files.Remove(PayloadTarget(name,sourceDirectory));
                            if (moving && name != "uninstall.exe" && payload.ContainsKey(name) && oldState.Hashes.ContainsKey(name)) files.Remove(PayloadTarget(name,sourceDirectory));
                        }
                        if (desktop) {
                        // Build the shortcut beside its final name, preserving .lnk for WSH.
                        string stagedLink = Path.Combine(shortcutDirectory, ".cs-" + Guid.NewGuid().ToString("N") + ".lnk");
                        try {
                            configuration.CreateShortcut(stagedLink, Path.Combine(installDirectory, "CodexSwitch.exe"));
                            next.ShortcutHash = Hash(File.ReadAllBytes(stagedLink));
                            files.Replace(shortcutPath, File.ReadAllBytes(stagedLink));
                        } finally { if (File.Exists(stagedLink)) File.Delete(stagedLink); }
                        } else if (oldDesktop) files.Remove(shortcutPath);
                        PathValue pathAfter = pathBefore;
                        if ((!cli || moving) && oldCli) {
                            pathAfter = RemoveOwnedPath(pathBefore, oldState,sourceDirectory);
                            next.PathOwned = false;
                            next.PathBefore = pathAfter;
                            next.PathAfter = null;
                        }
                        if (cli && !ContainsPath(pathAfter.Text, installDirectory)) {
                            if (pathAfter.EffectiveKind == RegistryValueKind.ExpandString && HasEnvironmentVariableSyntax(installDirectory))
                                throw new InvalidOperationException("安装路径包含 %NAME% 环境变量语法，加入可展开的用户 PATH 会改变实际目录。请选择其他路径，或仅安装桌面组件。");
                            PathValue beforeAppend = pathAfter;
                            pathAfter = pathAfter.Append(installDirectory);
                            next.PathOwned = true;
                            next.PathBefore = beforeAppend;
                            next.PathAfter = pathAfter.Text;
                        }
                        files.Replace(targetStatePath, next.Write());
                        if (moving) files.Remove(statePath);
                        Fault("files");
                        if (!pathBefore.Same(pathAfter)) { pathWritten = pathAfter; WritePathChecked(pathBefore, pathAfter); }
                        Fault("path");
                        if (!RegistrySnapshot.Read(configuration.UninstallKey, RegistrationNames).Same(registration)) throw new InvalidOperationException("卸载登记正在被其他程序修改，请稍后重试。");
                        registryChanged = true;
                        WriteRegistration(next, payload, installDirectory);
                        registrationWritten = RegistrySnapshot.Read(configuration.UninstallKey, RegistrationNames);
                        Fault("registration");
                    } else {
                        foreach (string name in oldState.Hashes.Keys) files.Remove(PayloadTarget(name,sourceDirectory));
                        if (oldDesktop) files.Remove(shortcutPath);
                        files.Remove(statePath);
                        Fault("files");
                        PathValue after = RemoveOwnedPath(pathBefore, oldState,sourceDirectory);
                        if (!pathBefore.Same(after)) { pathWritten = after; WritePathChecked(pathBefore, after); }
                        Fault("path");
                        if (!RegistrySnapshot.Read(configuration.UninstallKey, RegistrationNames).Same(registration)) throw new InvalidOperationException("卸载登记正在被其他程序修改，请稍后重试。");
                        registryChanged = true;
                        DeleteRegistration();
                        registrationWritten = RegistrySnapshot.Read(configuration.UninstallKey, RegistrationNames);
                        Fault("registration");
                    }
                    // Once the transaction commits, a stale backup must not prevent
                    // verification and restart of the installed desktop.
                    bool cleaned;
                    try { cleaned = files.Commit(configuration.Fault); }
                    catch (Exception) {
                        if (updateDesktop == null || !files.IsCommitted) throw;
                        cleaned = false;
                    }
                    if (updateDesktop != null && !cleaned)
                        UpdateCleanupWarning = "更新已安装，部分旧备份未清理。";
                    RetainedHelperPath = files.RetainedHelperPath;
                } catch (Exception failure) {
                    if (files.IsCommitted) throw new InvalidOperationException("操作已提交，但旧缓存清理未完成；请保留安装目录和缓存后重试。", failure);
                    List<string> recovery = new List<string>();
                    if (registryChanged) {
                        try {
                            RegistrySnapshot current = RegistrySnapshot.Read(configuration.UninstallKey, RegistrationNames);
                            // An exception while writing registration still restores only the known fields.
                            if (registrationWritten == null || current.Same(registrationWritten)) registration.Restore(configuration.UninstallKey, RegistrationNames);
                            else recovery.Add("卸载登记已被其他程序更改");
                        } catch { recovery.Add("卸载登记恢复失败"); }
                    }
                    if (pathWritten != null) {
                        try {
                            if (PathValue.Read(configuration.EnvironmentKey).Same(pathWritten)) pathBefore.Write(configuration.EnvironmentKey);
                            else if (!PathValue.Read(configuration.EnvironmentKey).Same(pathBefore)) recovery.Add("PATH 已被其他程序更改");
                        } catch { recovery.Add("PATH 恢复失败"); }
                    }
                    try { files.Rollback(); } catch { recovery.Add("程序文件恢复失败，请保留安装目录中的 .cs-backup 文件"); }
                    if (!installDirectoryExisted) TryRemoveEmpty(installDirectory);
                    if (!shortcutDirectoryExisted) TryRemoveEmpty(shortcutDirectory);
                    if (!helperDirectoryExisted) TryRemoveEmpty(configuration.HelperDirectory);
                    if (recovery.Count != 0) throw new InvalidOperationException(Explain(failure) + "；" + String.Join("；", recovery.ToArray()) + "。请勿删除备份后重试。", failure);
                    throw;
                }
            }
            if ((uninstall || moving) && oldState.DirectoryOwned) TryRemoveEmpty(sourceDirectory);
            if (uninstall) TryRemoveEmpty(configuration.HelperDirectory);
            // When the chosen application directory is also the shortcut folder,
            // only the persisted application-directory ownership decides cleanup.
            if (!desktop && !SameDirectory(shortcutDirectory,sourceDirectory) && !SameDirectory(shortcutDirectory,installDirectory)) TryRemoveEmpty(shortcutDirectory);
            if (configuration.BroadcastEnvironment) NotifyEnvironment();
            if (updateDesktop != null) {
                try {
                    ValidateRoot(installDirectory);
                    using (var image = File.OpenRead(updateDesktop)) {
                        if (Hash(image) != next.Hashes["CodexSwitch.exe"]) throw new IOException();
                        using (Process.Start(new ProcessStartInfo(updateDesktop) { UseShellExecute = false, WorkingDirectory = installDirectory })) { }
                    }
                } catch (Exception error) {
                    throw new InstallFailure("更新已安装，但桌面程序未能自动启动。请手动打开 " + updateDesktop, error);
                }
            }
        }

        private void Fault(string point) { if (configuration.Fault != null) configuration.Fault(point); }
        private string PayloadTarget(string name, string directory) { return Path.Combine(name == "uninstall.exe" ? configuration.HelperDirectory : directory, name); }

        private static string Explain(Exception error)
        {
            if (error is PathTooLongException) return "安装路径过长，请缩短当前用户的配置路径后重试。";
            if (error is UnauthorizedAccessException) return "没有写入权限，或程序正在使用文件；请关闭 Codex Switch 和相关终端后重试。";
            if (error is IOException && !(error is InstallFileException)) return "文件正在使用或磁盘写入失败，请关闭 Codex Switch 和相关终端，检查磁盘后重试。" + error.Message;
            return error.Message;
        }

        private void CheckLegacy()
        {
            using (RegistryKey legacy = Registry.CurrentUser.OpenSubKey(configuration.LegacyKey)) {
                if (legacy != null && legacy.GetValue("InstallDirectory", null, RegistryValueOptions.DoNotExpandEnvironmentNames) != null) LegacyFound();
            }
            if (!configuration.CheckMachineLegacy) return;
            foreach (RegistryHive hive in new RegistryHive[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                foreach (RegistryView view in new RegistryView[] { RegistryView.Registry32, RegistryView.Registry64 })
                    using (RegistryKey root = RegistryKey.OpenBaseKey(hive, view))
                    using (RegistryKey uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall")) {
                        if (uninstall == null) continue;
                        foreach (string name in uninstall.GetSubKeyNames())
                            using (RegistryKey item = uninstall.OpenSubKey(name)) {
                                if (item == null) continue;
                                string display = item.GetValue("DisplayName") as string;
                                object windowsInstaller = item.GetValue("WindowsInstaller");
                                if (String.Equals(display, "Codex Switch", StringComparison.OrdinalIgnoreCase) && windowsInstaller is int && (int)windowsInstaller == 1) LegacyFound();
                            }
                    }
        }

        private static void LegacyFound()
        {
            throw new InvalidOperationException("检测到旧版 MSI 安装。请先在 Windows 设置 → 应用 → 已安装的应用中卸载旧版 Codex Switch，再重新运行本安装程序。账号存档会保留；不要直接覆盖旧版目录。");
        }

        private void WriteRegistration(InstallState state, Dictionary<string, byte[]> payload, string directory)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(configuration.UninstallKey)) {
                key.SetValue("NativeInstallerOwner", Owner, RegistryValueKind.String);
                key.SetValue("DisplayName", "Codex Switch", RegistryValueKind.String);
                key.SetValue("DisplayVersion", state.Version.ToString(3), RegistryValueKind.String);
                key.SetValue("Publisher", "Codex Switch contributors", RegistryValueKind.String);
                key.SetValue("InstallLocation", directory, RegistryValueKind.String);
                string helper = "\"" + PayloadTarget("uninstall.exe", directory) + "\"";
                key.SetValue("UninstallString", helper, RegistryValueKind.String);
                key.SetValue("QuietUninstallString", helper + " --quiet", RegistryValueKind.String);
                key.SetValue("DisplayIcon", "\"" + ((state.Components & InstallComponents.Desktop) != 0 ? Path.Combine(directory, "CodexSwitch.exe") : PayloadTarget("uninstall.exe",directory)) + "\",0", RegistryValueKind.String);
                key.SetValue("InstalledComponents", ComponentText(state.Components), RegistryValueKind.String);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                int total = 0; foreach (byte[] bytes in payload.Values) total += bytes.Length;
                key.SetValue("EstimatedSize", (total + 1023) / 1024, RegistryValueKind.DWord);
            }
        }

        private void DeleteRegistration()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(configuration.UninstallKey, true))
                if (key != null) foreach (string name in RegistrationNames) key.DeleteValue(name, false);
            TryDeleteEmptyKey(configuration.UninstallKey);
        }

        private void WritePathChecked(PathValue expected, PathValue next)
        {
            if (!PathValue.Read(configuration.EnvironmentKey).Same(expected)) throw new InvalidOperationException("用户 PATH 正在被其他程序修改，请稍后重试。");
            next.Write(configuration.EnvironmentKey);
        }

        private PathValue RemoveOwnedPath(PathValue current, InstallState state, string directory)
        {
            if (!state.PathOwned || !current.Exists) return current;
            if (String.Equals(current.Text, state.PathAfter, StringComparison.Ordinal) && current.Kind == state.PathBefore.EffectiveKind) return state.PathBefore;
            string[] entries = current.Text.Split(';');
            int count = 0;
            int index = -1;
            for (int i = 0; i < entries.Length; i++) if (SamePath(entries[i], directory)) { count++; if (String.Equals(entries[i], directory, StringComparison.Ordinal)) index = i; }
            // If the user duplicated or reformatted the entry, ownership is ambiguous: preserve it.
            if (count != 1 || index < 0) return current;
            List<string> kept = new List<string>(entries); kept.RemoveAt(index);
            return new PathValue(true, String.Join(";", kept.ToArray()), current.Kind);
        }

        private static bool ContainsPath(string value, string directory)
        {
            foreach (string entry in value.Split(';')) if (SamePath(entry, directory)) return true;
            return false;
        }

        private static bool SamePath(string entry, string directory)
        {
            string literal = entry.Trim().Trim('"').TrimEnd('\\', '/');
            if (String.Equals(literal,directory.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase)) return true;
            string candidate = Environment.ExpandEnvironmentVariables(literal).TrimEnd('\\', '/');
            try { return Path.IsPathRooted(candidate) && String.Equals(Path.GetFullPath(candidate), directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        private static bool HasEnvironmentVariableSyntax(string value)
        {
            for (int i = 0; i < value.Length; i++)
                if (value[i] == '%' && value.IndexOf('%',i + 1) > i + 1) return true;
            return false;
        }

        internal static void ValidateRoot(string directory)
        {
            if (String.IsNullOrWhiteSpace(directory) || directory.Length > 190 || directory.IndexOfAny(new char[] { ';', '"', '\r', '\n' }) >= 0)
                throw new InvalidOperationException("安装路径无效或过长，请检查当前用户的文件夹路径。");
            string full = Path.GetFullPath(directory);
            if (directory.Length < 4 || !Char.IsLetter(directory[0]) || directory[1] != ':' || directory[2] != '\\' || full.StartsWith(@"\\", StringComparison.Ordinal) || !String.Equals(full.TrimEnd('\\'), directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || full.TrimEnd('\\').Length <= 2)
                throw new InvalidOperationException("安装路径必须是当前用户的本地绝对路径。");
            foreach (string part in directory.Substring(3).Split('\\')) {
                if (part.Length == 0) continue;
                string device = part.Split('.')[0].ToUpperInvariant();
                bool reserved = device == "CON" || device == "PRN" || device == "AUX" || device == "NUL" ||
                    (device.Length == 4 && (device.StartsWith("COM",StringComparison.Ordinal) || device.StartsWith("LPT",StringComparison.Ordinal)) && device[3] >= '1' && device[3] <= '9');
                if (part.EndsWith(".",StringComparison.Ordinal) || part.EndsWith(" ",StringComparison.Ordinal) || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || reserved)
                    throw new InvalidOperationException("安装路径包含无效目录名称。");
            }
            string scan = full;
            while (!String.IsNullOrEmpty(scan)) {
                if (File.Exists(scan)) throw new InvalidOperationException("安装路径存在同名文件，请选择文件夹。");
                if ((Directory.Exists(scan) || File.Exists(scan)) && (File.GetAttributes(scan) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("安装路径包含链接或重解析点，已停止操作以保护其他文件。");
                scan = Path.GetDirectoryName(scan);
            }
        }

        private static string Hash(byte[] bytes) { using (SHA256 hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", ""); }
        private static string Hash(Stream stream) { stream.Position = 0; using (SHA256 hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", ""); }
        private static void TryRemoveEmpty(string directory) { try { if (Directory.Exists(directory)) Directory.Delete(directory, false); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        private static void TryDeleteEmptyKey(string path)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(path)) { if (key == null || key.ValueCount != 0 || key.SubKeyCount != 0) return; }
            Registry.CurrentUser.DeleteSubKey(path, false);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wparam, string lparam, uint flags, uint timeout, out UIntPtr result);
        private static void NotifyEnvironment() { UIntPtr result; SendMessageTimeout(new IntPtr(0xffff), 0x1a, UIntPtr.Zero, "Environment", 2, 1000, out result); }

        internal sealed class InstallFailure : Exception { internal InstallFailure(string message, Exception inner) : base(message, inner) { } }
        private sealed class InstallFileException : IOException
        {
            internal InstallFileException(string message) : base(message) { }
            internal InstallFileException(string message, Exception inner) : base(message, inner) { }
        }

        private sealed class PathValue
        {
            internal bool Exists;
            internal string Text;
            internal RegistryValueKind Kind;
            internal RegistryValueKind EffectiveKind { get { return Exists ? Kind : RegistryValueKind.ExpandString; } }
            internal PathValue(bool exists, string text, RegistryValueKind kind) { Exists = exists; Text = text; Kind = kind; }
            internal static PathValue Read(string path)
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(path)) {
                    object value = key == null ? null : key.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (value == null) return new PathValue(false, "", RegistryValueKind.ExpandString);
                    RegistryValueKind kind = key.GetValueKind("Path");
                    if (!(value is string) || (kind != RegistryValueKind.String && kind != RegistryValueKind.ExpandString)) throw new InvalidOperationException("用户 PATH 的注册表类型异常，已停止操作以保护原值。");
                    return new PathValue(true, (string)value, kind);
                }
            }
            internal PathValue Append(string entry) { return new PathValue(true, Text + (Text.Length == 0 || Text.EndsWith(";", StringComparison.Ordinal) ? "" : ";") + entry, EffectiveKind); }
            internal bool Same(PathValue other) { return Exists == other.Exists && (!Exists || (Text == other.Text && Kind == other.Kind)); }
            internal void Write(string path)
            {
                if (Exists) { using (RegistryKey key = Registry.CurrentUser.CreateSubKey(path)) key.SetValue("Path", Text, Kind); }
                else { using (RegistryKey key = Registry.CurrentUser.OpenSubKey(path, true)) if (key != null) key.DeleteValue("Path", false); }
            }
        }

        private sealed class RegistrySnapshot
        {
            internal bool Exists;
            private readonly Dictionary<string, object> values = new Dictionary<string, object>();
            private readonly Dictionary<string, RegistryValueKind> kinds = new Dictionary<string, RegistryValueKind>();
            internal object Value(string name) { object value; return values.TryGetValue(name, out value) ? value : null; }
            internal static RegistrySnapshot Read(string path, string[] names)
            {
                RegistrySnapshot snapshot = new RegistrySnapshot();
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(path)) {
                    if (key == null) return snapshot;
                    snapshot.Exists = true;
                    foreach (string name in names) {
                        object value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                        if (value != null) { snapshot.values.Add(name, value); snapshot.kinds.Add(name, key.GetValueKind(name)); }
                    }
                }
                return snapshot;
            }
            internal bool Same(RegistrySnapshot other)
            {
                if (Exists != other.Exists || values.Count != other.values.Count) return false;
                foreach (string name in values.Keys) if (!Object.Equals(Value(name), other.Value(name)) || kinds[name] != other.kinds[name]) return false;
                return true;
            }
            internal void Restore(string path, string[] names)
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(path)) {
                    foreach (string name in names) { if (values.ContainsKey(name)) key.SetValue(name, values[name], kinds[name]); else key.DeleteValue(name, false); }
                }
                if (!Exists) TryDeleteEmptyKey(path);
            }
        }

        private sealed class InstallState
        {
            internal Version Version;
            internal string Directory;
            internal bool DirectoryOwned;
            internal InstallComponents Components;
            internal Dictionary<string, string> Hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            internal string ShortcutHash;
            internal bool PathOwned;
            internal PathValue PathBefore;
            internal string PathAfter;
            internal byte[] Write()
            {
                XmlDocument document = new XmlDocument();
                XmlElement root = document.CreateElement("installation"); document.AppendChild(root);
                root.SetAttribute("owner", Owner); root.SetAttribute("version", Version.ToString()); root.SetAttribute("components", ComponentText(Components));
                if (Directory != null) root.SetAttribute("directory",Directory);
                root.SetAttribute("directoryOwned",DirectoryOwned ? "true" : "false");
                if (ShortcutHash != null) root.SetAttribute("shortcut", ShortcutHash);
                foreach (string name in Hashes.Keys) { XmlElement file = document.CreateElement("file"); file.SetAttribute("name", name); file.SetAttribute("sha256", Hashes[name]); root.AppendChild(file); }
                XmlElement path = document.CreateElement("path"); root.AppendChild(path);
                path.SetAttribute("owned", PathOwned ? "true" : "false"); path.SetAttribute("existed", PathBefore.Exists ? "true" : "false"); path.SetAttribute("kind", ((int)PathBefore.Kind).ToString());
                path.SetAttribute("before", PathBefore.Text); path.SetAttribute("after", PathAfter ?? "");
                using (MemoryStream output = new MemoryStream()) { document.Save(output); return output.ToArray(); }
            }
            internal static InstallState Read(byte[] bytes)
            {
                try {
                    if (bytes.Length > 1024 * 1024) throw new InvalidDataException();
                    XmlReaderSettings settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
                    XmlDocument document = new XmlDocument(); document.XmlResolver = null;
                    using (MemoryStream input = new MemoryStream(bytes)) using (XmlReader reader = XmlReader.Create(input, settings)) document.Load(reader);
                    XmlElement root = document.DocumentElement;
                    if (root == null || root.Name != "installation" || root.GetAttribute("owner") != Owner) throw new InvalidDataException();
                    InstallState state = new InstallState();
                    state.Version = new Version(root.GetAttribute("version"));
                    state.Directory = root.HasAttribute("directory") ? root.GetAttribute("directory") : null;
                    if (state.Directory != null) ValidateRoot(state.Directory);
                    state.DirectoryOwned = root.HasAttribute("directoryOwned") && Boolean.Parse(root.GetAttribute("directoryOwned"));
                    state.Components = root.HasAttribute("components") ? ParseComponents(root.GetAttribute("components")) : InstallComponents.All;
                    state.ShortcutHash = root.HasAttribute("shortcut") ? root.GetAttribute("shortcut") : null;
                    if ((state.Components & InstallComponents.Desktop) != 0) ValidateHash(state.ShortcutHash);
                    else if (state.ShortcutHash != null) throw new InvalidDataException();
                    foreach (XmlNode node in root.SelectNodes("file")) {
                        XmlElement file = (XmlElement)node; string name = file.GetAttribute("name"); string sha = file.GetAttribute("sha256");
                        if (Array.IndexOf(PayloadNames, name) < 0 || state.Hashes.ContainsKey(name)) throw new InvalidDataException();
                        ValidateHash(sha); state.Hashes.Add(name, sha);
                    }
                    foreach (string name in PayloadNames) if (state.Hashes.ContainsKey(name) != Includes(state.Components, name)) throw new InvalidDataException();
                    XmlElement path = (XmlElement)root.SelectSingleNode("path");
                    if (path == null) throw new InvalidDataException();
                    state.PathOwned = Boolean.Parse(path.GetAttribute("owned"));
                    if (state.PathOwned && (state.Components & InstallComponents.Cli) == 0) throw new InvalidDataException();
                    RegistryValueKind kind = (RegistryValueKind)Int32.Parse(path.GetAttribute("kind"));
                    if (kind != RegistryValueKind.String && kind != RegistryValueKind.ExpandString) throw new InvalidDataException();
                    state.PathBefore = new PathValue(Boolean.Parse(path.GetAttribute("existed")), path.GetAttribute("before"), kind);
                    state.PathAfter = path.GetAttribute("after");
                    return state;
                } catch (Exception error) { throw new InvalidOperationException("安装归属记录损坏，已停止操作以保护现有文件。请保留安装目录并重新下载安装程序。", error); }
            }
            private static void ValidateHash(string sha)
            {
                if (sha == null || sha.Length != 64) throw new InvalidDataException();
                foreach (char character in sha) if (!((character >= '0' && character <= '9') || (character >= 'A' && character <= 'F'))) throw new InvalidDataException();
            }
        }

        private sealed class FileTransaction : IDisposable
        {
            private sealed class Entry
            {
                internal string Target;
                internal string Backup;
                internal FileStream OldLock;
                internal FileStream NewLock;
                internal bool Changed;
                internal bool HadFile;
                internal bool RunningHelper;
            }
            private readonly List<Entry> entries = new List<Entry>();
            private readonly Action<string> fault;
            private bool completed;
            private const uint ReadWriteDeleteAccess = 0xc0010000;
            private const uint ReadDeleteAccess = 0x80010000;
            private const uint ShareDelete = 4;
            private const uint ShareReadDelete = 5;
            private const uint CreateNew = 1;
            private const uint OpenExisting = 3;
            private const uint NormalAttributes = 0x80;
            private const uint OpenReparsePoint = 0x00200000;
            private const int FileRenameInfo = 3;
            private const int FileDispositionInfo = 4;
            internal bool IsCommitted { get { return completed; } }
            internal string RetainedHelperPath { get; private set; }
            internal FileTransaction(Action<string> fault) { this.fault = fault; }
            [StructLayout(LayoutKind.Sequential)]
            private struct Disposition { [MarshalAs(UnmanagedType.U1)] internal bool DeleteFile; }
            [StructLayout(LayoutKind.Sequential)]
            private struct RenameInfo { internal uint Flags; internal IntPtr RootDirectory; internal uint FileNameLength; internal ushort FileName; }
            [StructLayout(LayoutKind.Sequential)]
            private struct FileInfo
            {
                internal uint Attributes;
                internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
                internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
            }
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref Disposition info, uint size);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, IntPtr info, uint size);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
            private static bool IsPlainOwnedFile(uint attributes, uint links)
            {
                return (attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0 && links == 1;
            }
            private static FileStream OpenOwnedFile(string path, bool create, bool runningHelper)
            {
                // Retain DELETE access on the same object used by the ownership hash.
                SafeFileHandle handle = CreateFile(path, runningHelper ? ReadDeleteAccess : ReadWriteDeleteAccess,
                    runningHelper ? ShareReadDelete : ShareDelete, IntPtr.Zero, create ? CreateNew : OpenExisting,
                    NormalAttributes | (create ? 0u : OpenReparsePoint), IntPtr.Zero);
                if (handle.IsInvalid) {
                    int error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new IOException("无法打开安装文件。", new System.ComponentModel.Win32Exception(error));
                }
                try {
                    // Check the opened leaf itself before hashing or changing it. A
                    // preceding pathname check cannot establish this handle's ownership.
                    FileInfo info;
                    if (!GetFileInformationByHandle(handle, out info))
                        throw new InstallFileException("无法核验安装文件归属，已停止操作以保护文件。");
                    if (!IsPlainOwnedFile(info.Attributes, info.Links))
                        throw new InstallFileException("目标不是单链接普通文件，已停止操作以保护其他文件。");
                    return new FileStream(handle, runningHelper ? FileAccess.Read : FileAccess.ReadWrite);
                }
                catch { handle.Dispose(); throw; }
            }
            private static void RenameOwnedFile(FileStream stream, string destination)
            {
                // FILE_RENAME_INFO uses a variable-length UTF-16 filename. Flags=0
                // means ReplaceIfExists=false, including on recovery to the old name.
                byte[] name = Encoding.Unicode.GetBytes(destination);
                int offset = Marshal.OffsetOf(typeof(RenameInfo), "FileName").ToInt32();
                int size = Math.Max(Marshal.SizeOf(typeof(RenameInfo)), offset + name.Length + 2);
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try {
                    Marshal.StructureToPtr(new RenameInfo { FileNameLength = (uint)name.Length }, buffer, false);
                    Marshal.Copy(name, 0, IntPtr.Add(buffer, offset), name.Length);
                    Marshal.WriteInt16(buffer, offset + name.Length, 0);
                    if (!SetFileInformationByHandle(stream.SafeFileHandle, FileRenameInfo, buffer, (uint)size))
                        throw new IOException("安装文件移动未完成，已保留文件及备份。", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
                } finally { Marshal.FreeHGlobal(buffer); }
            }
            private static void RemoveOwnedFile(FileStream stream)
            {
                Disposition deletion = new Disposition { DeleteFile = true };
                if (!SetFileInformationByHandle(stream.SafeFileHandle, FileDispositionInfo, ref deletion, (uint)Marshal.SizeOf(typeof(Disposition))))
                    throw new IOException("本次安装文件无法回滚，已保留现场。", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            }
            internal void Acquire(string target, string expectedHash) { Acquire(target, expectedHash, false); }
            internal void Acquire(string target, string expectedHash, bool runningHelper)
            {
                ValidateRoot(Path.GetDirectoryName(target));
                if (Directory.Exists(target)) throw new InstallFileException("目标位置存在不属于本程序的文件夹：" + Path.GetFileName(target));
                Entry entry = new Entry { Target = target, HadFile = File.Exists(target), RunningHelper = runningHelper };
                entries.Add(entry);
                if (!entry.HadFile) return;
                if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw new InstallFileException("目标文件是链接，已停止操作以保护其他文件。");
                if (expectedHash == null) throw new InstallFileException("目标文件不属于本安装程序，已停止操作：" + Path.GetFileName(target));
                try { entry.OldLock = OpenOwnedFile(target, false, runningHelper); }
                catch (InstallFileException) { throw; }
                catch (IOException error) { throw new InstallFileException("程序文件正在使用，请关闭 Codex Switch 和相关终端后重试：" + Path.GetFileName(target), error); }
                if (Hash(entry.OldLock) != expectedHash) throw new InstallFileException("已安装文件已被修改，已停止操作以保护文件：" + Path.GetFileName(target));
            }
            private Entry Find(string target) { foreach (Entry entry in entries) if (entry.Target == target) return entry; throw new InvalidOperationException("未锁定的安装目标。"); }
            internal void Replace(string target, byte[] bytes)
            {
                Entry entry = Find(target);
                string staged = target + ".cs-new-" + Guid.NewGuid().ToString("N");
                // Keep the same handle through staging, publication and rollback. Other
                // processes may rename it, but never redirect our rollback to another file.
                entry.NewLock = OpenOwnedFile(staged, true, false);
                entry.NewLock.Write(bytes, 0, bytes.Length);
                entry.NewLock.Flush(true);
                MoveOld(entry);
                if (fault != null) fault("publish:" + Path.GetFileName(target));
                RenameOwnedFile(entry.NewLock, target);
                entry.Changed = true;
            }
            internal void Remove(string target) { Entry entry = Find(target); MoveOld(entry); }
            private void MoveOld(Entry entry)
            {
                if (!entry.HadFile) return;
                entry.Backup = entry.Target + ".cs-backup-" + Guid.NewGuid().ToString("N");
                if (fault != null) fault("move:" + Path.GetFileName(entry.Target));
                RenameOwnedFile(entry.OldLock, entry.Backup);
                entry.Changed = true;
            }
            internal bool Commit(Action<string> fault)
            {
                // No destructive cleanup occurs until all replacements and registry writes succeeded.
                completed = true;
                bool cleaned = true;
                foreach (Entry entry in entries) {
                    try {
                        if (entry.Backup != null) {
                            if (entry.RunningHelper) RetainedHelperPath = entry.Backup;
                            // Cleanup is after the commit point. Keep this unique obsolete
                            // backup on failure; never undo the committed PATH/registration.
                            else { if (fault != null) fault("cleanup"); RemoveOwnedFile(entry.OldLock); }
                        }
                    } catch (Exception) { cleaned = false; }
                    finally {
                        try { if (entry.OldLock != null) entry.OldLock.Dispose(); } catch (IOException) { cleaned = false; } finally { entry.OldLock = null; }
                        try { if (entry.NewLock != null) entry.NewLock.Dispose(); } catch (IOException) { cleaned = false; } finally { entry.NewLock = null; }
                    }
                }
                return cleaned;
            }
            internal void Rollback()
            {
                if (completed) return;
                Exception problem = null;
                for (int i = entries.Count - 1; i >= 0; i--) {
                    Entry entry = entries[i];
                    try {
                        if (entry.NewLock != null) {
                            RemoveOwnedFile(entry.NewLock);
                            entry.NewLock.Dispose();
                            entry.NewLock = null;
                        }
                        if (entry.Changed) {
                            // No path-based deletion: an independently recreated target
                            // stays in place, and the old backup remains available.
                            if (File.Exists(entry.Target) || Directory.Exists(entry.Target))
                                throw new InstallFileException("目标位置已被其他文件占用，已保留该文件和原程序备份。");
                            if (entry.Backup != null) RenameOwnedFile(entry.OldLock, entry.Target);
                        }
                    } catch (Exception error) { problem = error; }
                }
                completed = true;
                if (problem != null) throw problem;
            }
            public void Dispose()
            {
                foreach (Entry entry in entries) { if (entry.OldLock != null) entry.OldLock.Dispose(); if (entry.NewLock != null) entry.NewLock.Dispose(); }
            }
        }
    }
}

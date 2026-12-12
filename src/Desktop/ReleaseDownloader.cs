using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace CodexSwitch
{
    internal sealed class VerifiedInstaller : IDisposable
    {
        private FileStream lockedFile;
        private readonly ReleaseCache cache;
        private bool handedOff;

        internal string Path { get; private set; }

        internal VerifiedInstaller(string path, FileStream lockedFile, ReleaseCache cache)
        {
            Path = path;
            this.lockedFile = lockedFile;
            this.cache = cache;
        }

        internal void MarkHandedOff()
        {
            if (lockedFile == null) throw new ObjectDisposedException("VerifiedInstaller");
            if (handedOff) return;
            handedOff = true;
            ReleaseCache.MarkHandedOff(Path);
        }

        public void Dispose()
        {
            if (lockedFile == null) return;
            try
            {
                lockedFile.Dispose();
                if (!handedOff) ReleaseCache.TryDelete(Path);
            }
            finally
            {
                lockedFile = null;
                cache.Dispose();
            }
        }
    }

    internal static class ReleaseDownloader
    {
        private const int RequestTimeoutMilliseconds = 15000;
        private const int DownloadTimeoutMilliseconds = 180000;
        private const int ProgressIntervalMilliseconds = 150;

        internal static VerifiedInstaller Download(ReleaseArtifact artifact, Action<long, long> progress, CancellationToken token)
        {
            return Download(artifact, progress, token, DefaultCachePath(), null);
        }

        internal static VerifiedInstaller Download(ReleaseArtifact artifact, Action<long, long> progress, CancellationToken token,
            string cachePath, Func<HttpWebRequest, ReleaseDownloadResponse> send)
        {
            if (!ReleaseCheck.IsOfficialArtifact(artifact)) throw new ArgumentException("Invalid release artifact.", "artifact");
            token.ThrowIfCancellationRequested();
            send = send ?? Send;

            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(DownloadTimeoutMilliseconds);
                try
                {
                    return DownloadCore(artifact, progress, deadline.Token, cachePath, send);
                }
                catch (WebException)
                {
                    ThrowIfStopped(token, deadline.Token);
                    throw new IOException("Could not download the release installer.");
                }
                catch (IOException)
                {
                    ThrowIfStopped(token, deadline.Token);
                    throw;
                }
                catch (OperationCanceledException)
                {
                    ThrowIfStopped(token, deadline.Token);
                    throw;
                }
            }
        }

        private static void ThrowIfStopped(CancellationToken token, CancellationToken deadline)
        {
            token.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw new TimeoutException("Release download exceeded its time limit.");
        }

        private static VerifiedInstaller DownloadCore(ReleaseArtifact artifact, Action<long, long> progress, CancellationToken token,
            string cachePath, Func<HttpWebRequest, ReleaseDownloadResponse> send)
        {
            ReleaseCache cache = ReleaseCache.Open(cachePath, true);
            string path = Path.Combine(cache.Path, Guid.NewGuid().ToString("N") + "-" + artifact.FileName);
            FileStream lockedFile = null;
            bool created = false;
            bool verified = false;
            try
            {
                string storage = FindStorageUrl(artifact.DownloadUrl, send, token);
                token.ThrowIfCancellationRequested();
                var request = CreateRequest(storage);
                using (token.Register(request.Abort))
                using (ReleaseDownloadResponse response = send(request))
                {
                    if (response.StatusCode != 200 || response.Body == null ||
                        (response.ContentLength >= 0 && response.ContentLength != artifact.Size))
                        throw new IOException("Invalid release download response.");

                    using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        created = true;
                        Copy(response.Body, output, artifact.Size, progress, token);
                    }
                }

                token.ThrowIfCancellationRequested();
                // Reopen read-only for the Windows image loader and verify the bytes on this exact handle.
                lockedFile = ReleaseCache.OpenInstaller(path);
                if (progress != null) progress(artifact.Size, artifact.Size);
                token.ThrowIfCancellationRequested();
                using (var hash = SHA256.Create())
                {
                    if (lockedFile.Length != artifact.Size || !String.Equals("sha256:" + BitConverter.ToString(hash.ComputeHash(lockedFile)).Replace("-", ""),
                        artifact.Digest, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Release download failed integrity verification.");
                }
                token.ThrowIfCancellationRequested();
                var installer = new VerifiedInstaller(path, lockedFile, cache);
                verified = true;
                return installer;
            }
            finally
            {
                if (!verified)
                {
                    if (lockedFile != null) lockedFile.Dispose();
                    if (created) ReleaseCache.TryDelete(path);
                    cache.Dispose();
                }
            }
        }

        private static string FindStorageUrl(string url, Func<HttpWebRequest, ReleaseDownloadResponse> send, CancellationToken token)
        {
            var request = CreateRequest(url);
            using (token.Register(request.Abort))
            using (ReleaseDownloadResponse response = send(request))
            {
                if (response.StatusCode != 302 || !ReleaseCheck.IsOfficialAssetAddress(response.Location))
                    throw new IOException("Invalid release download redirect.");
                return response.Location;
            }
        }

        private static HttpWebRequest CreateRequest(string url)
        {
            HttpWebRequest request = ReleaseCheck.CreateRequest(url, "GET");
            request.Accept = "application/octet-stream";
            request.Timeout = RequestTimeoutMilliseconds;
            request.ReadWriteTimeout = RequestTimeoutMilliseconds;
            return request;
        }

        private static ReleaseDownloadResponse Send(HttpWebRequest request)
        {
            HttpWebResponse response;
            try { response = (HttpWebResponse)request.GetResponse(); }
            catch (WebException error)
            {
                response = error.Response as HttpWebResponse;
                if (response == null) throw;
            }

            try
            {
                return new ReleaseDownloadResponse((int)response.StatusCode, response.Headers[HttpResponseHeader.Location], response.ContentLength,
                    response.StatusCode == HttpStatusCode.OK ? response.GetResponseStream() : null, response);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        private static void Copy(Stream source, Stream output, long size, Action<long, long> progress, CancellationToken token)
        {
            var buffer = new byte[65536];
            var sinceProgress = Stopwatch.StartNew();
            long received = 0;
            if (progress != null) progress(received, size);
            while (received < size)
            {
                token.ThrowIfCancellationRequested();
                int read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, size - received));
                if (read == 0) throw new IOException("Release download ended early.");
                output.Write(buffer, 0, read);
                received += read;
                if (progress != null && received < size && sinceProgress.ElapsedMilliseconds >= ProgressIntervalMilliseconds)
                {
                    progress(received, size);
                    sinceProgress.Restart();
                }
            }
            token.ThrowIfCancellationRequested();
            if (source.ReadByte() != -1) throw new IOException("Release download exceeded its published size.");
        }

        private static string DefaultCachePath()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrEmpty(local)) throw new IOException("Local update cache is unavailable.");
            return Path.Combine(local, "CodexSwitch-UpdateCache");
        }

        internal static void CleanupHandedOff()
        {
            try { CleanupHandedOff(DefaultCachePath()); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void CleanupHandedOff(string cachePath)
        {
            using (ReleaseCache cache = ReleaseCache.Open(cachePath, false))
            {
                if (cache != null) cache.Cleanup();
            }
        }
    }

    internal sealed class ReleaseDownloadResponse : IDisposable
    {
        internal readonly int StatusCode;
        internal readonly string Location;
        internal readonly long ContentLength;
        internal readonly Stream Body;
        private readonly IDisposable owner;

        internal ReleaseDownloadResponse(int statusCode, string location, long contentLength, Stream body, IDisposable owner = null)
        {
            StatusCode = statusCode;
            Location = location;
            ContentLength = contentLength;
            Body = body;
            this.owner = owner;
        }

        public void Dispose()
        {
            try { if (Body != null) Body.Dispose(); }
            finally { if (owner != null) owner.Dispose(); }
        }
    }

    internal sealed class ReleaseCache : IDisposable
    {
        private const uint GenericRead = 0x80000000;
        private const uint GenericExecute = 0x20000000;
        private const uint ReadControl = 0x00020000;
        private const uint OwnerSecurityInformation = 1;
        private const uint DaclSecurityInformation = 4;
        private const uint DeleteAccess = 0x00010000;
        private const uint ListDirectoryAccess = 1;
        private const uint OpenExisting = 3;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint BackupSemantics = 0x02000000;
        private const int FileDispositionInfo = 4;
        private const int FileNotFound = 2;
        private const string MarkerSuffix = ".handed-off";
        private static readonly Regex MarkerName = new Regex(
            @"\A[a-f0-9]{32}-CodexSwitch-Setup-[0-9]{1,10}\.[0-9]{1,10}\.[0-9]{1,10}-x64\.exe\.handed-off\z", RegexOptions.CultureInvariant);

        private readonly List<SafeFileHandle> directories = new List<SafeFileHandle>();
        internal string Path { get; private set; }

        private ReleaseCache(string path)
        {
            Path = path;
        }

        internal static ReleaseCache Open(string path, bool create)
        {
            string fullPath = System.IO.Path.GetFullPath(path);
            string root = System.IO.Path.GetPathRoot(fullPath);
            if (!Regex.IsMatch(root, @"\A[A-Za-z]:\\\z") || fullPath == root)
                throw new IOException("Update cache must be in a local directory.");

            var cache = new ReleaseCache(fullPath);
            bool opened = false;
            try
            {
                cache.PinParents(System.IO.Path.GetDirectoryName(fullPath));
                if (!Directory.Exists(fullPath))
                {
                    if (!create) return null;
                    Directory.CreateDirectory(fullPath, PrivateDirectorySecurity());
                }
                SafeFileHandle directory = cache.PinDirectory(fullPath, ReadControl);
                VerifyPermissions(directory);
                opened = true;
                return cache;
            }
            finally
            {
                if (!opened) cache.Dispose();
            }
        }

        private static DirectorySecurity PrivateDirectorySecurity()
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                const InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                security.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl,
                    inheritance, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
            }
            return security;
        }

        private static void VerifyPermissions(SafeFileHandle directory)
        {
            // Query the pinned directory itself, including after a concurrent CreateDirectory.
            const uint sections = OwnerSecurityInformation | DaclSecurityInformation;
            uint size;
            GetKernelObjectSecurity(directory, sections, null, 0, out size);
            if (size == 0) throw new IOException("Cannot read update cache permissions.");
            var buffer = new byte[size];
            if (!GetKernelObjectSecurity(directory, sections, buffer, size, out size))
                throw new IOException("Cannot read update cache permissions.");
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                if (!HasSafePermissions(new RawSecurityDescriptor(buffer, 0), identity.User))
                    throw new IOException("Update cache permissions are unsafe.");
            }
        }

        internal static bool HasSafePermissions(RawSecurityDescriptor security, SecurityIdentifier user)
        {
            if (!IsTrusted(security.Owner, user) || security.DiscretionaryAcl == null) return false;
            const uint readOnly = GenericRead | GenericExecute | (uint)(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
            // Include inherit-only entries: they can grant write access to newly created installers.
            foreach (GenericAce entry in security.DiscretionaryAcl)
            {
                if (entry.AceType == AceType.AccessDenied) continue;
                var allow = entry as CommonAce;
                if (allow == null || allow.AceType != AceType.AccessAllowed) return false;
                if (!IsTrusted(allow.SecurityIdentifier, user) && ((uint)allow.AccessMask & ~readOnly) != 0) return false;
            }
            return true;
        }

        private static bool IsTrusted(SecurityIdentifier sid, SecurityIdentifier user)
        {
            return sid != null && (sid.Equals(user) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        }

        private void PinParents(string path)
        {
            string parent = System.IO.Path.GetDirectoryName(path);
            if (parent != null) PinParents(parent);
            PinDirectory(path);
        }

        private SafeFileHandle PinDirectory(string path, uint additionalAccess = 0)
        {
            SafeFileHandle handle = OpenPath(path, ListDirectoryAccess | additionalAccess, (uint)FileShare.Read, BackupSemantics);
            if (!CheckHandle(handle, true))
            {
                handle.Dispose();
                throw new IOException("Update cache directory is unavailable or unsafe.");
            }
            directories.Add(handle);
            return handle;
        }

        internal static FileStream OpenInstaller(string path)
        {
            SafeFileHandle handle = OpenPath(path, GenericRead, (uint)FileShare.Read, 0);
            try
            {
                if (!CheckHandle(handle, false)) throw new IOException("Downloaded file is unavailable or unsafe.");
                return new FileStream(handle, FileAccess.Read);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        internal static void MarkHandedOff(string path)
        {
            // The installation may already have started, so failure to write the cleanup marker is non-fatal.
            try { using (new FileStream(path + MarkerSuffix, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { } }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal void Cleanup()
        {
            foreach (string marker in Directory.EnumerateFiles(Path, "*" + MarkerSuffix))
            {
                if (!MarkerName.IsMatch(System.IO.Path.GetFileName(marker))) continue;
                using (SafeFileHandle handle = OpenPath(marker, GenericRead, (uint)FileShare.Read, 0))
                {
                    if (!CheckHandle(handle, false)) continue;
                    if (!TryDelete(marker.Substring(0, marker.Length - MarkerSuffix.Length))) continue;
                }
                TryDelete(marker);
            }
        }

        internal static bool TryDelete(string path)
        {
            using (SafeFileHandle handle = OpenPath(path, GenericRead | DeleteAccess, 0, 0))
            {
                int error = Marshal.GetLastWin32Error();
                if (handle.IsInvalid) return error == FileNotFound;
                if (!CheckHandle(handle, false)) return false;
                byte delete = 1;
                return SetFileInformationByHandle(handle, FileDispositionInfo, ref delete, 1);
            }
        }

        private static SafeFileHandle OpenPath(string path, uint access, uint share, uint flags)
        {
            return CreateFile(path, access, share, IntPtr.Zero, OpenExisting, flags | OpenReparsePoint, IntPtr.Zero);
        }

        private static bool CheckHandle(SafeFileHandle handle, bool directory)
        {
            FileInformation info;
            return !handle.IsInvalid && GetFileInformationByHandle(handle, out info) &&
                (info.Attributes & FileAttributes.ReparsePoint) == 0 && ((info.Attributes & FileAttributes.Directory) != 0) == directory &&
                (directory || info.Links == 1);
        }

        public void Dispose()
        {
            for (int index = directories.Count - 1; index >= 0; index--) directories[index].Dispose();
            directories.Clear();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            internal FileAttributes Attributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetKernelObjectSecurity(SafeFileHandle handle, uint sections, [Out] byte[] descriptor,
            uint length, out uint required);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte data, uint size);
    }
}

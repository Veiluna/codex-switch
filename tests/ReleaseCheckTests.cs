using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace CodexSwitch
{
    internal static class ReleaseCheckTests
    {
        private const string Installer = "CodexSwitch-Setup-0.4.10-x64.exe";
        private const string Download = "https://github.com/Veiluna/codex-switch/releases/download/v0.4.10/" + Installer;
        private const string Storage = "https://release-assets.githubusercontent.com/github-production-release-asset/example?signature=fictional";
        private const string Digest = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        private static readonly Version Installed = new Version(0, 4, 9, 123);
        private static int assertions;

        internal static int Main(string[] args)
        {
            try
            {
                if (args.Length == 2 && (args[0] == "--live" || args[0] == "--live-fallback"))
                    return SmokeTest(args[1], args[0] == "--live-fallback");
                if (args.Length == 2 && args[0] == "--fixture")
                {
                    using (EventWaitHandle stop = EventWaitHandle.OpenExisting(args[1]))
                        return stop.WaitOne(15000) ? 0 : 1;
                }
                VerifyVersions();
                VerifyReleaseMetadata();
                VerifyEscapedKeys();
                VerifyAssets();
                VerifyTransport();
                VerifyRateLimitFallback();
                VerifyFallbackIntegrity();
                VerifyArtifact();
                VerifyDownload(args[0]);
                VerifyHandoff(args[0]);
                VerifyCachePermissions(args[0]);
                VerifyCacheDescriptors();
                if (args.Length == 2) VerifyLinkedCache(args[1]);
                Console.WriteLine("Release check passed ({0} assertions).", assertions);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        private static void VerifyArtifact()
        {
            string asset = Asset(Installer, "uploaded", Download);
            ReleaseCheckResult result = Check(Release("[" + WithIntegrity(asset, "3", "\"" + Digest + "\"") + "]"));
            Assert(result.Artifact != null && result.Artifact.FileName == Installer && result.Artifact.DownloadUrl == Download && result.Artifact.Size == 3,
                "Expose a download artifact only after validating release asset integrity metadata.");
            Assert(Check(Release("[" + WithIntegrity(asset, "3", "\"" + Digest + "\"") + "]"), new Version(0, 4, 10)).Artifact == null,
                "Do not expose an installable artifact for a non-update.");
            Assert(Check(Release("[" + WithIntegrity(asset, "134217728", "\"" + Digest + "\"") + "]")).Artifact.Size == 134217728,
                "Accept the maximum allowed installer size.");

            foreach (string size in new[] { "0", "-1", "134217729", "9223372036854775808", "3.0", "3e0", "\"3\"", "null", "2,\"size\":3" })
                AssertDiscoveryOnly(Check(Release("[" + WithIntegrity(asset, size, "\"" + Digest + "\"") + "]")));
            foreach (string digest in new[] { "null", "false", "\"\"", "\"" + Digest.Substring(0, Digest.Length - 1) + "\"",
                "\"sha512:" + Digest.Substring(7) + "\"", "\"" + Digest + "\\n\"", "\"" + Digest.Replace('b', 'z') + "\"", "null,\"digest\":\"" + Digest + "\"" })
                AssertDiscoveryOnly(Check(Release("[" + WithIntegrity(asset, "3", digest) + "]")));
            AssertDiscoveryOnly(Check(ValidRelease()));
            ReleaseCheckResult fallback = ReleaseCheck.Check(Installed, request => request.Method == "GET"
                ? new ReleaseHttpResponse(429, null, null)
                : new ReleaseHttpResponse(302, request.Address.AbsoluteUri == Download ? Storage : "https://github.com/Veiluna/codex-switch/releases/tag/v0.4.10", null));
            AssertError(fallback, "0.4.10", "Do not offer an update if the public digest cannot be verified.");
        }

        private static void AssertDiscoveryOnly(ReleaseCheckResult result)
        {
            Assert(result.Status == ReleaseCheckStatus.UpdateAvailable && result.LatestVersion == "0.4.10" && result.Artifact == null,
                "Missing or invalid integrity metadata permits version discovery only.");
        }

        private static void VerifyDownload(string cache)
        {
            string asset = WithIntegrity(Asset(Installer, "uploaded", Download), "3", "\"" + Digest + "\"");
            ReleaseArtifact artifact = Check(Release("[" + asset + "]")).Artifact;
            int requests = 0;
            Func<HttpWebRequest, ReleaseDownloadResponse> good = request =>
            {
                requests++;
                Assert(request.Method == "GET" && !request.AllowAutoRedirect && request.Credentials == null && !request.UseDefaultCredentials &&
                    request.Headers["Authorization"] == null && request.CookieContainer == null, "Download with anonymous GET and manual redirects.");
                if (request.Address.AbsoluteUri == Download) return new ReleaseDownloadResponse(302, Storage, 0, null);
                Assert(request.Address.AbsoluteUri == Storage, "Follow only the validated storage redirect.");
                return new ReleaseDownloadResponse(200, null, 3, new MemoryStream(Encode("abc")));
            };
            string path;
            long progress = -1;
            using (VerifiedInstaller installer = ReleaseDownloader.Download(artifact, (received, total) =>
            {
                Assert(received >= progress && total == 3 && received <= total, "Report monotonic progress against verified metadata size.");
                progress = received;
            }, CancellationToken.None, cache, good))
            {
                path = installer.Path;
                Assert(requests == 2 && progress == 3 && File.ReadAllText(path) == "abc", "Return the complete verified installer with one redirect.");
                Expect<IOException>(() => File.WriteAllText(path, "tamper"));
                Expect<IOException>(() => File.Delete(path));
            }
            Assert(!File.Exists(path), "Delete an unlaunched verified installer when released.");

            foreach (var response in new[] { new ReleaseDownloadResponse(302, Storage, 0, null),
                new ReleaseDownloadResponse(206, null, 3, new MemoryStream(Encode("abc"))),
                new ReleaseDownloadResponse(200, null, 4, new MemoryStream(Encode("abc"))),
                new ReleaseDownloadResponse(200, null, -1, new MemoryStream(Encode("ab"))),
                new ReleaseDownloadResponse(200, null, -1, new MemoryStream(Encode("abcd"))) })
            {
                Expect<IOException>(() => ReleaseDownloader.Download(artifact, null, CancellationToken.None, cache, request =>
                    request.Address.AbsoluteUri == Download ? new ReleaseDownloadResponse(302, Storage, 0, null) : response));
                Assert(Directory.GetFileSystemEntries(cache).Length == 0, "Failed downloads leave no installer files.");
            }
            bool verifying = false;
            Expect<IOException>(() => ReleaseDownloader.Download(artifact, (received, total) => verifying = received == total, CancellationToken.None, cache, request =>
                request.Address.AbsoluteUri == Download ? new ReleaseDownloadResponse(302, Storage, 0, null) :
                new ReleaseDownloadResponse(200, null, 3, new MemoryStream(Encode("bad")))));
            Assert(verifying && Directory.GetFileSystemEntries(cache).Length == 0, "Report verification before rejecting a digest mismatch and remove the rejected file.");
            foreach (string redirect in new[] { null, "https://example.invalid/asset", Storage.Replace("https://", "http://"),
                Storage.Replace(".com/", ".com:443/"), Storage + "#fragment", Storage.Replace(".com/", ".com.example.invalid/") })
            {
                requests = 0;
                Expect<IOException>(() => ReleaseDownloader.Download(artifact, null, CancellationToken.None, cache, request =>
                {
                    requests++;
                    return new ReleaseDownloadResponse(302, redirect, 0, null);
                }));
                Assert(requests == 1, "Reject an untrusted redirect before requesting it.");
            }
            using (var cancellation = new CancellationTokenSource())
            {
                Expect<OperationCanceledException>(() => ReleaseDownloader.Download(artifact, (received, total) => cancellation.Cancel(), cancellation.Token, cache, good));
                Assert(Directory.GetFileSystemEntries(cache).Length == 0, "Cancellation removes a partial download.");
            }
            Expect<IOException>(() => ReleaseDownloader.Download(artifact, null, CancellationToken.None, cache, request =>
            {
                throw new WebException("fictional URL with signed query", WebExceptionStatus.Timeout);
            }));
            using (VerifiedInstaller installer = ReleaseDownloader.Download(artifact, null, CancellationToken.None, cache, good))
            {
                path = installer.Path;
                installer.MarkHandedOff();
                ReleaseDownloader.CleanupHandedOff(cache);
                Assert(File.Exists(path), "Cleanup skips a locked verified installer.");
            }
            Assert(File.Exists(path), "Leave a handed-off installer available to its process.");
            string unrelated = Path.Combine(cache, "other.exe");
            File.WriteAllText(unrelated, "keep");
            ReleaseDownloader.CleanupHandedOff(cache);
            Assert(!File.Exists(path) && File.Exists(unrelated), "Cleanup removes only the released installer with its marker.");
        }

        private static void VerifyHandoff(string cache)
        {
            byte[] fixture = File.ReadAllBytes(typeof(ReleaseCheckTests).Assembly.Location);
            string digest;
            using (var hash = SHA256.Create()) digest = "sha256:" + BitConverter.ToString(hash.ComputeHash(fixture)).Replace("-", "");
            string asset = WithIntegrity(Asset(Installer, "uploaded", Download), fixture.Length.ToString(CultureInfo.InvariantCulture), "\"" + digest + "\"");
            ReleaseArtifact artifact = Check(Release("[" + asset + "]")).Artifact;
            string stopEvent = "CodexSwitch-ReleaseFixture-" + Guid.NewGuid().ToString("N");
            string path = null;
            Process child = null;
            using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, stopEvent))
            {
                try
                {
                    using (VerifiedInstaller installer = ReleaseDownloader.Download(artifact, null, CancellationToken.None, cache, request =>
                        request.Address.AbsoluteUri == Download ? new ReleaseDownloadResponse(302, Storage, 0, null) :
                        new ReleaseDownloadResponse(200, null, fixture.Length, new MemoryStream(fixture))))
                    {
                        path = installer.Path;
                        child = Process.Start(new ProcessStartInfo(path, "--fixture " + stopEvent) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
                        Assert(child != null, "Windows starts the test executable while its verified handle denies writes and deletion.");
                        installer.MarkHandedOff();
                    }
                    ReleaseDownloader.CleanupHandedOff(cache);
                    Assert(File.Exists(path) && !child.HasExited, "Cleanup skips a running executable after its verified handle is released.");
                }
                finally
                {
                    stop.Set();
                    if (child != null)
                    {
                        using (child) Assert(child.WaitForExit(15000) && child.ExitCode == 0, "The test executable exits normally.");
                    }
                }
            }
            ReleaseDownloader.CleanupHandedOff(cache);
            Assert(!File.Exists(path), "Cleanup removes an installer once the executable exits.");
        }

        private static void VerifyCachePermissions(string privateCache)
        {
            string parent = Path.GetDirectoryName(privateCache);
            string readable = Path.Combine(parent, "readable cache");
            string cache = Path.Combine(parent, "writable cache");
            var outsider = new SecurityIdentifier("S-1-5-21-111111111-222222222-333333333-1001");
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var permissions = Directory.GetAccessControl(privateCache, AccessControlSections.Access);
            permissions.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
            permissions.AddAccessRule(new FileSystemAccessRule(outsider, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            Directory.CreateDirectory(readable, permissions);
            using (ReleaseCache.Open(readable, false)) { }

            permissions.AddAccessRule(new FileSystemAccessRule(outsider, FileSystemRights.CreateFiles, AccessControlType.Allow));
            Directory.CreateDirectory(cache, permissions);
            string path = Path.Combine(cache, Guid.NewGuid().ToString("N") + "-" + Installer);
            string marker = path + ".handed-off";
            File.WriteAllText(path, "keep");
            File.WriteAllText(marker, "marker");
            const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
            string original = Directory.GetAccessControl(cache).GetSecurityDescriptorSddlForm(sections);
            Assert(original.Contains(outsider.Value), "The test environment did not persist the fixture's ACL.");
            string asset = WithIntegrity(Asset(Installer, "uploaded", Download), "3", "\"" + Digest + "\"");
            ReleaseArtifact artifact = Check(Release("[" + asset + "]")).Artifact;
            Expect<IOException>(() => ReleaseDownloader.Download(artifact, null, CancellationToken.None, cache, request =>
            {
                throw new InvalidOperationException("A writable cache must be rejected before the first request.");
            }));
            Expect<IOException>(() => ReleaseDownloader.CleanupHandedOff(cache));
            Assert(Directory.GetAccessControl(cache).GetSecurityDescriptorSddlForm(sections) == original &&
                Directory.GetFileSystemEntries(cache).Length == 2 && File.ReadAllText(path) == "keep" && File.ReadAllText(marker) == "marker",
                "Reject unsafe cache permissions without changing the ACL or touching the marked installer.");
        }

        private static void VerifyCacheDescriptors()
        {
            var user = new SecurityIdentifier("S-1-5-21-111111111-222222222-333333333-1002");
            string acl = "D:P(A;OICI;FA;;;" + user + ")(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
            foreach (string owner in new[] { user.Value, "SY", "BA" })
                Assert(ReleaseCache.HasSafePermissions(new RawSecurityDescriptor("O:" + owner + acl), user),
                    "Allow the current user, SYSTEM and built-in administrators as owners and writers.");
            Assert(!ReleaseCache.HasSafePermissions(new RawSecurityDescriptor("O:BU" + acl), user),
                "Reject an untrusted owner even with an otherwise private ACL.");
            Assert(!ReleaseCache.HasSafePermissions(new RawSecurityDescriptor("O:SY"), user),
                "Reject a missing discretionary ACL.");
            foreach (string rights in new[] { "GW", "GA", "WD", "WO", "SD", "0x40", "0x100" })
                Assert(!ReleaseCache.HasSafePermissions(new RawSecurityDescriptor("O:SY" + acl + "(A;OIIO;" + rights + ";;;WD)"), user),
                    "Reject unsafe grants even when inherited only by files: " + rights);
        }

        private static void VerifyLinkedCache(string junction)
        {
            string asset = WithIntegrity(Asset(Installer, "uploaded", Download), "3", "\"" + Digest + "\"");
            ReleaseArtifact artifact = Check(Release("[" + asset + "]")).Artifact;
            Expect<IOException>(() => ReleaseDownloader.Download(artifact, null, CancellationToken.None, junction, request =>
            {
                throw new InvalidOperationException("Never begin a download through a linked cache.");
            }));
            Expect<IOException>(() => ReleaseDownloader.CleanupHandedOff(junction));
        }

        private static void Expect<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { assertions++; return; }
            throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
        }

        private static string WithIntegrity(string asset, string size, string digest)
        {
            return asset.Substring(0, asset.Length - 1) + ",\"size\":" + size + ",\"digest\":" + digest + "}";
        }

        private static void VerifyVersions()
        {
            Assert(ReleaseCheck.CurrentVersion == "0.4.9", "Assembly revision does not appear in the displayed version.");
            ReleaseCheckResult newer = Check(ValidRelease());
            Assert(newer.Status == ReleaseCheckStatus.UpdateAvailable, "Compare numeric version components.");
            Assert(newer.CurrentVersion == "0.4.9" && newer.LatestVersion == "0.4.10", "Return both three-component versions.");
            Assert(newer.DownloadUrl == Download && newer.ErrorMessage == null, "Only expose the verified installer URL on update.");

            foreach (Version version in new[] { new Version(0, 4, 10, 1), new Version(0, 5, 0, 0), new Version(1, 0, 0) })
            {
                ReleaseCheckResult current = Check(ValidRelease(), version);
                Assert(current.Status == ReleaseCheckStatus.UpToDate && current.DownloadUrl == null && current.ErrorMessage == null,
                    "Same or older release does not allow download.");
                Assert(current.CurrentVersion == version.ToString(3) && current.LatestVersion == "0.4.10", "Keep versions when already up to date.");
            }
            foreach (Version version in new[] { null, new Version(0, 4) })
            {
                ReleaseCheckResult unknown = ReleaseCheck.Evaluate(version, 200, Encode(ValidRelease()));
                Assert(unknown.Status == ReleaseCheckStatus.Error && unknown.CurrentVersion == null && unknown.DownloadUrl == null,
                    "A missing local version cannot produce a download recommendation.");
            }
        }

        private static void VerifyReleaseMetadata()
        {
            string valid = ValidRelease();
            foreach (string tag in new[] { "0.4.10", "V0.4.10", "v0.4.10-rc.1", "v0.4.10+build", "v0.4", "v0.4.10.0", "v0.04.10",
                "v0.4.2147483648", " v0.4.10", "v0.4.10\\n", "v０.4.10", "v0.+4.10" })
                AssertError(Check(valid.Replace("\"tag_name\":\"v0.4.10\"", "\"tag_name\":\"" + tag + "\"")), null, "Invalid stable tag: " + tag);

            foreach (string invalid in new[] { "", "[]", "null", "true", "{", "{}", valid + " {}", valid + " true", valid + " garbage",
                valid.Replace("\"draft\":false", "\"draft\":true"), valid.Replace("\"draft\":false", "\"draft\":\"false\""),
                valid.Replace("\"draft\":false", "\"draft\":null"), valid.Replace("\"draft\":false,", ""),
                valid.Replace("\"prerelease\":false", "\"prerelease\":true"), valid.Replace("\"prerelease\":false", "\"prerelease\":0"),
                valid.Replace("\"prerelease\":false,", ""), valid.Replace("\"draft\":false", "\"draft\":true,\"draft\":false"),
                valid.Replace("\"draft\":false", "'draft':false"), valid.Replace("\"draft\":false", "draft:false"),
                valid.Substring(0, valid.Length - 1) + ",}", valid.Replace("false,", "false /* invalid */,"),
                valid.Replace("\"tag_name\":\"v0.4.10\"", "\"tag_name\":7"),
                valid.Replace("\"tag_name\":\"v0.4.10\"", "\"tag_name\":\"v0.4.11\",\"tag_name\":\"v0.4.10\"") })
                AssertError(Check(invalid), null, "Malformed or unverified release report: " + invalid);

            ReleaseCheckResult metadata = Check(valid.Insert(1, "\"body\":\"中文发布说明\\r\\n第二行\",\"extra\":{\"values\":[true,12.8,null,\"値\"]},"));
            Assert(metadata.Status == ReleaseCheckStatus.UpdateAvailable, "Allow unknown valid GitHub metadata and UTF-8 text.");
        }

        private static void VerifyAssets()
        {
            string asset = Asset(Installer, "uploaded", Download);
            AssertError(Check(Release("[]")), "0.4.10", "Missing installer.");
            AssertError(Check(Release("{}")), "0.4.10", "The assets field must be an array.");
            AssertError(Check(Release("null")), "0.4.10", "Assets cannot be null.");
            AssertError(Check(ValidRelease().Replace(",\"assets\":[" + asset + "]", "")), "0.4.10", "Require assets field.");
            AssertError(Check(Release("[null," + asset + "]")), "0.4.10", "An asset must be an object.");
            AssertError(Check(Release("[{}," + asset + "]")), "0.4.10", "An asset must have a string name.");
            AssertError(Check(Release("[" + asset + "," + asset + "]")), "0.4.10", "Reject ambiguous installer entries.");
            AssertError(Check(Release("[" + asset + "," + Asset(Installer, "new", "http://example.invalid/") + "]")),
                "0.4.10", "Reject a duplicate even when only one matching entry was uploaded.");
            AssertError(Check(Release("[" + Asset(Installer, "new", Download) + "]")), "0.4.10", "Require uploaded state.");
            AssertError(Check(Release("[" + Asset(Installer, "Uploaded", Download) + "]")), "0.4.10", "Match upload state exactly.");
            AssertError(Check(Release("[" + Asset("CodexSwitch-Setup-0.4.10-arm64.exe", "uploaded", Download) + "]")), "0.4.10", "Require x64 installer.");
            AssertError(Check(Release("[" + Asset(Installer.ToLowerInvariant(), "uploaded", Download) + "]")), "0.4.10", "Require exact installer filename.");
            AssertError(Check(Release("[" + asset.Replace("\"state\":\"uploaded\"", "\"state\":\"new\",\"state\":\"uploaded\"") + "]")),
                "0.4.10", "Reject ambiguous uploaded state.");
            AssertError(Check(Release("[" + asset.Replace("\"browser_download_url\":\"" + Download + "\"", "\"browser_download_url\":null") + "]")),
                "0.4.10", "Require a string download URL.");

            foreach (string source in new[] { Download.Replace("https://", "http://"), Download.Replace("github.com", "github.com.example.invalid"),
                Download.Replace("github.com", "example.invalid@github.com"), Download.Replace("github.com", "github.com:443"),
                Download.Replace("github.com", "GITHUB.COM"), Download.Replace("Veiluna", "OtherOwner"), Download.Replace("codex-switch", "other-repo"),
                Download.Replace("v0.4.10", "v0.4.9"), Download.Replace("Setup", "%53etup"), Download.Replace("/download/", "/download/./"),
                Download.Replace("https:", ""), Download + "?download=1", Download + "#fragment", Download + " " })
                AssertError(Check(Release("[" + Asset(Installer, "uploaded", source) + "]")), "0.4.10", "Reject noncanonical URL: " + source);

            string otherAsset = Asset("checksums.txt", "uploaded", "https://example.invalid/checksums.txt");
            Assert(Check(Release("[" + otherAsset + "," + asset + "]")).DownloadUrl == Download, "Ignore unrelated attachments.");
            Assert(ReleaseCheck.Evaluate(new Version(0, 4, 10), 200, Encode(Release("[]"))).Status == ReleaseCheckStatus.Error,
                "Invalid release packaging is still an error when its version matches.");
        }

        private static void VerifyEscapedKeys()
        {
            string valid = ValidRelease();
            foreach (string field in new[] { "draft", "prerelease", "tag_name", "assets", "name", "state", "browser_download_url" })
            {
                string key = "\"" + field + "\"";
                string escaped = "\"\\u" + ((int)field[0]).ToString("x4") + field.Substring(1) + "\"";
                Assert(Check(valid.Replace(key + ":", escaped + ":")).DownloadUrl == Download, "Accept escaped key " + field);
                string latest = field == "assets" || field == "name" || field == "state" || field == "browser_download_url" ? "0.4.10" : null;
                AssertError(Check(valid.Replace(key + ":", escaped + ":null," + key + ":")), latest, "Reject duplicate key " + field);
                AssertError(Check(valid.Replace(key + ":", key + ":null," + escaped + ":")), latest, "Reject reversed duplicate key " + field);
            }
        }

        private static void VerifyTransport()
        {
            Assert(AppDomain.CurrentDomain.SetupInformation.TargetFrameworkName == ".NETFramework,Version=v4.8",
                "Declare the desktop framework target so HTTPS uses the operating system TLS defaults.");
            byte[] payload = Encode(ValidRelease());
            foreach (int status in new[] { 204, 301, 302, 403, 404, 429, 500, 503 })
                AssertError(ReleaseCheck.Evaluate(Installed, status, payload), null, "Do not accept an HTTP error or redirect: " + status);
            Assert(ReleaseCheck.Evaluate(Installed, 429, null).ErrorMessage.Contains("限"), "Identify a rate limit.");
            AssertError(ReleaseCheck.Evaluate(Installed, 200, new byte[] { 0xff, 0xff }), null, "Reject an invalid UTF-8 response.");

            int cap = ReleaseCheck.MaximumResponseBytes;
            Assert(cap > payload.Length && cap <= 1024 * 1024, "Bound metadata payload size.");
            using (var stream = new MemoryStream(new byte[cap]))
                Assert(ReleaseCheck.ReadResponseBody(stream, -1).Length == cap, "Accept content at the size limit sent without content length.");
            using (var stream = new MemoryStream(new byte[cap + 1]))
                Assert(ReleaseCheck.ReadResponseBody(stream, -1) == null, "Reject oversized streamed content.");
            using (var stream = new MemoryStream(payload))
            {
                Assert(ReleaseCheck.ReadResponseBody(stream, cap + 1) == null && stream.Position == 0, "Reject oversized declared length before reading.");
                Assert(ReleaseCheck.ReadResponseBody(stream, payload.Length + 1) == null, "Reject a truncated declared response.");
            }
            AssertError(ReleaseCheck.Evaluate(Installed, 200, new byte[cap + 1]), null, "Reject oversized metadata before parsing.");

            HttpWebRequest request = ReleaseCheck.CreateRequest();
            Assert(request.Address.AbsoluteUri == "https://api.github.com/repos/Veiluna/codex-switch/releases/latest" && request.Method == "GET",
                "Only request the public latest release endpoint.");
            Assert(!request.AllowAutoRedirect && request.Timeout > 0 && request.ReadWriteTimeout > 0, "Disable redirects and set finite timeouts.");
            Assert(!request.UseDefaultCredentials && request.Credentials == null && request.Headers["Authorization"] == null && request.CookieContainer == null,
                "Keep the request anonymous.");
            Assert(!String.IsNullOrWhiteSpace(request.UserAgent) && request.Accept == "application/vnd.github+json", "Identify the client and request release JSON.");
        }

        private static string AttachmentRow()
        {
            return "<li><a href=\"" + new Uri(Download).AbsolutePath + "\"><span>" + Installer +
                "</span></a><span>" + Digest + "</span><clipboard-copy aria-label=\"Copy to clipboard digest for " +
                Installer + "\" value=\"" + Digest + "\"></clipboard-copy>" +
                "<div data-clipboard-copy-feedback></div><span>833 KB</span></li>";
        }

        private static ReleaseCheckResult ProbeMetadata(ReleaseHttpResponse listing, ReleaseHttpResponse storage)
        {
            int requests = 0;
            return ReleaseCheck.Check(Installed, request =>
            {
                switch (++requests)
                {
                    case 1: return new ReleaseHttpResponse(403, null, null, "0");
                    case 2: return new ReleaseHttpResponse(302, "https://github.com/Veiluna/codex-switch/releases/tag/v0.4.10", null);
                    case 3: return new ReleaseHttpResponse(302, Storage, null);
                    case 4: return listing;
                    case 5:
                        Assert(storage != null, "Invalid public metadata must stop before contacting storage.");
                        return storage;
                    default: throw new InvalidOperationException("Do not follow unexpected metadata redirects.");
                }
            });
        }

        private static void VerifyFallbackIntegrity()
        {
            string row = AttachmentRow();
            string other = row.Replace(Installer, "Other.exe");
            var valid = new ReleaseHttpResponse(200, null, Encode("<ul>" + other + row + "</ul>"));
            var exact = new ReleaseHttpResponse(200, null, null, null, 852480);
            Assert(ProbeMetadata(valid, exact).Artifact.Size == 852480, "Ignore rounded display size and other attachment rows.");
            foreach (string invalid in new[] { "", other, row + row, row.Replace("v0.4.10/", "v0.4.11/"),
                row.Replace("Veiluna", "Other"), row + row.Replace("Veiluna", "Other"),
                row + row.Replace("v0.4.10/", "v0.4.11/"), row.Replace("digest for ", "digest for wrong-"),
                row.Replace(Digest, Digest.Substring(1)), row.Replace("value=\"" + Digest, "value=\"sha256:" + new string('a',64)),
                row.Replace("</li>", "<span>" + Digest + "</span></li>"),
                row.Replace("<clipboard-copy", "</li><li><clipboard-copy"),
                row.Replace("<a ", "<a href=\"/other\" "), row.Replace("</li>", "") })
            {
                var failed = ProbeMetadata(new ReleaseHttpResponse(200, null, Encode("<ul>" + invalid + "</ul>")), null);
                AssertError(failed, "0.4.10", "Reject incomplete, ambiguous or unrelated public metadata.");
                Assert(failed.Artifact == null && failed.ErrorMessage.Contains("限流"), "Explain the limit without offering an installer.");
            }
            foreach (var invalid in new[] { new ReleaseHttpResponse(200, null, new byte[]{0xff}),
                new ReleaseHttpResponse(200, null, Encode("<!DOCTYPE ul><ul>" + row + "</ul>")),
                new ReleaseHttpResponse(200, null, new byte[ReleaseCheck.MaximumResponseBytes+1]),
                new ReleaseHttpResponse(302, Storage, valid.Body), new ReleaseHttpResponse(503, null, valid.Body) })
                AssertError(ProbeMetadata(invalid, null), "0.4.10", "Invalid attachment response.");
            foreach (var invalid in new[] { new ReleaseHttpResponse(200, null, null),
                new ReleaseHttpResponse(200, null, null, null, 0),
                new ReleaseHttpResponse(200, null, null, null, ReleaseCheck.MaximumInstallerBytes+1),
                new ReleaseHttpResponse(302, Storage, null, null, 3), new ReleaseHttpResponse(206, null, null, null, 3) })
                AssertError(ProbeMetadata(valid, invalid), "0.4.10", "Only a bounded full response length may be trusted.");
        }

        private static void VerifyRateLimitFallback()
        {
            const string latestPage = "https://github.com/Veiluna/codex-switch/releases/latest";
            const string latestTag = "https://github.com/Veiluna/codex-switch/releases/tag/v0.4.10";
            const string storage = "https://release-assets.githubusercontent.com/github-production-release-asset/example?signature=fictional";

            foreach (var limit in new[] {
                new ReleaseHttpResponse(429, null, null),
                new ReleaseHttpResponse(403, null, null, "0"),
                new ReleaseHttpResponse(403, null, Encode("{\"message\":\"You have exceeded a secondary rate limit. Please wait a few minutes before you try again.\"}")),
                new ReleaseHttpResponse(403, null, Encode("{\"message\":\"API rate limit exceeded for 192.0.2.1.\"}"))
            })
            {
                int requests = 0;
                ReleaseCheckResult fallback = ReleaseCheck.Check(Installed, request =>
                {
                    requests++;
                    Assert(!request.AllowAutoRedirect && request.Credentials == null && !request.UseDefaultCredentials, "Fallback requests also use anonymous HTTP without redirects.");
                    if (requests == 1) return limit;
                    Assert(request.CookieContainer == null && request.Headers["Authorization"] == null,
                        "Never attach user credentials to a fallback request.");
                    if (requests == 4)
                    {
                        Assert(request.Method == "GET" && request.Accept == "text/html" &&
                            request.Address.AbsoluteUri == "https://github.com/Veiluna/codex-switch/releases/expanded_assets/v0.4.10",
                            "Request the public attachment list for exactly this tag.");
                        return new ReleaseHttpResponse(200, null, Encode("<div><ul>" + AttachmentRow() + "</ul></div>"));
                    }
                    Assert(request.Method == "HEAD", "Only inspect headers for redirects and installer length.");
                    if (requests == 5)
                    {
                        Assert(request.Address.AbsoluteUri == storage, "Read the exact size only from official storage.");
                        return new ReleaseHttpResponse(200, null, null, null, 3);
                    }
                    if (requests == 2)
                    {
                        Assert(request.Address.AbsoluteUri == latestPage, "Resolve the latest release from the fixed repository.");
                        return new ReleaseHttpResponse(302, latestTag, null);
                    }
                    Assert(request.Address.AbsoluteUri == Download, "Probe only the canonical installer URL.");
                    return new ReleaseHttpResponse(302, storage, null);
                });
                Assert(requests == 5 && fallback.Status == ReleaseCheckStatus.UpdateAvailable && fallback.DownloadUrl == Download &&
                    ReleaseCheck.IsOfficialArtifact(fallback.Artifact) && fallback.Artifact.Size == 3 && fallback.Artifact.Digest == Digest,
                    "Rate-limited users must receive a verifiable installer, not just a version.");
            }

            foreach (string invalid in new[] { null, "/Veiluna/codex-switch/releases/tag/v0.4.10", latestTag + "?argument=1", latestTag + "-rc.1",
                latestTag.Replace("https://", "http://"), latestTag.Replace("github.com", "github.example.invalid"), latestTag.Replace("Veiluna", "OtherOwner") })
            {
                int requests = 0;
                AssertError(ReleaseCheck.Check(Installed, request => ++requests == 1
                    ? new ReleaseHttpResponse(429, null, null) : new ReleaseHttpResponse(302, invalid, null)), null, "Reject an unofficial release page redirect.");
                Assert(requests == 2, "Do not probe an installer without a verified release tag.");
            }

            foreach (string invalid in new[] { null, storage.Replace("https://", "http://"), storage.Replace("release-assets.githubusercontent.com", "github.example.invalid"),
                storage.Replace("release-assets.githubusercontent.com", "release-assets.githubusercontent.com.example.invalid"),
                storage.Replace("release-assets.githubusercontent.com", "user@release-assets.githubusercontent.com"),
                storage.Replace("release-assets.githubusercontent.com", "release-assets.githubusercontent.com:443"), storage + "#fragment" })
            {
                int requests = 0;
                AssertError(ReleaseCheck.Check(Installed, request =>
                {
                    requests++;
                    if (requests == 1) return new ReleaseHttpResponse(429, null, null);
                    if (requests == 2) return new ReleaseHttpResponse(302, latestTag, null);
                    return new ReleaseHttpResponse(302, invalid, null);
                }), "0.4.10", "Reject an unofficial installer redirect.");
                Assert(requests == 3, "Never follow a release asset redirect.");
            }

            foreach (int status in new[] { 200, 301, 307, 404, 500 })
            {
                int requests = 0;
                AssertError(ReleaseCheck.Check(Installed, request =>
                {
                    requests++;
                    if (requests == 1) return new ReleaseHttpResponse(429, null, null);
                    if (requests == 2) return new ReleaseHttpResponse(302, latestTag, null);
                    return new ReleaseHttpResponse(status, storage, null);
                }), "0.4.10", "Require HTTP 302 from the installer probe.");
            }

            foreach (Version installed in new[] { new Version(0, 4, 10), new Version(0, 4, 11) })
            {
                Assert(Check(Release("[]"), installed).Status == ReleaseCheckStatus.Error, "Require installer metadata at same or older version.");
                foreach (var probe in new[] { new ReleaseHttpResponse(302, storage, null), new ReleaseHttpResponse(404, null, null),
                    new ReleaseHttpResponse(302, "https://example.invalid/asset", null) })
                {
                    int requests = 0;
                    ReleaseCheckResult current = ReleaseCheck.Check(installed, request =>
                    {
                        if (++requests == 1) return new ReleaseHttpResponse(429, null, null);
                        if (requests == 2) return new ReleaseHttpResponse(302, latestTag, null);
                        Assert(request.Address.AbsoluteUri == Download && request.Method == "HEAD", "Probe the official installer at every version.");
                        return probe;
                    });
                    ReleaseCheckStatus expected = probe.Location == storage ? ReleaseCheckStatus.UpToDate : ReleaseCheckStatus.Error;
                    Assert(requests == 3 && current.Status == expected && current.DownloadUrl == null && current.LatestVersion == "0.4.10",
                        "Only verified installers qualify as up to date.");
                }
            }

            foreach (string body in new[] { "", "{}", "{malformed", "{\"message\":\"Resource not accessible by integration\"}",
                "{\"other\":\"API rate limit exceeded\"}", "{\"message\":\"No secondary rate limit was exceeded.\"}" })
            {
                int requests = 0;
                ReleaseCheckResult denied = ReleaseCheck.Check(Installed, request =>
                {
                    requests++;
                    return new ReleaseHttpResponse(403, null, Encode(body), "12");
                });
                AssertError(denied, null, "An ordinary 403 is an error.");
                Assert(requests == 1 && !denied.ErrorMessage.Contains("限制"), "An ordinary 403 does not use the fallback or report rate limiting.");
            }

            foreach (int status in new[] { 200, 302, 404, 500 })
            {
                int requests = 0;
                AssertError(ReleaseCheck.Check(Installed, request =>
                {
                    requests++;
                    return new ReleaseHttpResponse(status, latestTag, Encode("{malformed}"));
                }), null, "Do not fall back after a non-rate-limit response.");
                Assert(requests == 1, "Use one request after a non-rate-limit response.");
            }

            int attempts = 0;
            Func<HttpWebRequest, ReleaseHttpResponse> network = request =>
            {
                if (++attempts == 1) throw new WebException("fictional details that must not surface", WebExceptionStatus.Timeout);
                return new ReleaseHttpResponse(200, null, Encode(ValidRelease()));
            };
            ReleaseCheckResult timeout = ReleaseCheck.Check(Installed, network);
            AssertError(timeout, null, "Network failures remain retryable.");
            Assert(!timeout.ErrorMessage.Contains("fictional"), "Do not include raw network exception details in a result.");
            Assert(ReleaseCheck.Check(Installed, network).Status == ReleaseCheckStatus.UpdateAvailable, "A fresh manual check can succeed after timeout.");
        }

        private static int SmokeTest(string cache, bool simulateLimit)
        {
            var transport = ReleaseCheck.CreateTransport();
            int requests = 0;
            ReleaseCheckResult result = ReleaseCheck.Check(new Version(0, 4, 4), request =>
                ++requests == 1 && simulateLimit ? new ReleaseHttpResponse(403, null, null, "0") : transport(request));
            Console.WriteLine("First API response: {0}; live metadata requests: {1}.",
                simulateLimit ? "simulated rate limit" : "live", requests - (simulateLimit ? 1 : 0));
            if (simulateLimit) Assert(requests == 5, "Expected all public fallback requests.");
            if (result.Status == ReleaseCheckStatus.Error)
            {
                Console.Error.WriteLine(result.ErrorMessage);
                return 1;
            }
            string expected = "https://github.com/Veiluna/codex-switch/releases/download/v" + result.LatestVersion +
                "/CodexSwitch-Setup-" + result.LatestVersion + "-x64.exe";
            Assert(result.CurrentVersion == "0.4.4" && result.Status == ReleaseCheckStatus.UpdateAvailable && result.DownloadUrl == expected,
                "Expected a verified update from the simulated installation of 0.4.4.");
            Assert(result.Artifact != null, "GitHub must return installer size and SHA-256 metadata for the live download.");
            string path;
            using (VerifiedInstaller verified = ReleaseDownloader.Download(result.Artifact, null, CancellationToken.None, cache, null))
            {
                path = verified.Path;
                Assert(new FileInfo(path).Length == result.Artifact.Size, "Verify the live installer size.");
            }
            Assert(!File.Exists(path), "Clean up the live installer without executing it.");
            Console.WriteLine("GitHub update verified and removed (simulated {0}, latest {1}, {2} bytes).", result.CurrentVersion, result.LatestVersion, result.Artifact.Size);
            return 0;
        }

        private static ReleaseCheckResult Check(string json, Version installed = null)
        {
            return ReleaseCheck.Evaluate(installed ?? Installed, 200, Encode(json));
        }

        private static byte[] Encode(string text)
        {
            return Encoding.UTF8.GetBytes(text);
        }

        private static string ValidRelease()
        {
            return Release("[" + Asset(Installer, "uploaded", Download) + "]");
        }

        private static string Release(string assets)
        {
            return "{\"tag_name\":\"v0.4.10\",\"draft\":false,\"prerelease\":false,\"assets\":" + assets + "}";
        }

        private static string Asset(string name, string state, string url)
        {
            return "{\"name\":\"" + name + "\",\"state\":\"" + state + "\",\"browser_download_url\":\"" + url + "\"}";
        }

        private static void AssertError(ReleaseCheckResult result, string latest, string failure)
        {
            Assert(result.Status == ReleaseCheckStatus.Error && result.CurrentVersion == "0.4.9" && result.LatestVersion == latest && result.DownloadUrl == null &&
                !String.IsNullOrEmpty(result.ErrorMessage) && result.ErrorMessage.Contains("重试"), failure);
        }

        private static void Assert(bool passed, string failure)
        {
            if (!passed) throw new InvalidOperationException(failure);
            assertions++;
        }
    }
}

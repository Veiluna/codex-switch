using System;
using System.IO;
using System.Net;
using System.Text;

namespace CodexSwitch
{
    internal static class ReleaseCheckTests
    {
        private const string Installer = "CodexSwitch-Setup-0.4.10-x64.exe";
        private const string Download = "https://github.com/Veiluna/codex-switch/releases/download/v0.4.10/" + Installer;
        private static readonly Version Installed = new Version(0, 4, 9, 123);
        private static int assertions;

        internal static int Main(string[] args)
        {
            try
            {
                if (args.Length == 1 && args[0] == "--live") return SmokeTest();
                VerifyVersions();
                VerifyReleaseMetadata();
                VerifyEscapedKeys();
                VerifyAssets();
                VerifyTransport();
                VerifyRateLimitFallback();
                Console.WriteLine("Release check passed ({0} assertions).", assertions);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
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
                    Assert(request.Method == "HEAD", "Make a metadata-only fallback request.");
                    if (requests == 2)
                    {
                        Assert(request.Address.AbsoluteUri == latestPage, "Resolve the latest release from the fixed repository.");
                        return new ReleaseHttpResponse(302, latestTag, null);
                    }
                    Assert(request.Address.AbsoluteUri == Download, "Probe only the canonical installer URL.");
                    return new ReleaseHttpResponse(302, storage, null);
                });
                Assert(requests == 3 && fallback.Status == ReleaseCheckStatus.UpdateAvailable && fallback.DownloadUrl == Download,
                    "Use the canonical installer URL after an official asset redirect.");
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

        private static int SmokeTest()
        {
            ReleaseCheckResult result = ReleaseCheck.Check(new Version(0, 4, 4));
            if (result.Status == ReleaseCheckStatus.Error)
            {
                Console.Error.WriteLine(result.ErrorMessage);
                return 1;
            }
            string expected = "https://github.com/Veiluna/codex-switch/releases/download/v" + result.LatestVersion +
                "/CodexSwitch-Setup-" + result.LatestVersion + "-x64.exe";
            Assert(result.CurrentVersion == "0.4.4" && result.Status == ReleaseCheckStatus.UpdateAvailable && result.DownloadUrl == expected,
                "Expected a verified update from the simulated installation of 0.4.4.");
            Console.WriteLine("GitHub latest release check returned {0} (installed {1}, latest {2}): {3}", result.Status, result.CurrentVersion, result.LatestVersion, result.DownloadUrl);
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

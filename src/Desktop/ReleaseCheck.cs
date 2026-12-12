using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Cache;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Xml;
using System.Xml.Linq;

// The desktop executable is compiled directly with csc, which does not emit this target automatically.
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace CodexSwitch
{
    internal enum ReleaseCheckStatus
    {
        Error,
        UpToDate,
        UpdateAvailable
    }

    internal sealed class ReleaseCheckResult
    {
        internal ReleaseCheckStatus Status { get; private set; }
        internal string CurrentVersion { get; private set; }
        internal string LatestVersion { get; private set; }
        internal string DownloadUrl { get; private set; }
        internal string ErrorMessage { get; private set; }
        internal ReleaseArtifact Artifact { get; private set; }

        internal ReleaseCheckResult(ReleaseCheckStatus status, string currentVersion, string latestVersion, string downloadUrl, string errorMessage)
            : this(status, currentVersion, latestVersion, downloadUrl, errorMessage, null)
        {
        }

        internal ReleaseCheckResult(ReleaseCheckStatus status, string currentVersion, string latestVersion, string downloadUrl,
            string errorMessage, ReleaseArtifact artifact)
        {
            Status = status;
            CurrentVersion = currentVersion;
            LatestVersion = latestVersion;
            DownloadUrl = downloadUrl;
            ErrorMessage = errorMessage;
            Artifact = artifact;
        }
    }

    internal sealed class ReleaseArtifact
    {
        internal readonly Version Version;
        internal readonly string FileName;
        internal readonly string DownloadUrl;
        internal readonly long Size;
        internal readonly string Digest;

        internal ReleaseArtifact(Version version, string fileName, string downloadUrl, long size, string digest)
        {
            Version = version;
            FileName = fileName;
            DownloadUrl = downloadUrl;
            Size = size;
            Digest = digest;
        }
    }

    internal sealed class ReleaseHttpResponse
    {
        internal readonly int StatusCode;
        internal readonly string Location;
        internal readonly byte[] Body;
        internal readonly string RateLimitRemaining;
        internal readonly long ContentLength;

        internal ReleaseHttpResponse(int statusCode, string location, byte[] body, string rateLimitRemaining = null, long contentLength = -1)
        {
            StatusCode = statusCode;
            Location = location;
            Body = body;
            RateLimitRemaining = rateLimitRemaining;
            ContentLength = contentLength;
        }
    }

    internal static class ReleaseCheck
    {
        private const string Repository = "Veiluna/codex-switch";
        private const string ApiUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";
        private const string ReleasesUrl = "https://github.com/" + Repository + "/releases/";
        private const string AssetStorage = "https://release-assets.githubusercontent.com/";
        private const string InvalidRelease = "无法核实 GitHub 上的正式版本，请稍后重试。";
        private const string InvalidInstaller = "无法核实此版本的官方安装器，请稍后重试。";
        private const string RateLimited = "GitHub 暂时限制了更新检查，请稍后重试。";
        private const string UnverifiedFallback = "GitHub 限流，无法核实安装包，请稍后重试。";
        private const string ConnectionFailed = "无法连接到 GitHub 检查更新，请检查网络后重试。";
        private const int RequestTimeoutMilliseconds = 5000;
        private const int CheckTimeoutMilliseconds = 12000;
        internal const int MaximumResponseBytes = 256 * 1024;
        internal const long MaximumInstallerBytes = 128 * 1024 * 1024;

        private static readonly Version AssemblyVersion = typeof(ReleaseCheck).Assembly.GetName().Version;
        private static readonly Regex StableTag = new Regex(@"\Av(?:0|[1-9][0-9]{0,9})\.(?:0|[1-9][0-9]{0,9})\.(?:0|[1-9][0-9]{0,9})\z", RegexOptions.CultureInvariant);
        private static readonly Regex Sha256Digest = new Regex(@"\Asha256:[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static string CurrentVersion { get { return DisplayVersion(AssemblyVersion); } }

        internal static ReleaseCheckResult Check()
        {
            return Check(AssemblyVersion);
        }

        internal static ReleaseCheckResult Check(Version installed)
        {
            return Check(installed, CreateTransport());
        }

        internal static Func<HttpWebRequest, ReleaseHttpResponse> CreateTransport()
        {
            var elapsed = Stopwatch.StartNew();
            return request => Send(request, CheckTimeoutMilliseconds - (int)elapsed.ElapsedMilliseconds);
        }

        internal static ReleaseCheckResult Check(Version installed, Func<HttpWebRequest, ReleaseHttpResponse> send)
        {
            if (DisplayVersion(installed) == null) return UnknownLocalVersion();

            Version latest = null;
            try
            {
                ReleaseHttpResponse response = send(CreateRequest());
                if (!IsRateLimited(response))
                    return Evaluate(installed, response.StatusCode, response.Body);

                response = send(CreateRequest(ReleasesUrl + "latest", "HEAD"));
                string tagPrefix = ReleasesUrl + "tag/";
                if (response.StatusCode != 302 || response.Location == null || !response.Location.StartsWith(tagPrefix, StringComparison.Ordinal))
                    return Failure(installed, null, RateLimited);

                string tag = response.Location.Substring(tagPrefix.Length);
                latest = ParseTag(tag);
                if (latest == null) return Failure(installed, null, RateLimited);

                string download = DownloadAddress(tag, InstallerName(latest));
                response = send(CreateRequest(download, "HEAD"));
                if (!IsOfficialAssetRedirect(response)) return Failure(installed, latest, InvalidInstaller);
                if (IsUpToDate(installed, latest)) return Success(installed, latest, download);

                // The public asset list has GitHub's SHA-256, but rounds the displayed size.
                // Probe only the validated storage host for the exact length. Never retain the signed URL.
                var listing = CreateRequest(ReleasesUrl + "expanded_assets/" + tag, "GET");
                listing.Accept = "text/html";
                string digest = ReadPublicDigest(send(listing), download, InstallerName(latest));
                if (digest == null) return Failure(installed, latest, UnverifiedFallback);
                var headers = send(CreateRequest(response.Location, "HEAD"));
                var artifact = new ReleaseArtifact(latest, InstallerName(latest), download, headers.ContentLength, digest);
                return headers.StatusCode == 200 && IsOfficialArtifact(artifact)
                    ? Success(installed, latest, download, artifact) : Failure(installed, latest, UnverifiedFallback);
            }
            catch (WebException)
            {
                return Failure(installed, latest, ConnectionFailed);
            }
            catch (IOException)
            {
                return Failure(installed, latest, ConnectionFailed);
            }
            catch (ObjectDisposedException)
            {
                return Failure(installed, latest, ConnectionFailed);
            }
        }

        internal static ReleaseCheckResult Evaluate(Version installed, int status, byte[] body)
        {
            if (DisplayVersion(installed) == null) return UnknownLocalVersion();
            if (status == 429) return Failure(installed, null, RateLimited);
            if (status != 200) return Failure(installed, null, "GitHub 未能返回正式版本，请稍后重试。");

            XElement release = ParseObject(body);
            if (release == null || !IsFalse(release, "draft") || !IsFalse(release, "prerelease"))
                return Failure(installed, null, InvalidRelease);

            string tag = StringField(release, "tag_name");
            Version latest = ParseTag(tag);
            if (latest == null) return Failure(installed, null, InvalidRelease);

            string name = InstallerName(latest);
            string download = DownloadAddress(tag, name);
            XElement assets = Field(release, "assets");
            XElement installer = HasType(assets, "array") ? FindOfficialInstaller(assets, name, download) : null;
            if (installer == null)
                return Failure(installed, latest, InvalidInstaller);

            XElement sizeField = Field(installer, "size");
            long size;
            ReleaseArtifact artifact = HasType(sizeField, "number") && Int64.TryParse(sizeField.Value, NumberStyles.None, CultureInfo.InvariantCulture, out size)
                ? new ReleaseArtifact(latest, name, download, size, StringField(installer, "digest")) : null;
            return Success(installed, latest, download, IsOfficialArtifact(artifact) ? artifact : null);
        }

        internal static bool IsOfficialArtifact(ReleaseArtifact artifact)
        {
            if (artifact == null || artifact.Size <= 0 || artifact.Size > MaximumInstallerBytes ||
                artifact.Digest == null || !Sha256Digest.IsMatch(artifact.Digest) || DisplayVersion(artifact.Version) == null)
                return false;
            string name = InstallerName(artifact.Version);
            return artifact.FileName == name && artifact.DownloadUrl == DownloadAddress("v" + DisplayVersion(artifact.Version), name);
        }

        internal static HttpWebRequest CreateRequest()
        {
            return CreateRequest(ApiUrl, "GET");
        }

        internal static HttpWebRequest CreateRequest(string url, string method)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = method;
            request.UserAgent = "CodexSwitch";
            if (method == "GET") request.Accept = "application/vnd.github+json";
            request.AllowAutoRedirect = false;
            request.UseDefaultCredentials = false;
            request.Credentials = null;
            IWebProxy proxy = WebRequest.GetSystemWebProxy();
            if (proxy != null) proxy.Credentials = null;
            request.Proxy = proxy;
            request.CachePolicy = new RequestCachePolicy(RequestCacheLevel.BypassCache);
            request.Timeout = RequestTimeoutMilliseconds;
            request.ReadWriteTimeout = RequestTimeoutMilliseconds;
            return request;
        }

        private static ReleaseHttpResponse Send(HttpWebRequest request, int remainingMilliseconds)
        {
            if (remainingMilliseconds <= 0) throw new WebException("Release check time limit reached.", WebExceptionStatus.Timeout);

            int timeout = Math.Min(RequestTimeoutMilliseconds, remainingMilliseconds);
            request.Timeout = timeout;
            request.ReadWriteTimeout = timeout;
            // The response read timeout applies to each read, so abort the request at the overall deadline too.
            using (var deadline = new Timer(_ => request.Abort(), null, timeout, Timeout.Infinite))
            {
                HttpWebResponse response;
                try
                {
                    response = (HttpWebResponse)request.GetResponse();
                }
                catch (WebException error)
                {
                    response = error.Response as HttpWebResponse;
                    if (response == null) throw;
                }

                using (response)
                {
                    byte[] body = null;
                    string remaining = response.Headers["X-RateLimit-Remaining"];
                    if (request.Method == "GET" && (response.StatusCode == HttpStatusCode.OK ||
                        (response.StatusCode == HttpStatusCode.Forbidden && remaining != "0")))
                    {
                        using (Stream stream = response.GetResponseStream())
                            body = ReadResponseBody(stream, response.ContentLength);
                    }
                    return new ReleaseHttpResponse((int)response.StatusCode, response.Headers[HttpResponseHeader.Location],
                        body, remaining, response.ContentLength);
                }
            }
        }

        internal static byte[] ReadResponseBody(Stream stream, long contentLength)
        {
            if (stream == null || contentLength > MaximumResponseBytes) return null;

            var buffer = new byte[8192];
            using (var body = new MemoryStream())
            {
                while (true)
                {
                    int read = stream.Read(buffer, 0, Math.Min(buffer.Length, MaximumResponseBytes + 1 - (int)body.Length));
                    if (read == 0) break;
                    if (body.Length + read > MaximumResponseBytes) return null;
                    body.Write(buffer, 0, read);
                }
                return contentLength < 0 || body.Length == contentLength ? body.ToArray() : null;
            }
        }

        // Accept only the GitHub-generated attachment fragment, never release notes or arbitrary page links.
        // If GitHub changes its markup, fail closed rather than selecting a digest from another attachment.
        private static string ReadPublicDigest(ReleaseHttpResponse response, string download, string name)
        {
            if (response.StatusCode != 200 || response.Body == null || response.Body.Length > MaximumResponseBytes)
                return null;
            try
            {
                // This boolean HTML attribute has no value in the fragment returned by GitHub.
                string fragment = StrictUtf8.GetString(response.Body)
                    .Replace(" data-clipboard-copy-feedback>", " data-clipboard-copy-feedback=\"\">");
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = MaximumResponseBytes };
                XElement root;
                using (var reader = XmlReader.Create(new StringReader(fragment), settings))
                    root = XElement.Load(reader);
                string path = new Uri(download).AbsolutePath;
                var links = root.Descendants("a").Where(a => (string)a.Attribute("href") == path ||
                    a.Value.Trim() == name).Take(2).ToArray();
                if (links.Length != 1 || (string)links[0].Attribute("href") != path || links[0].Value.Trim() != name)
                    return null;
                var row = links[0].Ancestors("li").FirstOrDefault();
                if (row == null || row.Descendants("a").Count() != 1 || row.Descendants("li").Any()) return null;
                var copies = row.Descendants("clipboard-copy").Take(2).ToArray();
                if (copies.Length != 1 || (string)copies[0].Attribute("aria-label") != "Copy to clipboard digest for " + name)
                    return null;
                string digest = (string)copies[0].Attribute("value");
                if (digest == null || !Sha256Digest.IsMatch(digest)) return null;
                var labels = row.Descendants("span").Where(s => !s.HasElements && s.Value.StartsWith("sha256:", StringComparison.Ordinal))
                    .Take(2).ToArray();
                return labels.Length == 1 && labels[0].Value == digest ? digest : null;
            }
            catch (XmlException) { return null; }
            catch (DecoderFallbackException) { return null; }
        }

        private static bool IsRateLimited(ReleaseHttpResponse response)
        {
            if (response.StatusCode != 403) return response.StatusCode == 429;
            if (response.RateLimitRemaining == "0") return true;

            XElement error = ParseObject(response.Body);
            string message = error == null ? null : StringField(error, "message");
            return message != null && (message.StartsWith("API rate limit exceeded", StringComparison.OrdinalIgnoreCase) ||
                message.StartsWith("You have exceeded a secondary rate limit", StringComparison.OrdinalIgnoreCase));
        }

        private static XElement ParseObject(byte[] body)
        {
            if (body == null || body.Length == 0 || body.Length > MaximumResponseBytes) return null;

            try
            {
                // Check the complete document because the XML reader can stop at the first JSON value.
                // Read the fields with the XML reader so duplicate names remain visible.
                var validator = new JavaScriptSerializer { RecursionLimit = 24, MaxJsonLength = MaximumResponseBytes };
                validator.DeserializeObject(StrictUtf8.GetString(body));
                var quotas = new XmlDictionaryReaderQuotas { MaxDepth = 24, MaxStringContentLength = MaximumResponseBytes };
                using (XmlDictionaryReader reader = JsonReaderWriterFactory.CreateJsonReader(body, 0, body.Length, StrictUtf8, quotas, null))
                {
                    XElement root = XElement.Load(reader);
                    return HasType(root, "object") ? root : null;
                }
            }
            catch (XmlException)
            {
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private static XElement FindOfficialInstaller(XElement assets, string name, string download)
        {
            XElement installer = null;
            foreach (XElement asset in assets.Elements())
            {
                if (!HasType(asset, "object")) return null;
                string assetName = StringField(asset, "name");
                if (String.IsNullOrEmpty(assetName)) return null;
                if (!String.Equals(assetName, name, StringComparison.Ordinal)) continue;
                if (installer != null) return null;
                installer = asset;
            }

            return installer != null && StringField(installer, "state") == "uploaded" &&
                String.Equals(StringField(installer, "browser_download_url"), download, StringComparison.Ordinal) ? installer : null;
        }

        private static XElement Field(XElement element, string name)
        {
            // WCF represents escaped property names as <a:item xmlns:a="item" item="decoded name">.
            XElement[] values = element.Elements().Where(child => child.Name == name ||
                (child.Name == XName.Get("item", "item") && (string)child.Attribute("item") == name)).Take(2).ToArray();
            return values.Length == 1 ? values[0] : null;
        }

        private static string StringField(XElement element, string name)
        {
            XElement value = Field(element, name);
            return HasType(value, "string") ? value.Value : null;
        }

        private static bool IsFalse(XElement element, string name)
        {
            XElement value = Field(element, name);
            return HasType(value, "boolean") && value.Value == "false";
        }

        private static bool HasType(XElement value, string type)
        {
            return value != null && (string)value.Attribute("type") == type;
        }

        private static bool IsOfficialAssetRedirect(ReleaseHttpResponse response)
        {
            return response.StatusCode == 302 && IsOfficialAssetAddress(response.Location);
        }

        internal static bool IsOfficialAssetAddress(string location)
        {
            Uri redirect;
            return location != null && location.StartsWith(AssetStorage, StringComparison.Ordinal) &&
                Uri.TryCreate(location, UriKind.Absolute, out redirect) && redirect.IsWellFormedOriginalString() &&
                redirect.Scheme == Uri.UriSchemeHttps && redirect.IsDefaultPort && redirect.UserInfo.Length == 0 &&
                redirect.Host == "release-assets.githubusercontent.com" && redirect.Fragment.Length == 0;
        }

        private static Version ParseTag(string tag)
        {
            Version version;
            return tag != null && StableTag.IsMatch(tag) && Version.TryParse(tag.Substring(1), out version) ? version : null;
        }

        private static bool IsUpToDate(Version installed, Version latest)
        {
            return new Version(installed.Major, installed.Minor, installed.Build) >= latest;
        }

        private static string DownloadAddress(string tag, string installer)
        {
            return ReleasesUrl + "download/" + tag + "/" + installer;
        }

        private static string InstallerName(Version version)
        {
            return "CodexSwitch-Setup-" + DisplayVersion(version) + "-x64.exe";
        }

        private static string DisplayVersion(Version version)
        {
            return version == null || version.Build < 0 ? null : version.ToString(3);
        }

        private static ReleaseCheckResult Success(Version installed, Version latest, string download, ReleaseArtifact artifact = null)
        {
            bool current = IsUpToDate(installed, latest);
            return new ReleaseCheckResult(current ? ReleaseCheckStatus.UpToDate : ReleaseCheckStatus.UpdateAvailable,
                DisplayVersion(installed), DisplayVersion(latest), current ? null : download, null, current ? null : artifact);
        }

        private static ReleaseCheckResult Failure(Version installed, Version latest, string message)
        {
            return new ReleaseCheckResult(ReleaseCheckStatus.Error, DisplayVersion(installed), DisplayVersion(latest), null, message);
        }

        private static ReleaseCheckResult UnknownLocalVersion()
        {
            return Failure(null, null, "无法识别当前版本，请重新打开程序后重试。");
        }

    }
}

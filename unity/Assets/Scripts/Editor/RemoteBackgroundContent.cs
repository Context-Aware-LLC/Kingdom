using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Kingdom.Presentation;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Kingdom.Editor
{
    /// <summary>Records the exact remote output and prevents a player shipping unpublished URLs.</summary>
    public sealed class RemoteBackgroundContent : IPreprocessBuildWithReport
    {
        [Serializable]
        private sealed class Bundle
        {
            public string file;
            public long bytes;
            public string sha256;
        }

        [Serializable]
        private sealed class Manifest
        {
            public int version = 1;
            public string platform;
            public string baseUrl;
            public string bucket = "kobi-game-assets";
            public string keyPrefix;
            public Bundle[] bundles;
        }

        [Serializable]
        private sealed class Receipt { public string manifestSha256; }

        public int callbackOrder => 100;
        public void OnPreprocessBuild(BuildReport report) => RequirePublished();

        private static string OutputDirectory()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var group = settings.FindGroup(BackgroundVariantPolicy.Group(BackgroundTier.DesktopTablet));
            return Path.GetFullPath(group.GetSchema<BundledAssetGroupSchema>().BuildPath.GetValue(settings));
        }

        public static void WriteManifest(AddressablesPlayerBuildResult result)
        {
            string output = OutputDirectory();
            string groupName = BackgroundVariantPolicy.Group(BackgroundTier.DesktopTablet);
            var bundles = result.AssetBundleBuildResults.Where(b => b.SourceAssetGroup != null
                && b.SourceAssetGroup.Name == groupName).OrderBy(b => b.FilePath, StringComparer.Ordinal).ToArray();
            if (bundles.Length != BackgroundVariantPolicy.Keys.Length)
                throw new BuildFailedException($"Expected {BackgroundVariantPolicy.Keys.Length} remote background bundles, got {bundles.Length}.");
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var schema = settings.FindGroup(groupName).GetSchema<BundledAssetGroupSchema>();
            var manifest = new Manifest
            {
                platform = EditorUserBuildSettings.activeBuildTarget.ToString(),
                baseUrl = schema.LoadPath.GetValue(settings),
                keyPrefix = "backgrounds/v1/" + EditorUserBuildSettings.activeBuildTarget,
                bundles = bundles.Select(b =>
                {
                    string path = Path.GetFullPath(b.FilePath);
                    if (Path.GetDirectoryName(path) != output)
                        throw new BuildFailedException($"Large background leaked outside remote output: {path}");
                    return new Bundle { file = Path.GetFileName(path), bytes = new FileInfo(path).Length, sha256 = Digest(path) };
                }).ToArray(),
            };
            // A prior local build can leave large/legacy bundles in the copy-to-player folder.
            // Remove only obsolete BACKGROUND build outputs, never source assets or other groups.
            var mobile = settings.FindGroup(BackgroundVariantPolicy.Group(BackgroundTier.Mobile)).GetSchema<BundledAssetGroupSchema>();
            string local = Path.GetFullPath(mobile.BuildPath.GetValue(settings));
            var current = result.AssetBundleBuildResults.Select(b => Path.GetFullPath(b.FilePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(local))
                foreach (string stale in Directory.GetFiles(local, "backgrounds*.bundle", SearchOption.AllDirectories))
                    if (!current.Contains(Path.GetFullPath(stale))) File.Delete(stale);

            Directory.CreateDirectory(output);
            string pathToManifest = Path.Combine(output, "background-content.json");
            File.WriteAllText(pathToManifest, JsonUtility.ToJson(manifest, true) + "\n", new UTF8Encoding(false));
            Debug.Log($"[BackgroundContent] {bundles.Length} remote bundles; publish {pathToManifest}");
        }

        public static void RequirePublished()
        {
            string manifestPath = Path.Combine(OutputDirectory(), "background-content.json");
            string receiptPath = manifestPath + ".published.json";
            string remedy = "Run Kingdom/Build/Background Content (active platform), then "
                + $"python tooling/scripts/publish_background_content.py --manifest \"{manifestPath}\" --publish, then rebuild the player.";
            if (!File.Exists(manifestPath) || !File.Exists(receiptPath))
                throw new BuildFailedException("Remote backgrounds have not been published. " + remedy);
            var receipt = JsonUtility.FromJson<Receipt>(File.ReadAllText(receiptPath));
            if (receipt.manifestSha256 != Digest(manifestPath))
                throw new BuildFailedException("Remote backgrounds changed since publication. " + remedy);
            var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(manifestPath));
            if (manifest.platform != EditorUserBuildSettings.activeBuildTarget.ToString()
                || manifest.bundles.Length != BackgroundVariantPolicy.Keys.Length)
                throw new BuildFailedException("Remote background receipt belongs to a different platform or incomplete build. " + remedy);
            foreach (var bundle in manifest.bundles)
            {
                string path = Path.Combine(OutputDirectory(), bundle.file);
                if (!File.Exists(path) || Digest(path) != bundle.sha256)
                    throw new BuildFailedException("Remote background build output changed. " + remedy);
            }
        }

        /// <summary>
        /// publish_background_content.py's job, for a machine that never ran it (Unity Build
        /// Automation): every bundle in this build's manifest must be served with these exact
        /// bytes, and the receipt is written only once they are. Build Automation's Mac does not
        /// reproduce the bundles a Windows machine builds from the same commit (2026-11-28:
        /// characterroster 1f0ceff2 in the cloud, 7c1ed217 locally), so local publishing can never
        /// serve it. With the KOBI_R2_* variables set (on the iOS target only: an R2 token that
        /// can write objects in kobi-game-assets and nothing else), a missing bundle is uploaded.
        /// An existing URL with other bytes is never overwritten — names are content hashes, so
        /// that means a mismatch to investigate, not a stale copy.
        /// </summary>
        public static void PublishMissingAndRecord()
        {
            string manifestPath = Path.Combine(OutputDirectory(), "background-content.json");
            var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(manifestPath));
            var r2 = R2Writer.FromEnvironment(manifest.bucket);
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            // Cloudflare rejects a client with no User-Agent, as the publisher script found.
            http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "KingdomOfBadIdeas-ContentPublisher/1.0 (+https://kingdomofbadideas.com)");
            int uploaded = 0;
            foreach (var bundle in manifest.bundles)
            {
                string url = manifest.baseUrl + "/" + bundle.file;
                string path = Path.Combine(OutputDirectory(), bundle.file);
                if (!Served(http, url, bundle))
                {
                    if (r2 == null)
                        throw new BuildFailedException(
                            $"Remote background not published: {url}. Set KOBI_R2_ACCOUNT_ID, KOBI_R2_ACCESS_KEY_ID "
                            + "and KOBI_R2_SECRET_ACCESS_KEY on this build target, or publish it with "
                            + "publish_background_content.py --publish from a machine that builds these bytes.");
                    r2.Put(http, manifest.keyPrefix + "/" + bundle.file, File.ReadAllBytes(path));
                    uploaded++;
                    bool live = false;
                    for (int attempt = 0; attempt < 6 && !live; attempt++)
                    {
                        if (attempt > 0) System.Threading.Thread.Sleep(5000);
                        live = Served(http, url, bundle);
                    }
                    if (!live) throw new BuildFailedException($"Uploaded background is not publicly available: {url}");
                }
            }
            string receipt = JsonUtility.ToJson(new Receipt { manifestSha256 = Digest(manifestPath) }, true);
            File.WriteAllText(manifestPath + ".published.json", receipt + "\n", new UTF8Encoding(false));
            Debug.Log($"[BackgroundContent] {manifest.bundles.Length} remote bundles verified at {manifest.baseUrl} ({uploaded} uploaded)");
        }

        /// <summary>True when the URL serves exactly this bundle; false on 404; throws on anything else.</summary>
        private static bool Served(System.Net.Http.HttpClient http, string url, Bundle bundle)
        {
            using var response = http.GetAsync(url).GetAwaiter().GetResult();
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
            if (!response.IsSuccessStatusCode)
                throw new BuildFailedException($"Remote background check failed ({(int)response.StatusCode}): {url}");
            byte[] body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (body.LongLength != bundle.bytes || Hex(SHA256.Create().ComputeHash(body)) != bundle.sha256)
                throw new BuildFailedException($"Remote background differs from this build's bundle; refusing to overwrite an immutable URL: {url}");
            return true;
        }

        /// <summary>One S3 PUT to R2, signed with AWS Signature V4 (region "auto").</summary>
        private sealed class R2Writer
        {
            private string _account, _key, _secret, _bucket;

            public static R2Writer FromEnvironment(string bucket)
            {
                string account = Environment.GetEnvironmentVariable("KOBI_R2_ACCOUNT_ID");
                string key = Environment.GetEnvironmentVariable("KOBI_R2_ACCESS_KEY_ID");
                string secret = Environment.GetEnvironmentVariable("KOBI_R2_SECRET_ACCESS_KEY");
                if (string.IsNullOrEmpty(account) || string.IsNullOrEmpty(key) || string.IsNullOrEmpty(secret)) return null;
                return new R2Writer { _account = account, _key = key, _secret = secret, _bucket = bucket };
            }

            public void Put(System.Net.Http.HttpClient http, string objectKey, byte[] body)
            {
                string host = _account + ".r2.cloudflarestorage.com";
                string path = "/" + _bucket + "/" + objectKey; // content-hash names: no characters need escaping
                DateTime now = DateTime.UtcNow;
                string amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'");
                string day = now.ToString("yyyyMMdd");
                string payload = Hex(SHA256.Create().ComputeHash(body));
                string canonical = $"PUT\n{path}\n\nhost:{host}\nx-amz-content-sha256:{payload}\nx-amz-date:{amzDate}\n\n"
                                   + $"host;x-amz-content-sha256;x-amz-date\n{payload}";
                string scope = $"{day}/auto/s3/aws4_request";
                string toSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Hex(SHA256.Create().ComputeHash(Encoding.UTF8.GetBytes(canonical)))}";
                byte[] signing = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + _secret), day), "auto"), "s3"), "aws4_request");
                string signature = Hex(Hmac(signing, toSign));

                using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Put, "https://" + host + path);
                request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
                request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payload);
                request.Headers.TryAddWithoutValidation("Authorization",
                    $"AWS4-HMAC-SHA256 Credential={_key}/{scope}, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature={signature}");
                request.Headers.TryAddWithoutValidation("Cache-Control", "public, max-age=31536000, immutable");
                request.Content = new System.Net.Http.ByteArrayContent(body);
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                using var response = http.SendAsync(request).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                    throw new BuildFailedException(
                        $"R2 upload of {objectKey} failed ({(int)response.StatusCode}): "
                        + response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                Debug.Log($"[BackgroundContent] uploaded {objectKey} ({body.Length:N0} bytes)");
            }

            private static byte[] Hmac(byte[] key, string data)
            {
                using var mac = new HMACSHA256(key);
                return mac.ComputeHash(Encoding.UTF8.GetBytes(data));
            }
        }

        private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        private static string Digest(string path)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
    }
}

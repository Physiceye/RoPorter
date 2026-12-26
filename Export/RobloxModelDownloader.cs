using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Rbx2Source.Export
{
    public sealed class AssetAccessException : Exception
    {
        public AssetAccessException(string message) : base(message) { }
    }

    // RoPorter's API is down for maintenance (it answers HTTP 503). This stops what RoPorter was doing (no step treats it as
    // a missing optional file), and only its message is shown.
    public sealed class ApiMessageException : Exception
    {
        public const string Maintenance = "Server under maintenance. Please check back later.";

        public ApiMessageException(string message) : base(message) { }
    }

    // Requests go to RoPorter's API (api.physiceye.com, or a local copy of it): its own routes, and Roblox CDN files (3D models,
    // textures, thumbnails) through its /v1/cdn route. With the user's own Open Cloud key, they go to Roblox directly instead
    // (so exports keep working while the API is down), each API route to the Roblox endpoint it stands for; a request Roblox
    // refuses the key for still goes through the API.
    public sealed class RobloxModelDownloader
    {
        public const string DefaultApi = "https://api.physiceye.com";

        // The user's own Roblox Open Cloud API key (a setting), or null. Requests go to Roblox directly with it (x-api-key);
        // anything that still goes through the API carries it in the X-Roblox-Cloud-Key header, so the API can use the user's
        // own key and rate limits instead of the shared ones.
        public static string CloudKey
        {
            get => cloudKey;
            set => cloudKey = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        private static string cloudKey;
        public const string CloudKeyHeader = "X-Roblox-Cloud-Key";

        // This build's version (e.g. "2.1.1"), sent with every request in the X-RoPorter-Version header and the User-Agent
        // ("RoPorter/2.1.1"), so the API can tell which version is asking.
        public static readonly string AppVersion = typeof(RobloxModelDownloader).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        public const string VersionHeader = "X-RoPorter-Version";

        private readonly HttpClient client;
        private readonly string apiBase;

        public RobloxModelDownloader(HttpClient client, string apiBase = null)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            this.apiBase = Api(apiBase);
        }

        private static string Api(string apiBase) => NormalizeApiBase(apiBase) ?? DefaultApi;

        // The API's address. HTTPS is required, except for loopback addresses so a locally running copy of the API can be
        // used during development.
        public static string NormalizeApiBase(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;
            if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri uri) ||
                !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new ArgumentException("The API base URL must be an HTTPS address (or http://localhost) without credentials, a query, or a fragment.");
            return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        }

        public static string GetRequestUrl(long id, bool avatar, string apiBase = null)
        {
            if (id <= 0)
                throw new ArgumentOutOfRangeException(nameof(id), "Roblox IDs must be positive.");
            return Api(apiBase) + "/v1/" + (avatar ? "users/avatar-3d?userId=" : "assets-thumbnail-3d?assetId=") +
                id.ToString(CultureInfo.InvariantCulture);
        }

        // 2D thumbnail for the preview: the avatar's headshot or the catalog item's icon (Roblox's thumbnail JSON). With
        // background, the API's headshot is asked for with its background (for the Workshop icon).
        public static string GetThumbnailUrl(long id, bool avatar, string apiBase = null, bool background = false)
        {
            if (id <= 0)
                throw new ArgumentOutOfRangeException(nameof(id), "Roblox IDs must be positive.");
            return Api(apiBase) + (avatar ? "/v1/users/headshot?userId=" : "/v1/catalog/thumbnail?assetId=") +
                id.ToString(CultureInfo.InvariantCulture) + (avatar && background ? "&background=true" : "");
        }

        // Downloads the thumbnail image. Only completed thumbnails hosted on Roblox's CDN are accepted.
        public Task<byte[]> DownloadThumbnailAsync(long id, bool avatar, CancellationToken cancellation, bool background = false) =>
            DownloadThumbnailAsync(new Uri(GetThumbnailUrl(id, avatar, apiBase, background)), cancellation);

        // The avatar's full-body render (the API's /v1/users/avatar route), for the Workshop preview image.
        public Task<byte[]> DownloadAvatarRenderAsync(long userId, CancellationToken cancellation)
        {
            if (userId <= 0)
                throw new ArgumentOutOfRangeException(nameof(userId), "Roblox IDs must be positive.");
            return DownloadThumbnailAsync(new Uri(apiBase + "/v1/users/avatar?userId=" + userId.ToString(CultureInfo.InvariantCulture)), cancellation);
        }

        // The user's profile background from the API's /v1/users/background route: its image, or else its colour. Both are
        // null when the user has not set one.
        // The colour is ARGB.
        public async Task<KeyValuePair<byte[], int?>> DownloadProfileBackgroundAsync(long userId, CancellationToken cancellation)
        {
            if (userId <= 0)
                throw new ArgumentOutOfRangeException(nameof(userId), "Roblox IDs must be positive.");
            JObject result = JObject.Parse(Encoding.UTF8.GetString(await DownloadAsync(new Uri(apiBase + "/v1/users/background?userId=" +
                userId.ToString(CultureInfo.InvariantCulture)), cancellation).ConfigureAwait(false)));
            int? color = null;
            string hex = result.Value<string>("color");
            if (hex != null && Regex.IsMatch(hex, @"\A#[0-9A-Fa-f]{6}\z"))
                color = unchecked((int)0xFF000000) | Convert.ToInt32(hex.Substring(1), 16);
            string reference = result.Value<string>("imageUrl");
            if (string.IsNullOrWhiteSpace(reference))
                return new KeyValuePair<byte[], int?>(null, color);
            // The image is an asset on the API ("/v1/asset?id=..."), or a Roblox CDN file (fetched through the API).
            byte[] bytes = await DownloadAsync(Hosted(reference, "The profile background"), cancellation).ConfigureAwait(false);
            if (!Picture.IsImage(bytes))
                throw new InvalidDataException("The profile background is not an image.");
            return new KeyValuePair<byte[], int?>(bytes, color);
        }

        private async Task<byte[]> DownloadThumbnailAsync(Uri thumbnailUrl, CancellationToken cancellation)
        {
            for (int attempt = 0; ; attempt++)
            {
                byte[] json = await DownloadAsync(thumbnailUrl, cancellation).ConfigureAwait(false);
                JObject result = JObject.Parse(Encoding.UTF8.GetString(json));
                if (result["data"] is JArray batch)
                    result = batch.First as JObject ?? throw new InvalidDataException("Roblox returned no thumbnail.");
                string state = result.Value<string>("state");
                if (state == "Pending" && attempt < 4)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1.5), cancellation).ConfigureAwait(false);
                    continue;
                }
                if (state != "Completed")
                    throw new InvalidDataException("The thumbnail is unavailable (state: " + (state ?? "missing") + ").");
                byte[] bytes = await DownloadAsync(Hosted(result.Value<string>("imageUrl"), "The thumbnail"), cancellation).ConfigureAwait(false);
                if (!Picture.IsImage(bytes))
                    throw new InvalidDataException("Roblox returned a thumbnail that is not an image.");
                return bytes;
            }
        }

        // The ID typed in (the input box takes digits only).
        public Task<long> ResolveIdAsync(string input, bool avatar, CancellationToken cancellation)
        {
            if (long.TryParse(input?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0)
                return Task.FromResult(id);
            throw new ArgumentException(avatar ? "Enter a positive user ID." : "Enter a positive item ID.");
        }

        public static Uri ResolveCdnReference(string reference)
        {
            if (string.IsNullOrWhiteSpace(reference))
                throw new InvalidDataException("Roblox returned a missing model or texture reference.");
            if (Uri.TryCreate(reference, UriKind.Absolute, out Uri uri))
            {
                if (uri.Scheme != Uri.UriSchemeHttps || !uri.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase)
                    || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
                    throw new InvalidDataException("Model files must use HTTPS URLs hosted on rbxcdn.com.");
                return uri;
            }
            // Plain content hashes, lifetime-prefixed hashes (30DAY-...), and labelled render outputs (30DAY-Avatar-...-Obj).
            if (!Regex.IsMatch(reference, @"\A(?:[1-9][0-9]*DAY-)?(?:[A-Za-z]+-)?[0-9a-fA-F]{32,64}(?:-[A-Za-z]+)?\z"))
                throw new InvalidDataException("Unrecognized Roblox CDN hash: " + reference);
            int shard = 31;
            foreach (char character in reference)
                shard ^= character;
            return new Uri("https://t" + shard % 8 + ".rbxcdn.com/" + reference);
        }

        private bool IsApi(Uri uri)
        {
            var api = new Uri(apiBase + "/");
            return uri.Scheme == api.Scheme && uri.Authority == api.Authority;
        }

        private static bool IsRobloxCdn(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            uri.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase);

        // Where a request goes through the API: its own routes as they are, and Roblox CDN files through its /v1/cdn route. Any
        // other host is refused.
        private Uri ToApi(Uri uri)
        {
            if (IsApi(uri))
                return uri;
            if (IsRobloxCdn(uri))
                return new Uri(apiBase + "/v1/cdn?url=" + Uri.EscapeDataString(uri.AbsoluteUri));
            throw new InvalidDataException("RoPorter only downloads through its API or with your cloud key, not from " + uri.Host + ".");
        }

        // With a cloud key: the Roblox endpoint an API route stands for (the API answers with that endpoint's own JSON), or a
        // CDN file as it is. Null for a route with no public Roblox endpoint (the profile background), which stays on the API.
        private Uri ToRoblox(Uri uri) => cloudKey == null ? null : RobloxEquivalent(uri);

        // The Roblox endpoint an API request stands for (null when there is none).
        private Uri RobloxEquivalent(Uri uri)
        {
            if (IsRobloxCdn(uri))
                return uri;
            if (!IsApi(uri))
                return null;
            string path = uri.AbsolutePath.TrimEnd('/');
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            string Id(string name) => long.TryParse(query[name], NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0
                ? id.ToString(CultureInfo.InvariantCulture) : null;
            string url;
            switch (path)
            {
                case "/v1/users/avatar-3d": url = Id("userId") is string user3d ? "https://thumbnails.roblox.com/v1/users/avatar-3d?userId=" + user3d : null; break;
                case "/v1/assets-thumbnail-3d": url = Id("assetId") is string asset3d ? "https://thumbnails.roblox.com/v1/assets-thumbnail-3d?assetId=" + asset3d : null; break;
                case "/v1/users/outfit-3d": url = Id("outfitId") is string outfit ? "https://thumbnails.roblox.com/v1/users/outfit-3d?outfitId=" + outfit : null; break;
                case "/v1/users/headshot": url = Id("userId") is string head ? "https://thumbnails.roblox.com/v1/users/avatar-headshot?userIds=" + head + "&size=420x420&format=Png" : null; break;
                case "/v1/users/avatar": url = Id("userId") is string body ? "https://thumbnails.roblox.com/v1/users/avatar?userIds=" + body + "&size=720x720&format=Png" : null; break;
                case "/v1/catalog/thumbnail": url = Id("assetId") is string icon ? "https://thumbnails.roblox.com/v1/assets?assetIds=" + icon + "&size=420x420&format=Png" : null; break;
                case "/v1/bundle/thumbnail": url = Id("bundleId") is string picture ? "https://thumbnails.roblox.com/v1/bundles/thumbnails?bundleIds=" + picture + "&size=420x420&format=Png" : null; break;
                case "/v1/users": url = Id("userId") is string named ? "https://users.roblox.com/v1/users/" + named : null; break;
                case "/v1/users/avatar-details": url = Id("userId") is string worn ? "https://avatar.roblox.com/v1/users/" + worn + "/avatar" : null; break;
                case "/v1/catalog": url = Id("itemId") is string item ? "https://catalog.roblox.com/v1/catalog/items/" + item + "/details?itemType=Asset" : null; break;
                case "/v1/bundle": url = Id("bundleId") is string bundle ? "https://catalog.roblox.com/v1/bundles/" + bundle + "/details" : null; break;
                case "/v1/outfit": url = Id("outfitId") is string saved ? "https://avatar.roblox.com/v1/outfits/" + saved + "/details" : null; break;
                case "/v1/outfit/thumbnail": url = Id("outfitId") is string look ? "https://thumbnails.roblox.com/v1/users/outfits?userOutfitIds=" + look + "&size=420x420&format=Png" : null; break;
                // Open Cloud asset delivery answers with the asset's temporary CDN location (see GetAssetBytesAsync).
                case "/v1/asset": url = Id("id") is string asset ? "https://apis.roblox.com/asset-delivery-api/v1/assetId/" + asset : null; break;
                default: url = null; break;
            }
            return url != null ? new Uri(url) : null;
        }

        private static bool IsRobloxApi(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
            (uri.Host == "apis.roblox.com" || uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase));

        // A file the API points to: one of its own (absolute, or relative like "/v1/asset?id=...") or a Roblox CDN file.
        private Uri Hosted(string reference, string what)
        {
            if (string.IsNullOrWhiteSpace(reference) || !Uri.TryCreate(new Uri(apiBase + "/"), reference, out Uri uri) || !(IsApi(uri) || IsRobloxCdn(uri)))
                throw new InvalidDataException(what + " is not hosted on the API or Roblox's CDN.");
            return uri;
        }

        // Requests the API; the "Roblox-AssetFormat" header asks its asset route for a particular build of an asset. The API
        // passes on Roblox's rate limit (HTTP 429), so a limited request is tried again a couple of times, after the wait
        // the API asks for (Retry-After) or 2 and then 4 seconds.
        // With a cloud key the request goes to Roblox first; if Roblox refuses the key for it (HTTP 401 or 403: a permission
        // the key lacks, or an asset it may not download), it goes through the API instead.
        private async Task<HttpResponseMessage> GetAsync(Uri uri, string assetFormat, CancellationToken cancellation)
        {
            Uri direct = ToRoblox(uri);
            if (direct != null)
            {
                HttpResponseMessage response = await SendAsync(direct, assetFormat, cancellation).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if ((status != 401 && status != 403) || IsRobloxCdn(uri))
                    return response;
                response.Dispose();
            }
            HttpResponseMessage api = await SendAsync(ToApi(uri), assetFormat, cancellation).ConfigureAwait(false);
            // The API is rate-limited by Roblox (it serves every user): Roblox's public endpoints (users, avatars, catalog and
            // 2D thumbnails, which need no key) are asked directly instead.
            if ((int)api.StatusCode == 429 && direct == null && RobloxEquivalent(uri) is Uri open && IsRobloxApi(open) && !NeedsKey(open))
            {
                HttpResponseMessage fallback = await SendAsync(open, assetFormat, cancellation).ConfigureAwait(false);
                if (fallback.IsSuccessStatusCode)
                {
                    api.Dispose();
                    return fallback;
                }
                fallback.Dispose();
            }
            return api;
        }

        // Asset delivery and the 3D renders need a cloud key; Roblox's other public endpoints do not.
        private static bool NeedsKey(Uri target) => IsRobloxApi(target) && (target.Host == "apis.roblox.com" ||
            target.Host == "thumbnails.roblox.com" && target.AbsolutePath.EndsWith("-3d", StringComparison.Ordinal));

        private async Task<HttpResponseMessage> SendAsync(Uri target, string assetFormat, CancellationToken cancellation)
        {
            for (int attempt = 0; ; attempt++)
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, target))
                {
                    // Roblox's public endpoints (users, avatars, catalog, 2D thumbnails) need no key, and a key without their
                    // permission could be refused; only asset delivery and the 3D renders get it.
                    bool needsKey = NeedsKey(target);
                    // Signed CDN locations do not need the format header; asset routes do.
                    if (assetFormat != null && !IsRobloxCdn(target))
                        request.Headers.TryAddWithoutValidation("Roblox-AssetFormat", assetFormat);
                    // The key goes only to the Roblox endpoints that need it, or to the API (which uses it for this user's requests).
                    if (cloudKey != null && needsKey)
                        request.Headers.TryAddWithoutValidation("x-api-key", cloudKey);
                    else if (cloudKey != null && IsApi(target))
                        request.Headers.TryAddWithoutValidation(CloudKeyHeader, cloudKey);
                    if (IsApi(target))
                        request.Headers.TryAddWithoutValidation(VersionHeader, AppVersion);
                    request.Headers.TryAddWithoutValidation("User-Agent", "RoPorter/" + AppVersion);
                    HttpResponseMessage response;
                    try
                    {
                        response = await client.SendAsync(request, cancellation).ConfigureAwait(false);
                    }
                    catch (Exception error) when ((error is HttpRequestException || error is TaskCanceledException) &&
                        !cancellation.IsCancellationRequested && attempt < RateLimitRetries)
                    {
                        // A dropped connection or a timeout: tried again after a short wait.
                        await Task.Delay(TimeSpan.FromSeconds(1 << attempt), cancellation).ConfigureAwait(false);
                        continue;
                    }
                    int status = (int)response.StatusCode;
                    bool transient = status == 429 || status == 408 || status == 500 || status == 502 || status == 503 || status == 504;
                    TimeSpan? asked = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
                    // A limit that lasts longer than a minute is not waited out.
                    if (!transient || attempt >= RateLimitRetries || asked > TimeSpan.FromMinutes(1))
                        return response;
                    TimeSpan wait = asked.HasValue && asked.Value > TimeSpan.Zero
                        ? TimeSpan.FromSeconds(Math.Min(asked.Value.TotalSeconds, 15)) : TimeSpan.FromSeconds(2 << attempt);
                    response.Dispose();
                    await Task.Delay(wait, cancellation).ConfigureAwait(false);
                }
            }
        }

        private const int RateLimitRetries = 2;

        // A Roblox CDN file is named by its content's hash, so a copy in the content cache is always that file.
        private async Task<byte[]> DownloadAsync(Uri uri, CancellationToken cancellation)
        {
            string cached = IsRobloxCdn(uri) ? uri.AbsolutePath.Trim('/') : null;
            if (cached != null && ContentCache.Get(ContentCache.Cdn, cached) is byte[] hit)
                return hit;
            using (HttpResponseMessage response = await GetAsync(uri, null, cancellation).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                    throw await FailureAsync(response, response.RequestMessage?.RequestUri ?? ToApi(uri)).ConfigureAwait(false);
                byte[] data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                data = await DecodeAsync(data, uri.Host, cancellation).ConfigureAwait(false);
                if (cached != null)
                    ContentCache.Put(ContentCache.Cdn, cached, data);
                return data;
            }
        }

        // The error for a failed API request. HTTP 503 means the API is down for maintenance, shown as just "Server under
        // maintenance. Please check back later." (ApiMessageException). Anything else reads "The API answered HTTP 404 (Not
        // Found) for /v1/cdn: <the API's error message>." (an AssetAccessException for an asset the API may not download).
        private static async Task<Exception> FailureAsync(HttpResponseMessage response, Uri uri, bool assetAccess = false)
        {
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                return new ApiMessageException(ApiMessageException.Maintenance);
            JObject body = null;
            try
            {
                body = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            }
            catch (Exception error) when (error is JsonException || error is InvalidOperationException || error is HttpRequestException)
            {
            }
            string detail = (body?["errors"] as JArray)?.OfType<JObject>().Select(entry => entry["message"]?.ToString())
                .FirstOrDefault(message => !string.IsNullOrWhiteSpace(message)) ?? (body?["message"] ?? body?["error"])?.ToString();
            string message = (IsRobloxApi(uri) || IsRobloxCdn(uri) ? "Roblox" : "The API") + " answered HTTP " + (int)response.StatusCode + (string.IsNullOrEmpty(response.ReasonPhrase) ? "" : " (" + response.ReasonPhrase + ")") +
                " for " + uri.AbsolutePath + (string.IsNullOrWhiteSpace(detail) ? "." : ": " + detail.Trim().TrimEnd('.') + ".");
            return assetAccess ? new AssetAccessException(message) : (Exception)new HttpRequestException(message);
        }

        private static async Task<byte[]> DecodeAsync(byte[] data, string host, CancellationToken cancellation)
        {
            // CDN objects can be gzip files even when Content-Encoding is missing.
            for (int layer = 0; data.Length >= 2 && data[0] == 0x1f && data[1] == 0x8b; layer++)
            {
                if (layer >= 4)
                    throw new InvalidDataException("Roblox returned too many nested gzip layers from " + host + ".");
                try
                {
                    using (var input = new MemoryStream(data))
                    using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                    using (var output = new MemoryStream())
                    {
                        await gzip.CopyToAsync(output, 81920, cancellation).ConfigureAwait(false);
                        data = output.ToArray();
                    }
                }
                catch (InvalidDataException error)
                {
                    throw new InvalidDataException("Roblox returned invalid gzip data from " + host + ".", error);
                }
                cancellation.ThrowIfCancellationRequested();
            }
            if (data.Length == 0)
                throw new InvalidDataException("Roblox returned an empty file.");
            return data;
        }

        // Downloads an asset from the API's /v1/asset route. A redirect may only lead to the API or to a Roblox CDN file, which
        // is fetched through the API too.
        private async Task<byte[]> GetAssetBytesAsync(Uri uri, string assetFormat, CancellationToken cancellation)
        {
            for (int hop = 0; hop < 5; hop++)
            {
                using (HttpResponseMessage response = await GetAsync(uri, assetFormat, cancellation).ConfigureAwait(false))
                {
                    Uri requested = response.RequestMessage?.RequestUri ?? ToApi(uri);
                    int status = (int)response.StatusCode;
                    // Open Cloud asset delivery answers with JSON naming the asset's temporary CDN location.
                    if (response.IsSuccessStatusCode && requested.Host == "apis.roblox.com" &&
                        requested.AbsolutePath.StartsWith("/asset-delivery-api/", StringComparison.Ordinal))
                    {
                        string location = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Value<string>("location");
                        if (location == null || !Uri.TryCreate(location, UriKind.Absolute, out uri) || !IsRobloxCdn(uri))
                            throw new InvalidDataException("Roblox's asset delivery gave no CDN location for the asset.");
                        continue;
                    }
                    if (status >= 300 && status < 400 && response.Headers.Location != null)
                    {
                        uri = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(requested, response.Headers.Location);
                        if (!IsApi(uri) && !IsRobloxCdn(uri))
                            throw new InvalidDataException("An asset download redirected to an untrusted host: " + uri.Host);
                        continue;
                    }
                    if (!response.IsSuccessStatusCode)
                        throw await FailureAsync(response, requested, assetAccess: status == 401 || status == 403).ConfigureAwait(false);
                    byte[] data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    return await DecodeAsync(data, uri.Host, cancellation).ConfigureAwait(false);
                }
            }
            throw new InvalidDataException("An asset download redirected too many times.");
        }

        // Assets are kept in the content cache by ID and format.
        private async Task<byte[]> DownloadAssetFormatAsync(long assetId, string assetFormat, CancellationToken cancellation)
        {
            string key = assetId.ToString(CultureInfo.InvariantCulture) + (assetFormat != null ? "_" + assetFormat : "");
            if (ContentCache.Get(ContentCache.Assets, key) is byte[] hit)
                return hit;
            byte[] data = await GetAssetBytesAsync(new Uri(apiBase + "/v1/asset/?id=" + assetId.ToString(CultureInfo.InvariantCulture)),
                assetFormat, cancellation).ConfigureAwait(false);
            ContentCache.Put(ContentCache.Assets, key, data);
            return data;
        }

        // Without a format, Roblox serves a legacy build of avatar assets. For dynamic heads that build is a
        // SpecialMesh whose mesh has no skeleton or FACS data, so "avatar_meshpart_head" must be requested.
        public async Task<byte[]> DownloadAssetAsync(long assetId, CancellationToken cancellation, string assetFormat = null)
        {
            if (assetFormat != null)
            {
                try
                {
                    return await DownloadAssetFormatAsync(assetId, assetFormat, cancellation).ConfigureAwait(false);
                }
                catch (HttpRequestException)
                {
                    // Assets with no build in this format fail (Roblox answers HTTP 500); use the default build.
                }
            }
            return await DownloadAssetFormatAsync(assetId, null, cancellation).ConfigureAwait(false);
        }

        public const string HeadAssetFormat = "avatar_meshpart_head";

        private const string HeadTextureKey = "__dynamic_head_texture__";

        // Reads each worn accessory's model to learn its attachment and whether it is layered clothing. Accessories
        // whose model cannot be read fall back to the defaults for their asset type.
        private async Task<List<AccessoryInfo>> GetAccessoriesAsync(List<JObject> assets, IProgress<string> progress,
            CancellationToken cancellation)
        {
            var accessories = assets.Where(asset => AccessoryInfo.IsAccessoryType(asset["assetType"]?.Value<int?>("id") ?? 0) ||
                    asset["assetType"]?.Value<int?>("id") == AccessoryInfo.GearType)
                .Select(asset => AccessoryInfo.FromType(asset.Value<long>("id"), asset.Value<string>("name") ?? "accessory",
                    asset["assetType"].Value<int>("id")))
                .ToList();
            if (accessories.Count == 0)
                return accessories;
            progress?.Report("Reading " + accessories.Count + " accessories...");
            using (var limit = new SemaphoreSlim(4))
            {
                await Task.WhenAll(accessories.Select(async accessory =>
                {
                    await limit.WaitAsync(cancellation).ConfigureAwait(false);
                    try
                    {
                        // Gear is a Tool held at the right-hand grip; its model file has nothing to refine.
                        if (accessory.IsGear)
                            return;
                        byte[] data = await DownloadAssetAsync(accessory.Id, cancellation, AccessoryAssetFormat).ConfigureAwait(false);
                        accessory.Apply(RobloxModelFile.ReadAccessory(data));
                        // Layered clothing keeps its mesh's skin weights; every accessory's mesh also tells which rendered
                        // group is that accessory (see AvatarRig.MatchAccessories).
                        if (accessory.MeshId.HasValue)
                        {
                            try
                            {
                                accessory.Mesh = RobloxMesh.Parse(await DownloadAssetAsync(accessory.MeshId.Value, cancellation).ConfigureAwait(false));
                            }
                            catch (Exception error) when (!(error is OperationCanceledException) && !(error is OutOfMemoryException) &&
                                !(error is ApiMessageException))
                            {
                                progress?.Report(accessory.Name + ": its mesh could not be read (" + error.Message + ")" +
                                    (accessory.Layered ? "; it will be auto-weighted." : "; it is matched by position."));
                            }
                        }
                    }
                    catch (Exception error) when (error is HttpRequestException || error is InvalidDataException ||
                        error is NotSupportedException || error is AssetAccessException)
                    {
                        progress?.Report(accessory.Name + ": using defaults for its type (" + error.Message + ").");
                    }
                    finally
                    {
                        limit.Release();
                    }
                })).ConfigureAwait(false);
            }
            return accessories;
        }

        public const string AccessoryAssetFormat = "avatar_meshpart_accessory";

        // The avatar's Mood (asset type 78): an Animation whose keyframe sets FACS control values, the face's idle
        // expression. Returns null when the avatar has no mood or it can't be read.
        private async Task<Dictionary<string, float>> GetMoodAsync(List<JObject> assets, IProgress<string> progress, CancellationToken cancellation)
        {
            JObject asset = assets.FirstOrDefault(a => a["assetType"]?.Value<int?>("id") == 78);
            if (asset == null)
                return null;
            try
            {
                byte[] data = await DownloadAssetAsync(asset.Value<long>("id"), cancellation).ConfigureAwait(false);
                long? animation = MoodAnimation.ReadAnimationId(data);
                if (animation.HasValue)
                    data = await DownloadAssetAsync(animation.Value, cancellation).ConfigureAwait(false);
                Dictionary<string, float> pose = MoodAnimation.ReadFacePose(data);
                if (pose.Count == 0)
                {
                    // Roblox's "Default Mood" is an empty animation: the face simply rests neutral.
                    progress?.Report("Mood " + asset.Value<string>("name") + " sets no expression (the face rests neutral), so there is no mood to apply.");
                    return null;
                }
                return pose;
            }
            catch (Exception error) when (error is HttpRequestException || error is InvalidDataException ||
                error is NotSupportedException || error is AssetAccessException || error is EndOfStreamException)
            {
                progress?.Report("Mood " + asset.Value<string>("name") + " could not be read (" + error.Message + "); no Default expression was added.");
                return null;
            }
        }

        private async Task<FaceShapes> BuildFaceAsync(List<JObject> assets, WavefrontModel model, AvatarRig rig,
            Dictionary<string, byte[]> localTextures, bool faceTracking, bool vrchat, IProgress<string> progress, CancellationToken cancellation)
        {
            string headGroup = rig.HeadGroup;
            if (headGroup == null)
                throw new InvalidDataException("the head could not be identified in the render");
            JObject head = assets.FirstOrDefault(asset => asset["assetType"]?.Value<int?>("id") == 79)
                ?? assets.FirstOrDefault(asset => asset["assetType"]?.Value<int?>("id") == 17);
            if (head == null)
                throw new InvalidDataException("the avatar is not wearing a dynamic head");
            long headId = head.Value<long>("id");
            progress?.Report("Downloading dynamic head " + head.Value<string>("name") + " (" + headId + ")...");
            var references = RobloxModelFile.FindHeadAssets(await DownloadAssetAsync(headId, cancellation, HeadAssetFormat).ConfigureAwait(false));
            if (references.Key == null)
                throw new InvalidDataException("the head asset does not reference a mesh");
            RobloxMesh mesh = RobloxMesh.Parse(await DownloadAssetAsync(references.Key.Value, cancellation).ConfigureAwait(false));
            // Roblox serves its own dynamic heads' facial animation only in the "avatar_meshpart_head" build; without that
            // format it sends an older build of the head with a plain mesh.
            if (mesh.Facs == null)
                throw new InvalidDataException("this head (mesh " + mesh.Version + ") has no FACS facial animation data" +
                    (head["assetType"]?.Value<int?>("id") == 79
                        ? ". The API sent the head's older build: its /v1/asset route must pass the Roblox-AssetFormat header on to Roblox" : ""));
            progress?.Report("Building " + mesh.Facs.ControlNames.Count + " FACS face shapes...");
            Dictionary<string, float> mood = await GetMoodAsync(assets, progress, cancellation).ConfigureAwait(false);
            var shapes = FaceShapeBuilder.EvaluateShapes(mesh, faceTracking, vrchat, mood, cancellation);
            if (mood != null && shapes.Any(shape => shape.Key == FaceShapeBuilder.MoodShapeName))
                progress?.Report("Mood: \"" + FaceShapeBuilder.MoodShapeName + "\" shape key (on by default) from " + mood.Count + " FACS values.");

            byte[] texture = null;
            if (references.Value != null)
            {
                try
                {
                    texture = await DownloadAssetAsync(references.Value.Value, cancellation).ConfigureAwait(false);
                    if (!Picture.IsImage(texture))
                        throw new InvalidDataException("it is not an image");
                }
                catch (Exception error) when (error is AssetAccessException || error is HttpRequestException || error is InvalidDataException)
                {
                    progress?.Report("Head texture unavailable (" + error.Message + ").");
                    texture = null;
                }
            }
            FaceShapes face;
            // A classic head (asset type 17: the square head, the cylinder...) has no dynamic build of its own shape: its
            // "avatar_meshpart_head" build can be Roblox's standard round head, which would replace the head the avatar
            // wears. Such a head, or any head mesh whose shape differs from the render, keeps the rendered head instead.
            bool classic = head["assetType"]?.Value<int?>("id") == 17;
            FaceShapeBuilder.HeadFit fit = texture != null && !classic ? FaceShapeBuilder.Fit(mesh, model, headGroup, cancellation) : null;
            if (fit != null && !fit.SameShape)
            {
                progress?.Report("The head mesh's shape differs from the rendered head (by " + (fit.ShapeDifference * 100).ToString("0.#", CultureInfo.InvariantCulture) +
                    "% of its height); the rendered head is kept.");
                fit = null;
            }
            if (fit != null)
            {
                // Swap in the neutral head mesh: the render may show the head with a mood expression already applied.
                localTextures[HeadTextureKey] = texture;
                face = FaceShapeBuilder.ReplaceHead(mesh, shapes, fit, model, rig, headGroup, "DynamicHeadMtl", HeadTextureKey);
            }
            else
            {
                progress?.Report(classic ? "Classic head: face shapes were matched onto the rendered head, which keeps its shape."
                    : "Face shapes were matched onto the rendered head, which may include a mood expression.");
                var notes = new List<string>();
                face = FaceShapeBuilder.Transfer(mesh, shapes, model, headGroup, notes, cancellation);
                foreach (string note in notes)
                    progress?.Report(note);
            }
            foreach (string layer in rig.HeadLayers.ToList())
                CopyFaceShapes(face, model, headGroup, layer);
            return face;
        }

        // Face makeup layers move with the face: each layer vertex takes the shape deltas of the nearest head vertex.
        private static void CopyFaceShapes(FaceShapes face, WavefrontModel model, string headGroup, string layer)
        {
            if (face == null)
                return;
            List<int> Positions(string group) => model.Triangles.Where(t => t.Group == group).SelectMany(t => t.Corners).Select(c => c.Position).Distinct().ToList();
            List<int> head = Positions(headGroup);
            if (head.Count == 0)
                return;
            foreach (int index in Positions(layer))
            {
                float[] p = model.Positions[index];
                int nearest = head[0];
                double best = double.MaxValue;
                foreach (int candidate in head)
                {
                    float[] q = model.Positions[candidate];
                    double d = (p[0] - q[0]) * (p[0] - q[0]) + (p[1] - q[1]) * (p[1] - q[1]) + (p[2] - q[2]) * (p[2] - q[2]);
                    if (d < best)
                    {
                        best = d;
                        nearest = candidate;
                    }
                }
                foreach (FaceShape shape in face.Shapes)
                    if (shape.Deltas.TryGetValue(nearest, out float[] delta))
                        shape.Deltas[index] = delta;
            }
            face.Layers.Add(layer);
        }

        // Roblox packs PBR as R = metalness, G = roughness, B = emissive mask; glTF wants G = roughness, B = metalness.
        private static void PackMetallicRoughness(string source, string destination)
        {
            using (Picture image = Picture.Load(source))
            {
                int[] pixels = image.GetPixels();
                for (int i = 0; i < pixels.Length; i++)
                {
                    int metalness = (pixels[i] >> 16) & 255, roughness = (pixels[i] >> 8) & 255;
                    pixels[i] = unchecked((int)0xFF000000) | (255 << 16) | (roughness << 8) | metalness;
                }
                image.SetPixels(pixels);
                image.Save(destination, PictureFormat.Png, opaque: true);
            }
        }

        // Roblox's renderer writes a black emissive map for SurfaceAppearances without emission.
        private static bool IsBlack(string path)
        {
            using (Picture image = Picture.Load(path))
                return image.GetPixels().All(p => ((p >> 16) & 255) <= 2 && ((p >> 8) & 255) <= 2 && (p & 255) <= 2);
        }

        // Some render textures (layered clothing, hair) carry about 40% alpha over every texel although Roblox draws them
        // solid; read as transparency, the whole accessory turns see-through. A texture with no solid texels is treated that
        // way. Real translucent or cutout textures (hair cards, glasses) always have solid texels.
        private static bool NeverOpaque(string path)
        {
            using (Picture image = Picture.Load(path))
            {
                if (!image.HasAlphaChannel)
                    return false;
                long opaque = 0, partial = 0;
                foreach (int pixel in image.GetPixels())
                {
                    int alpha = (pixel >> 24) & 255;
                    if (alpha >= 250)
                        opaque++;
                    else if (alpha > 5)
                        partial++;
                }
                return partial > 0 && opaque < 0.01 * (opaque + partial);
            }
        }

        // Keeps the colour and makes every texel solid, except fully clear ones, which stay cut out.
        private static void Solidify(string source, string destination)
        {
            using (Picture image = Picture.Load(source))
            {
                int[] pixels = image.GetPixels();
                for (int i = 0; i < pixels.Length; i++)
                    pixels[i] = (pixels[i] & 0xFFFFFF) | (((pixels[i] >> 24) & 255) > 5 ? unchecked((int)0xFF000000) : 0);
                image.SetPixels(pixels);
                image.Save(destination, PictureFormat.Png);
            }
        }

        private static void CompositeOverColor(string source, string destination, float[] color)
        {
            using (Picture image = Picture.Load(source))
            using (var output = new Picture(image.Width, image.Height))
            {
                output.Clear(unchecked((int)0xFF000000) | ((int)Math.Round(color[0] * 255) << 16) | ((int)Math.Round(color[1] * 255) << 8) | (int)Math.Round(color[2] * 255));
                output.Draw(image, 0, 0, image.Width, image.Height);
                output.Save(destination, PictureFormat.Png);
            }
        }

        // The account's username (not the display name): from the API's /v1/users route.
        public static string GetUserUrl(long userId, string apiBase = null)
        {
            if (userId <= 0)
                throw new ArgumentOutOfRangeException(nameof(userId), "Roblox IDs must be positive.");
            return Api(apiBase) + "/v1/users?userId=" + userId.ToString(CultureInfo.InvariantCulture);
        }

        // The avatar's worn items (Roblox's avatar details JSON, with its "assets" list) from the API's /v1/users/avatar-details
        // route.
        public static string GetAvatarDetailsUrl(long userId, string apiBase = null)
        {
            if (userId <= 0)
                throw new ArgumentOutOfRangeException(nameof(userId), "Roblox IDs must be positive.");
            return Api(apiBase) + "/v1/users/avatar-details?userId=" + userId.ToString(CultureInfo.InvariantCulture);
        }

        // The last item list received for each user, kept on this PC (%LOCALAPPDATA%\RoPorter\avatars\<user ID>.json).
        private static readonly string SavedAvatars = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RoPorter", "avatars");

        // The avatar's worn items. Roblox rate-limits the API's requests for them (HTTP 429), so each list received is kept,
        // and when the API can't answer, the one saved by an earlier export of the same user is used instead. Items worn since
        // then are missing from it; items no longer worn simply match nothing in the render.
        private async Task<List<JObject>> GetAvatarAssetsAsync(long userId, IProgress<string> progress, CancellationToken cancellation)
        {
            string saved = Path.Combine(SavedAvatars, userId.ToString(CultureInfo.InvariantCulture) + ".json");
            string json;
            try
            {
                json = Encoding.UTF8.GetString(await DownloadAsync(new Uri(GetAvatarDetailsUrl(userId, apiBase)), cancellation).ConfigureAwait(false));
                JObject.Parse(json);
                try
                {
                    Directory.CreateDirectory(SavedAvatars);
                    File.WriteAllText(saved, json, new UTF8Encoding(false));
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                }
            }
            catch (Exception error) when (error is HttpRequestException || error is JsonException)
            {
                string fallback = null;
                DateTime when = default;
                try
                {
                    if (File.Exists(saved))
                    {
                        fallback = File.ReadAllText(saved);
                        when = File.GetLastWriteTime(saved);
                    }
                }
                catch (Exception readError) when (readError is IOException || readError is UnauthorizedAccessException)
                {
                }
                if (fallback == null)
                    throw;
                json = fallback;
                progress?.Report("Avatar details unavailable (" + error.Message + "); using the item list saved by an earlier export on " +
                    when.ToString("g", CultureInfo.CurrentCulture) + ".");
            }
            return (JObject.Parse(json)["assets"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
        }

        // "R6" or "R15": the avatar's rig type, from the same details as its worn items (the copy saved by an earlier export if the
        // API can't answer). Null when neither is available.
        public async Task<string> GetAvatarTypeAsync(long userId, CancellationToken cancellation)
        {
            try
            {
                string json = Encoding.UTF8.GetString(await DownloadAsync(new Uri(GetAvatarDetailsUrl(userId, apiBase)), cancellation).ConfigureAwait(false));
                return JObject.Parse(json).Value<string>("playerAvatarType");
            }
            catch (Exception error) when (error is HttpRequestException || error is JsonException || error is InvalidDataException)
            {
                string saved = Path.Combine(SavedAvatars, userId.ToString(CultureInfo.InvariantCulture) + ".json");
                try
                {
                    return File.Exists(saved) ? JObject.Parse(File.ReadAllText(saved)).Value<string>("playerAvatarType") : null;
                }
                catch (Exception readError) when (readError is IOException || readError is UnauthorizedAccessException || readError is JsonException)
                {
                    return null;
                }
            }
        }

        // Roblox usernames are 3-20 letters, digits, and underscores, so they are safe as file and Source model names.
        public async Task<string> GetUsernameAsync(long userId, CancellationToken cancellation)
        {
            JObject user = JObject.Parse(Encoding.UTF8.GetString(await DownloadAsync(new Uri(GetUserUrl(userId, apiBase)), cancellation).ConfigureAwait(false)));
            string name = user.Value<string>("name")?.Trim();
            if (string.IsNullOrEmpty(name))
                throw new InvalidDataException("Roblox returned no username for user " + userId + ".");
            if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_]{3,20}\z"))
                throw new InvalidDataException("Roblox returned an invalid username for user " + userId + ".");
            long? returned = user.Value<long?>("id");
            if (returned != null && returned != userId)
                throw new InvalidDataException("Roblox returned a different user than " + userId + ".");
            return name;
        }

        // A catalog item's name made safe for file and Source model names: runs of anything other than letters, digits, and
        // underscores become one underscore ("Starwisp", "Classic_Fedora").
        private static string SafeName(string displayName, long itemId)
        {
            string name = Regex.Replace(displayName, @"[^A-Za-z0-9_]+", "_").Trim('_');
            if (name.Length > 64)
                name = name.Substring(0, 64).TrimEnd('_');
            if (name.Length == 0)
                throw new InvalidDataException("Roblox returned no usable name for item " + itemId + ".");
            // Windows reserves these as device names, so they cannot be folder or file names.
            if (Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z", RegexOptions.IgnoreCase))
                name += "_" + itemId.ToString(CultureInfo.InvariantCulture);
            return name;
        }

        // The catalog item's details from the API's /v1/catalog route: its name and taxonomy (item type).
        private async Task<JObject> GetCatalogItemAsync(long itemId, CancellationToken cancellation)
        {
            if (itemId <= 0)
                throw new ArgumentOutOfRangeException(nameof(itemId), "Roblox IDs must be positive.");
            JObject item = JObject.Parse(Encoding.UTF8.GetString(await DownloadAsync(new Uri(apiBase +
                "/v1/catalog?itemId=" + itemId.ToString(CultureInfo.InvariantCulture)), cancellation).ConfigureAwait(false)));
            if (item["data"] is JArray batch)
                item = batch.First as JObject ?? throw new InvalidDataException("Roblox returned no details for item " + itemId + ".");
            return item;
        }

        private static string DisplayName(JObject item, long itemId)
        {
            string name = item.Value<string>("name")?.Trim();
            if (string.IsNullOrEmpty(name))
                throw new InvalidDataException("Roblox returned no name for item " + itemId + ".");
            return name;
        }

        // The item type Roblox files it under ("Full Masks", "Head Accessories"): the most specific taxonomy entry.
        private static string ItemType(JObject item) =>
            (item["taxonomy"] as JArray)?.OfType<JObject>().Select(t => t.Value<string>("taxonomyName")?.Trim())
                .LastOrDefault(n => !string.IsNullOrEmpty(n));

        // The catalog item's name as shown on Roblox ("Living Art: User Ads").
        public async Task<string> GetCatalogDisplayNameAsync(long itemId, CancellationToken cancellation) =>
            DisplayName(await GetCatalogItemAsync(itemId, cancellation).ConfigureAwait(false), itemId);

        private Task<string> GetDescriptorUrlAsync(long id, bool avatar, IProgress<string> progress, CancellationToken cancellation) =>
            GetDescriptorUrlAsync(new Uri(GetRequestUrl(id, avatar, apiBase)), progress, cancellation);

        // A Roblox bundle (a body, a costume...): its name, its items in the avatar API's asset format, and the outfit that
        // Roblox renders the whole bundle as. A saved outfit (IsOutfit) exports the same way: it is its own outfit.
        public sealed class BundleInfo
        {
            public long Id;
            public string Name;
            public long OutfitId;
            public bool IsOutfit;
            public List<JObject> Assets = new List<JObject>();
        }

        // Outfit details (Roblox's avatar outfit JSON: name and assets) from the API's /v1/outfit route.
        public static string GetOutfitUrl(long outfitId, string apiBase = null)
        {
            if (outfitId <= 0)
                throw new ArgumentOutOfRangeException(nameof(outfitId), "Roblox IDs must be positive.");
            return Api(apiBase) + "/v1/outfit?outfitId=" + outfitId.ToString(CultureInfo.InvariantCulture);
        }

        // A user's saved outfit (Avatar Editor > Creations, or a friend's): exported like a bundle, from Roblox's render of the
        // outfit, so the wearer doesn't need to be wearing it.
        public async Task<BundleInfo> GetOutfitAsync(long outfitId, CancellationToken cancellation)
        {
            byte[] bytes;
            try
            {
                bytes = await DownloadAsync(new Uri(GetOutfitUrl(outfitId, apiBase)), cancellation).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (cloudKey == null && error.Message.Contains("HTTP 404") && error.Message.StartsWith("The API", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Outfit " + outfitId + " was not found, or the API does not support outfits yet. " +
                    "Check the outfit ID, or set a Roblox cloud key in Settings to fetch it from Roblox directly.");
            }
            JObject details = JObject.Parse(Encoding.UTF8.GetString(bytes));
            var outfit = new BundleInfo { Id = outfitId, OutfitId = outfitId, IsOutfit = true, Name = details.Value<string>("name")?.Trim() };
            foreach (JObject asset in (details["assets"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                int assetType = asset["assetType"] is JObject typed ? typed.Value<int?>("id") ?? 0 : asset.Value<int?>("assetType") ?? 0;
                outfit.Assets.Add(new JObject { ["id"] = asset["id"], ["name"] = asset["name"], ["assetType"] = new JObject { ["id"] = assetType } });
            }
            if (details.Value<long?>("id") is long found && found != outfitId)
                throw new InvalidDataException("Roblox returned no outfit " + outfitId + ".");
            if (string.IsNullOrEmpty(outfit.Name))
                outfit.Name = "Outfit " + outfitId;
            return outfit;
        }

        // The Share tab: avatars, outfits, bundles and catalog items people recommend, from the API's /v1/shares routes.
        // Only the type ("avatar", "outfit", "bundle", "item" or "mesh") and the Roblox ID (and a mesh's texture ID) are
        // shared; the API names each entry from Roblox.
        public sealed class SharedEntry
        {
            public long Key;
            public string Type;
            public long Id;
            // A mesh's texture, or null.
            public long? TextureId;
            public string Name;
            public DateTime Created;
            public int Likes;

            internal static SharedEntry From(JObject entry) => new SharedEntry
            {
                Key = entry.Value<long>("key"),
                Type = entry.Value<string>("type"),
                Id = long.Parse(entry.Value<string>("id"), NumberStyles.None, CultureInfo.InvariantCulture),
                TextureId = entry.Value<string>("textureId") is string texture && texture.Length > 0
                    ? long.Parse(texture, NumberStyles.None, CultureInfo.InvariantCulture) : (long?)null,
                Name = entry.Value<string>("name") ?? "",
                Created = entry.Value<DateTime?>("created")?.ToLocalTime() ?? DateTime.MinValue,
                Likes = entry.Value<int?>("likes") ?? 0
            };
        }

        // One page of the share list (newest or most liked first, optionally of one type, and optionally only entries whose name
        // contains search or whose ID is it), and the next page's number or null.
        public async Task<(List<SharedEntry> Entries, int? NextPage)> GetSharesAsync(string type, bool popular, int page, CancellationToken cancellation,
            string search = null)
        {
            string query = "?sort=" + (popular ? "popular" : "new") + "&page=" + page.ToString(CultureInfo.InvariantCulture) +
                (type != null ? "&type=" + Uri.EscapeDataString(type) : "") +
                (!string.IsNullOrWhiteSpace(search) ? "&q=" + Uri.EscapeDataString(search.Trim()) : "");
            JObject result = await ShareRequestAsync(HttpMethod.Get, query, null, cancellation).ConfigureAwait(false);
            var entries = (result["data"] as JArray)?.OfType<JObject>().Select(SharedEntry.From).ToList() ?? new List<SharedEntry>();
            return (entries, result.Value<int?>("nextPage"));
        }

        // Shares an avatar (user ID), outfit, bundle, catalog item or mesh (with its texture, if any). Sharing one already
        // shared answers its existing entry.
        public async Task<SharedEntry> ShareAsync(string type, long id, CancellationToken cancellation, long? textureId = null)
        {
            var body = new JObject { ["type"] = type, ["id"] = id.ToString(CultureInfo.InvariantCulture) };
            if (textureId.HasValue)
                body["textureId"] = textureId.Value.ToString(CultureInfo.InvariantCulture);
            return SharedEntry.From(await ShareRequestAsync(HttpMethod.Post, "", body, cancellation).ConfigureAwait(false));
        }

        // Likes an entry (or takes the like back) and answers its like count.
        public async Task<int> LikeShareAsync(long key, bool like, CancellationToken cancellation) =>
            (await ShareRequestAsync(like ? HttpMethod.Post : HttpMethod.Delete, "/" + key.ToString(CultureInfo.InvariantCulture) + "/like", null,
                cancellation).ConfigureAwait(false)).Value<int?>("likes") ?? 0;

        public Task ReportShareAsync(long key, CancellationToken cancellation) =>
            ShareRequestAsync(HttpMethod.Post, "/" + key.ToString(CultureInfo.InvariantCulture) + "/report", null, cancellation);

        // The share routes are the API's own (there is no Roblox endpoint for them), so they always go to the API.
        private async Task<JObject> ShareRequestAsync(HttpMethod method, string path, JObject body, CancellationToken cancellation)
        {
            var uri = new Uri(apiBase + "/v1/shares" + path);
            using (var request = new HttpRequestMessage(method, uri))
            {
                request.Headers.TryAddWithoutValidation(VersionHeader, AppVersion);
                request.Headers.TryAddWithoutValidation("User-Agent", "RoPorter/" + AppVersion);
                if (body != null)
                    request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
                using (HttpResponseMessage response = await client.SendAsync(request, cancellation).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                        throw await FailureAsync(response, uri).ConfigureAwait(false);
                    return JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                }
            }
        }

        // The outfit's picture (Roblox's outfit thumbnail JSON) from the API's /v1/outfit/thumbnail route.
        public Task<byte[]> DownloadOutfitThumbnailAsync(long outfitId, CancellationToken cancellation) =>
            DownloadThumbnailAsync(new Uri(apiBase + "/v1/outfit/thumbnail?outfitId=" + outfitId.ToString(CultureInfo.InvariantCulture)), cancellation);

        // A bundle's catalog picture, or a saved outfit's.
        public Task<byte[]> DownloadPictureAsync(BundleInfo bundle, CancellationToken cancellation) => bundle.IsOutfit
            ? DownloadOutfitThumbnailAsync(bundle.OutfitId, cancellation) : DownloadBundleThumbnailAsync(bundle.Id, cancellation);

        // Bundle details (Roblox's catalog bundle JSON) from the API's /v1/bundle route.
        public static string GetBundleUrl(long bundleId, string apiBase = null)
        {
            if (bundleId <= 0)
                throw new ArgumentOutOfRangeException(nameof(bundleId), "Roblox IDs must be positive.");
            return Api(apiBase) + "/v1/bundle?bundleId=" + bundleId.ToString(CultureInfo.InvariantCulture);
        }

        // The outfit's 3D render (the same JSON as avatar-3d), from the API's /v1/users/outfit-3d route.
        public static string GetOutfitRequestUrl(long outfitId, string apiBase = null) =>
            Api(apiBase) + "/v1/users/outfit-3d?outfitId=" + outfitId.ToString(CultureInfo.InvariantCulture);

        public async Task<BundleInfo> GetBundleAsync(long bundleId, CancellationToken cancellation)
        {
            JObject details = JObject.Parse(Encoding.UTF8.GetString(await DownloadAsync(new Uri(GetBundleUrl(bundleId, apiBase)), cancellation).ConfigureAwait(false)));
            var bundle = new BundleInfo { Id = bundleId, Name = details.Value<string>("name")?.Trim() };
            foreach (JObject item in (details["items"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                string type = item.Value<string>("type");
                if (type == "UserOutfit" && bundle.OutfitId == 0)
                    bundle.OutfitId = item.Value<long?>("id") ?? 0;
                else if (type == "Asset")
                {
                    int assetType = item["assetType"] is JObject typed ? typed.Value<int?>("id") ?? 0 : item.Value<int?>("assetType") ?? 0;
                    bundle.Assets.Add(new JObject { ["id"] = item["id"], ["name"] = item["name"], ["assetType"] = new JObject { ["id"] = assetType } });
                }
            }
            if (string.IsNullOrEmpty(bundle.Name))
                throw new InvalidDataException("Roblox returned no bundle " + bundleId + ".");
            if (bundle.OutfitId <= 0)
                throw new InvalidDataException("Bundle " + bundleId + " has no outfit for Roblox to render.");
            return bundle;
        }

        // The bundle's catalog picture (Roblox's bundle thumbnail JSON) from the API's /v1/bundle/thumbnail route.
        public Task<byte[]> DownloadBundleThumbnailAsync(long bundleId, CancellationToken cancellation) =>
            DownloadThumbnailAsync(new Uri(apiBase + "/v1/bundle/thumbnail?bundleId=" + bundleId.ToString(CultureInfo.InvariantCulture)), cancellation);

        private async Task<string> GetDescriptorUrlAsync(Uri requestUrl, IProgress<string> progress, CancellationToken cancellation)
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                byte[] bytes = await DownloadAsync(requestUrl, cancellation).ConfigureAwait(false);
                JObject result = JObject.Parse(Encoding.UTF8.GetString(bytes));
                if (result["data"] is JArray batch)
                    result = batch.First as JObject ?? throw new InvalidDataException("Roblox returned no 3D thumbnail.");
                string state = result.Value<string>("state");
                if (state == "Completed")
                {
                    string url = result.Value<string>("imageUrl");
                    return ResolveCdnReference(url).AbsoluteUri;
                }
                if (state != "Pending")
                    throw new InvalidDataException("Roblox's 3D model is unavailable (state: " + (state ?? "missing") +
                        "). The item may be moderated, unsupported, or not renderable in 3D.");
                progress?.Report("Waiting for Roblox to render the model (" + (attempt + 1) + "/20)...");
                if (attempt < 19)
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellation).ConfigureAwait(false);
            }
            throw new TimeoutException("Roblox did not finish rendering the model. Try again later.");
        }

        private const string CatalogTextureKey = "__catalog_texture__";

        // Catalog items are built from the item's own model file (its mesh and colour texture), since the API has no
        // 3D render route for them.
        private async Task<WavefrontModel> BuildCatalogModelAsync(long id, Dictionary<string, byte[]> localTextures,
            IProgress<string> progress, CancellationToken cancellation)
        {
            progress?.Report("Downloading catalog item " + id + "...");
            RobloxModelFile.AccessoryModel item = RobloxModelFile.ReadAccessory(
                await DownloadAssetAsync(id, cancellation, AccessoryAssetFormat).ConfigureAwait(false));
            if (!item.MeshId.HasValue)
                throw new InvalidDataException("The catalog item does not reference a mesh.");
            progress?.Report("Downloading mesh " + item.MeshId.Value + "...");
            RobloxMesh mesh = RobloxMesh.Parse(await DownloadAssetAsync(item.MeshId.Value, cancellation).ConfigureAwait(false));

            var material = new ObjMaterial { Name = "Item", DoubleSided = item.DoubleSided };
            if (item.TextureId.HasValue)
            {
                try
                {
                    localTextures[CatalogTextureKey] = await DownloadAssetAsync(item.TextureId.Value, cancellation).ConfigureAwait(false);
                    material.Texture = CatalogTextureKey;
                }
                catch (Exception error) when (error is AssetAccessException || error is HttpRequestException || error is InvalidDataException)
                {
                    progress?.Report("Item texture unavailable (" + error.Message + "); exporting it untextured.");
                }
            }

            var model = new WavefrontModel();
            model.Materials.Add(material.Name, material);
            model.Positions.AddRange(mesh.Positions);
            model.Normals.AddRange(mesh.Normals);
            model.Texcoords.AddRange(mesh.Texcoords);
            foreach (int[] face in mesh.Faces)
            {
                cancellation.ThrowIfCancellationRequested();
                model.Triangles.Add(new ObjTriangle
                {
                    Material = material.Name,
                    Group = "Handle",
                    Corners = face.Select(index => new ObjCorner { Position = index, Texture = index, Normal = index }).ToArray()
                });
            }
            progress?.Report("Mesh " + mesh.Version + ": " + model.Triangles.Count + " triangles.");
            return model;
        }

        // Export scale: 1 is full size (Roblox's proportions at 0.28 m per stud; Garry's Mod's player size), down to MinimumScale.
        public const float MinimumScale = 0.1f;

        // Garry's Mod install used for Source exports; found through Steam when not set.
        public string GarrysModPath { get; set; }

        // The folder the last successful export was written to (for Garry's Mod, the addon folder).
        public string ExportFolder { get; private set; }

        public async Task<string> ExportAsync(long id, bool avatar, string descriptorUrl, string outputFolder,
            IProgress<string> progress, CancellationToken cancellation, ExportFormat format = ExportFormat.Glb, bool faceTracking = false,
            bool vrchatShapes = true, bool singleTexture = false, float scale = 1, bool connectJoints = false, BundleInfo bundle = null,
            bool applyMood = true, bool ownFolder = true, string modelFile = null, IReadOnlyDictionary<BodyPart, string> r6Attachments = null, string deadlockHero = null,
            string exportName = null, string l4d2Survivor = null, string tf2Class = null, bool firstPersonHands = true, bool npcs = false,
            long? meshId = null, long? textureId = null, string cssCharacter = null, string gtaVDonor = null)
        {
            // Deadlock's animations turn hands and feet far more than other games': a limb hung from one swings wildly.
            if (format == ExportFormat.Deadlock)
                r6Attachments = null;
            // A mesh asset (the Mesh type: a mesh ID and an optional texture ID) exports like a model file holding one mesh part.
            ModelContents meshContents = meshId.HasValue ? ModelFileBuilder.FromMesh(meshId.Value, textureId, "Mesh " + meshId.Value) : null;
            bool fromFile = modelFile != null || meshContents != null;
            // A model file (.rbxm / .rbxmx) exports like a catalog item: a prop named after the file.
            if (fromFile)
            {
                avatar = false;
                bundle = null;
            }
            // A bundle exports like an avatar wearing it: Roblox's render of the bundle's outfit, with its items as the assets.
            if (bundle != null)
            {
                avatar = true;
                id = bundle.Id;
            }
            if (!Enum.IsDefined(typeof(ExportFormat), format))
                throw new ArgumentOutOfRangeException(nameof(format));
            // Tower Unite player models are rigged to the mannequin skeleton from Tower Unite's own SDK, with one texture.
            TowerUniteInstall towerUnite = null;
            if (format == ExportFormat.TowerUnite && avatar)
            {
                towerUnite = TowerUniteInstall.Find() ?? throw new InvalidDataException(
                    "Tower Unite was not found. Install it through Steam: player models are rigged to the skeleton in its Workshop SDK.");
                singleTexture = true;
            }
            // A GTA V add-on ped is built on a ped exported from the user's game, with the whole avatar on one texture.
            GtaVDonor donor = null;
            if (format == ExportFormat.GtaVLegacy && avatar)
            {
                donor = GtaVDonor.Open(gtaVDonor);
                singleTexture = true;
            }
            if (!(scale >= MinimumScale && scale <= 1))
                throw new ArgumentOutOfRangeException(nameof(scale), "The export scale must be between " + MinimumScale.ToString(CultureInfo.InvariantCulture) + " and 1.");
            // The Source formats build the same Source model; Valve's player skeleton is read from Garry's Mod's files, or for
            // Left 4 Dead 2 and Team Fortress 2 from the replaced character's own.
            bool source = format == ExportFormat.GarrysMod || format == ExportFormat.SourceFilmmaker || format == ExportFormat.Left4Dead2 ||
                format == ExportFormat.TeamFortress2 || format == ExportFormat.CounterStrikeSource;
            GarrysModInstall garrysMod = null;
            SfmInstall sfm = null;
            L4d2Install l4d2 = null;
            L4d2Survivor survivor = null;
            Tf2Install tf2 = null;
            Tf2Class playerClass = null;
            CssInstall css = null;
            CssCharacter character = null;
            if (format == ExportFormat.CounterStrikeSource)
            {
                // An avatar or bundle replaces a player model; a mesh, model or catalog item becomes a static prop.
                character = !avatar ? null : CssCharacter.Find(cssCharacter ?? "") ?? throw new InvalidDataException("Choose the player model to replace.");
                string windowsOnly = OperatingSystem.IsWindows() ? "" : " On Linux and macOS, install the Windows version of Counter-Strike: Source " +
                    "(in Steam: Properties > Compatibility > Force the use of a Steam Play compatibility tool) and Wine.";
                css = CssInstall.Find() ?? throw new InvalidDataException("Counter-Strike: Source was not found. Install it through Steam: the player " +
                    "model's skeleton and animations are read from its files." + windowsOnly);
                // Counter-Strike: Source may not ship studiomdl; another Source 2013 game's compiles the same models.
                css.Compiler = new[] { SourceExporter.StudioMdlFor(css.StudioMdl), css.StudioMdl, Tf2Install.Find()?.StudioMdl,
                    GarrysModInstall.Find(GarrysModPath)?.StudioMdl }.FirstOrDefault(path => path != null && File.Exists(path))
                    ?? throw new InvalidDataException("No model compiler was found: Counter-Strike: Source has no studiomdl, and neither Team Fortress 2 " +
                        "nor Garry's Mod (whose studiomdl compiles the same models) is installed. Choose a studiomdl in Settings > Model compiler." + windowsOnly);
                faceTracking = false;
            }
            else if (format == ExportFormat.TeamFortress2)
            {
                // An avatar or bundle replaces a class; a place becomes a map; a mesh, model or catalog item becomes a static prop.
                bool map = !avatar;
                playerClass = map ? null : Tf2Class.Find(tf2Class ?? "") ?? throw new InvalidDataException("Choose the class to replace.");
                string windowsOnly = OperatingSystem.IsWindows() ? "" : " On Linux and macOS, install the Windows version of Team Fortress 2 " +
                    "(in Steam: Properties > Compatibility > Force the use of a Steam Play compatibility tool) and Wine.";
                tf2 = Tf2Install.Find() ?? throw new InvalidDataException("Team Fortress 2 was not found. Install it through Steam: " + (map
                    ? "its map compiler builds the map." : "the class's skeleton and animations are read from its files.") + windowsOnly);
                if (!File.Exists(SourceExporter.StudioMdlFor(tf2.StudioMdl)) || !map && !File.Exists(tf2.VpkTool))
                    throw new InvalidDataException("Team Fortress 2's model compiler was not found (bin\\studiomdl.exe and bin\\vpk.exe). Verify the " +
                        "game's files in Steam (Properties > Installed Files)." + windowsOnly);
                faceTracking = false;
            }
            else if (format == ExportFormat.Left4Dead2)
            {
                // An avatar or bundle replaces a survivor; a mesh, model or catalog item becomes a static prop.
                survivor = !avatar ? null : L4d2Survivor.Find(l4d2Survivor ?? "") ?? throw new InvalidDataException("Choose the survivor to replace.");
                string windowsOnly = OperatingSystem.IsWindows() ? "" : " On Linux and macOS, install the Windows version of Left 4 Dead 2 " +
                    "(in Steam: Properties > Compatibility > Force the use of a Steam Play compatibility tool) and Wine.";
                l4d2 = L4d2Install.Find() ?? throw new InvalidDataException("Left 4 Dead 2 was not found. Install it through Steam: the survivor's " +
                    "skeleton and animations are read from its files." + windowsOnly);
                if (!File.Exists(SourceExporter.StudioMdlFor(l4d2.StudioMdl)) || !File.Exists(l4d2.VpkTool))
                    throw new InvalidDataException("Left 4 Dead 2's model compiler was not found (bin\\studiomdl.exe and bin\\vpk.exe). Install the " +
                        "Left 4 Dead 2 Authoring Tools through Steam (Library > Tools)." + windowsOnly);
                faceTracking = false;
            }
            else if (source)
            {
                // Its model compiler comes only with the Windows version of the game: on Linux and macOS, Steam's Windows version
                // (Proton, or "Force the use of a specific Steam Play compatibility tool"), run in Wine.
                string windowsOnly = OperatingSystem.IsWindows() ? "" : " On Linux and macOS, install the Windows version of Garry's Mod " +
                    "(in Steam: Properties > Compatibility > Force the use of a Steam Play compatibility tool) and Wine.";
                garrysMod = GarrysModInstall.Find(GarrysModPath) ?? throw new InvalidDataException((format == ExportFormat.GarrysMod
                    ? "Garry's Mod was not found. Install it through Steam (its studiomdl compiles the model)."
                    : "Garry's Mod was not found. Install it through Steam: Valve's player skeleton is read from its files.") + windowsOnly);
                faceTracking = false;
            }
            if (format == ExportFormat.SourceFilmmaker)
                sfm = SfmInstall.Find() ?? throw new InvalidDataException("Source Filmmaker was not found. Install it through Steam (its studiomdl compiles the model).");
            if (!fromFile)
                GetRequestUrl(id, avatar);
            cancellation.ThrowIfCancellationRequested();
            WavefrontModel model;
            JObject descriptor = null;
            var localTextures = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            // A place (.rbxl / .rbxlx) exported to Garry's Mod or Team Fortress 2 becomes a map; in other formats it is one static model.
            ModelContents placeMap = null, fileContents = null;
            if (fromFile)
            {
                if (meshContents != null)
                    progress?.Report("Downloading mesh " + meshId.Value + (textureId.HasValue ? " and texture " + textureId.Value : " (no texture)") + "...");
                else
                    progress?.Report("Reading " + Path.GetFileName(modelFile) + "...");
                ModelContents contents = fileContents = meshContents ?? ModelFileBuilder.Read(File.ReadAllBytes(modelFile));
                if (contents.IsPlace && (format == ExportFormat.GarrysMod || format == ExportFormat.TeamFortress2))
                {
                    placeMap = contents;
                    model = new WavefrontModel();
                }
                else
                    try
                    {
                        model = await ModelFileBuilder.BuildAsync(contents, (assetId, token) => DownloadAssetAsync(assetId, token),
                            localTextures, progress, cancellation).ConfigureAwait(false);
                    }
                    catch (InvalidDataException) when (meshContents != null)
                    {
                        // A MeshPart's or model's asset ID (a model file rather than a mesh) exports as that model.
                        byte[] asset = await DownloadAssetAsync(meshId.Value, cancellation).ConfigureAwait(false);
                        if (asset.Length > 8 && System.Text.Encoding.ASCII.GetString(asset, 0, 7) == "<roblox")
                        {
                            progress?.Report("Asset " + meshId.Value + " is a model, not a mesh: exporting the model.");
                            contents = fileContents = ModelFileBuilder.Read(asset);
                            model = await ModelFileBuilder.BuildAsync(contents, (assetId, token) => DownloadAssetAsync(assetId, token),
                                localTextures, progress, cancellation).ConfigureAwait(false);
                        }
                        else
                            throw new InvalidDataException("Mesh " + meshId.Value + " could not be downloaded or read. Check that it is a mesh's " +
                                "asset ID (the number in a MeshId, such as rbxassetid://12221720), not a catalog item, model or decal.");
                    }
            }
            else if (!avatar && string.IsNullOrWhiteSpace(descriptorUrl))
            {
                model = await BuildCatalogModelAsync(id, localTextures, progress, cancellation).ConfigureAwait(false);
            }
            else
            {
                progress?.Report("Fetching Roblox's rendered 3D model...");
                string url = !string.IsNullOrWhiteSpace(descriptorUrl) ? descriptorUrl.Trim()
                    : bundle != null ? await GetDescriptorUrlAsync(new Uri(GetOutfitRequestUrl(bundle.OutfitId, apiBase)), progress, cancellation).ConfigureAwait(false)
                    : await GetDescriptorUrlAsync(id, avatar, progress, cancellation).ConfigureAwait(false);
                Uri descriptorUri = ResolveCdnReference(url);
                descriptor = JObject.Parse(Encoding.UTF8.GetString(await DownloadAsync(descriptorUri, cancellation).ConfigureAwait(false)));
                string objReference = descriptor.Value<string>("obj");
                string mtlReference = descriptor.Value<string>("mtl");
                if (objReference == null || mtlReference == null)
                    throw new InvalidDataException("The URL is not a Roblox OBJ/MTL 3D model descriptor. Copy the 3D request's imageUrl, not a preview image.");

                progress?.Report("Downloading geometry and materials...");
                string obj = Encoding.UTF8.GetString(await DownloadAsync(ResolveCdnReference(objReference), cancellation).ConfigureAwait(false));
                string mtl = Encoding.UTF8.GetString(await DownloadAsync(ResolveCdnReference(mtlReference), cancellation).ConfigureAwait(false));
                model = WavefrontModel.Parse(obj, mtl, cancellation);
            }
            AvatarRig rig = null;
            FaceShapes face = null;
            HashSet<string> gearGroups = null;
            Dictionary<string, string> accessoryBodygroups = null;
            if (avatar)
            {
                List<JObject> avatarAssets = null;
                List<AccessoryInfo> accessories = null;
                try
                {
                    avatarAssets = bundle != null ? bundle.Assets : await GetAvatarAssetsAsync(id, progress, cancellation).ConfigureAwait(false);
                    accessories = await GetAccessoriesAsync(avatarAssets, progress, cancellation).ConfigureAwait(false);
                }
                catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                {
                    progress?.Report("Avatar details unavailable (" + error.Message + "); accessories are weighted from their shape. " +
                        "Layered clothing gets estimated weights instead of Roblox's own; export again later for those.");
                }
                progress?.Report("Building humanoid rig...");
                rig = AvatarRig.Build(model, accessories, cancellation, connectJoints, r6Attachments);
                progress?.Report("Rig parts: " + rig.Describe());
                // Accessories whose MeshPart is DoubleSided are drawn from both sides; everything else is culled like Roblox.
                foreach (ObjTriangle triangle in model.Triangles)
                    if (rig.AccessoryGroups.TryGetValue(triangle.Group, out AccessoryInfo worn) && worn.DoubleSided)
                        model.Materials[triangle.Material].DoubleSided = true;
                // Gear (asset type 19) is in Roblox's render but is not part of the avatar. Garry's Mod keeps it as a bodygroup
                // that starts hidden; other formats leave it out.
                if (rig.HeldGroups.Count > 0)
                {
                    gearGroups = new HashSet<string>(rig.HeldGroups, StringComparer.Ordinal);
                    string names = string.Join(", ", gearGroups.Select(group =>
                        rig.AccessoryGroups.TryGetValue(group, out AccessoryInfo item) ? item.Name : group).Distinct());
                    if (source)
                        progress?.Report("Gear " + names + " is a \"gear\" bodygroup (hidden until it is switched on).");
                    else
                    {
                        model.Triangles.RemoveAll(triangle => gearGroups.Contains(triangle.Group));
                        gearGroups = null;
                        progress?.Report("Left out gear: " + names + ".");
                    }
                }
                // Garry's Mod and SFM keep each worn accessory as its own bodygroup, so it can be toggled in-game.
                if (source && rig.AccessoryGroups.Count > 0)
                    accessoryBodygroups = rig.AccessoryGroups.Where(pair => !rig.HeldGroups.Contains(pair.Key))
                        .ToDictionary(pair => pair.Key, pair => string.IsNullOrWhiteSpace(pair.Value.Name) ? pair.Key : pair.Value.Name, StringComparer.Ordinal);
                try
                {
                    if (avatarAssets == null)
                        throw new InvalidDataException("the avatar's item list could not be downloaded");
                    face = await BuildFaceAsync(avatarAssets, model, rig, localTextures, faceTracking, vrchatShapes, progress, cancellation).ConfigureAwait(false);
                    progress?.Report("Added " + face.Shapes.Count + " face shape keys.");
                    // Without the mood the face rests neutral: its "Default" shape key starts at 0 (and Source models don't
                    // bake it in).
                    FaceShape mood = face.Shapes.FirstOrDefault(shape => shape.Name == FaceShapeBuilder.MoodShapeName);
                    if (mood != null && !applyMood)
                    {
                        mood.Weight = 0;
                        progress?.Report("Mood expression not applied; the face is neutral.");
                    }
                    if (faceTracking)
                    {
                        var unified = new HashSet<string>(FaceShapeBuilder.UnifiedExpressionNames, StringComparer.Ordinal);
                        progress?.Report("Face tracking: " + face.Shapes.Count(shape => unified.Contains(shape.Name)) +
                            " Unified Expressions shapes for VRCFaceTracking.");
                    }
                }
                catch (Exception error) when (error is InvalidDataException || error is NotSupportedException ||
                    error is AssetAccessException || error is HttpRequestException || error is JsonException)
                {
                    progress?.Report("Face shape keys skipped: " + error.Message);
                    // Roblox renders the face with its mood, and without the head's own mesh it can't be undone.
                    progress?.Report("The face stays as Roblox rendered it" + (applyMood ? "." : ", with its mood: Apply mood expression only works when the face shapes are built."));
                    if (faceTracking)
                        progress?.Report("Face tracking support needs a dynamic head with facial animation (FACS); none was added.");
                }
                if (face != null)
                    foreach (var pair in face.FaceBones)
                        rig.SetFaceBone(pair.Key, pair.Value);
                rig.ApplyTPose(model);
                rig.AnchorHelperBones(model);
                progress?.Report("Posed in a T-pose with a full humanoid skeleton (" + AvatarRig.BoneNames.Length + " bones).");
            }
            // Face makeup layers (extra copies of the head) are decals: their texture's transparency is kept as it is.
            var headLayers = new HashSet<string>(rig?.HeadLayers ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var decalMaterials = new HashSet<string>(model.Triangles.Where(t => headLayers.Contains(t.Group)).Select(t => t.Material), StringComparer.Ordinal);
            var bodyGroups = new HashSet<string>(rig != null ? rig.Parts.Keys.Where(g => !headLayers.Contains(g)) :
                model.Triangles.Select(t => t.Group).Where(g => g.StartsWith("Player", StringComparison.OrdinalIgnoreCase)), StringComparer.Ordinal);
            // Body textures (clothing composites) and overlay materials show the part colour through transparent texels.
            var overlayMaterials = new HashSet<string>(model.Triangles.Where(t => bodyGroups.Contains(t.Group)).Select(t => t.Material)
                .Concat(model.Materials.Values.Where(m => m.Overlay).Select(m => m.Name)), StringComparer.Ordinal);
            overlayMaterials.ExceptWith(decalMaterials);
            string[] textureReferences = (descriptor?["textures"] as JArray)?.Values<string>().ToArray() ?? Array.Empty<string>();
            var availableTextures = new Dictionary<string, Uri>(StringComparer.Ordinal);
            foreach (string reference in textureReferences)
            {
                Uri textureUri = ResolveCdnReference(reference);
                availableTextures[reference] = textureUri;
                availableTextures[Path.GetFileName(textureUri.AbsolutePath)] = textureUri;
            }

            string outputRoot = Path.GetFullPath(outputFolder);
            Directory.CreateDirectory(outputRoot);
            // Avatars are named after the account's username, items after their catalog name: the export folder, the model
            // file, the single-texture files, and the Garry's Mod paths. Exporting the same name again replaces its folder.
            string username = null, itemName = null, itemLabel = null, itemType = null;
            // A name typed in by the user replaces the username or item name, so several exports of one account don't collide.
            string custom = null;
            if (!string.IsNullOrWhiteSpace(exportName))
            {
                try
                {
                    custom = SafeName(exportName.Trim(), id);
                }
                catch (InvalidDataException)
                {
                    throw new InvalidDataException("The export name needs at least one letter or digit.");
                }
            }
            if (custom != null && avatar && bundle == null && !fromFile)
            {
                // Usernames are letters, digits and underscores, and the rest of the export expects that.
                username = custom;
            }
            else if (fromFile)
            {
                // Model files are named after the file (a mesh after its ID) and listed under "Models" in Garry's Mod's spawn menu.
                itemLabel = meshContents != null ? "Mesh " + meshId.Value : Path.GetFileNameWithoutExtension(modelFile).Trim();
                itemType = "Models";
                try
                {
                    itemName = SafeName(itemLabel, 0);
                }
                catch (InvalidDataException)
                {
                    itemName = "Model";
                }
                if (itemLabel.Length == 0)
                    itemLabel = itemName;
            }
            else if (bundle != null)
            {
                // Bundles are named after the bundle; its name is also the playermodel's name in Garry's Mod.
                username = bundle.Name;
                itemName = SafeName(bundle.Name, bundle.Id);
            }
            else if (avatar)
                try
                {
                    username = await GetUsernameAsync(id, cancellation).ConfigureAwait(false);
                }
                catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                {
                    progress?.Report("Username unavailable (" + error.Message + "); the export is named after user ID " + id + ".");
                }
            else
                try
                {
                    JObject item = await GetCatalogItemAsync(id, cancellation).ConfigureAwait(false);
                    itemType = ItemType(item);
                    itemLabel = DisplayName(item, id);
                    itemName = SafeName(itemLabel, id);
                }
                catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                {
                    progress?.Report("Item name unavailable (" + error.Message + "); the export is named after item ID " + id + ".");
                }
            if (custom != null && username != custom)
            {
                // Items, bundles and model files: the typed name is also what games show.
                itemName = custom;
                if (bundle != null)
                    username = exportName.Trim();
                else
                    itemLabel = exportName.Trim();
            }
            string name = (bundle != null ? itemName : username ?? itemName) ?? id.ToString(CultureInfo.InvariantCulture);
            // A short name: Source paths inside it (materials\models\roporter\<name>\...) must stay under Windows' 260
            // characters even in Garry's Mod's deep addons folder.
            string staging;
            do
                staging = Path.Combine(outputRoot, ".rp-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            while (Directory.Exists(staging) || File.Exists(staging));
            // Without its own folder (to collect many exports in one), the export goes straight into the output folder; its
            // textures folder is named after it so exports don't share one. Garry's Mod exports are collected into one addon:
            // the output folder itself, or, when that is Garry's Mod's addons folder (where loose files would not load), the
            // "RoPorter" addon inside it.
            bool flat = !ownFolder;
            string textureDir = flat ? name + "_textures" : "textures";
            string destination = Path.Combine(outputRoot, name);
            string shared = format == ExportFormat.GarrysMod && IsAddonsFolder(outputRoot) ? Path.Combine(outputRoot, SharedAddon) : outputRoot;
            CreateStaging(staging, outputRoot);
            try
            {
                if (placeMap != null)
                {
                    MapGame mapGame = tf2 != null ? MapGame.TeamFortress2(tf2) : MapGame.GarrysMod(garrysMod);
                    string mapFile = await ExportPlaceMapAsync(placeMap, staging, name, itemLabel, scale, mapGame, destination, progress, cancellation).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    if (flat)
                    {
                        MergeInto(staging, shared, name);
                        ExportFolder = null;
                        return Path.Combine(shared, mapFile);
                    }
                    await PublishAsync(staging, destination, progress, cancellation).ConfigureAwait(false);
                    ExportFolder = destination;
                    return Path.Combine(destination, mapFile);
                }
                Directory.CreateDirectory(Path.Combine(staging, textureDir));
                var textures = new Dictionary<string, string>(StringComparer.Ordinal);
                var maps = new Dictionary<string, MaterialMaps>(StringComparer.Ordinal);
                var downloaded = new Dictionary<string, string>(StringComparer.Ordinal);
                var converted = new Dictionary<string, string>(StringComparer.Ordinal);
                string Full(string relative) => Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar));

                async Task<string> FetchAsync(string texture)
                {
                    cancellation.ThrowIfCancellationRequested();
                    Uri textureUri = null;
                    string sourceKey;
                    if (localTextures.TryGetValue(texture, out byte[] localImage))
                    {
                        sourceKey = "local:" + texture;
                    }
                    else
                    {
                        if (!availableTextures.TryGetValue(texture, out textureUri))
                        {
                            // Older renderers append an image extension to the hash in the MTL only.
                            string hash = Path.GetFileNameWithoutExtension(texture);
                            if (!availableTextures.TryGetValue(hash, out textureUri))
                                throw new InvalidDataException("Material texture is missing from Roblox's descriptor: " + texture);
                        }
                        sourceKey = textureUri.AbsoluteUri;
                    }
                    if (downloaded.TryGetValue(sourceKey, out string relativePath))
                        return relativePath;
                    bool cached = localImage == null && IsRobloxCdn(textureUri) && ContentCache.Contains(ContentCache.Cdn, textureUri.AbsolutePath.Trim('/'));
                    progress?.Report(cached ? "Texture " + (downloaded.Count + 1) + " is in the content cache." : "Downloading texture " + (downloaded.Count + 1) + "...");
                    byte[] image = localImage ?? await DownloadAsync(textureUri, cancellation).ConfigureAwait(false);
                    string extension;
                    if (image.Length >= 8 && image.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                        extension = ".png";
                    else if (image.Length >= 3 && image[0] == 255 && image[1] == 216 && image[2] == 255)
                        extension = ".jpg";
                    else
                        throw new InvalidDataException("Roblox returned an unsupported texture format (expected PNG or JPEG).");
                    if (!Picture.IsImage(image))
                        throw new InvalidDataException("Roblox returned an invalid texture image.");
                    relativePath = textureDir + "/texture-" + downloaded.Count + extension;
                    File.WriteAllBytes(Full(relativePath), image);
                    downloaded.Add(sourceKey, relativePath);
                    return relativePath;
                }

                // PBR maps are optional: a map that cannot be downloaded is skipped rather than failing the export.
                async Task<string> FetchMapAsync(ObjMaterial material, string texture, string kind)
                {
                    if (texture == null)
                        return null;
                    try
                    {
                        return await FetchAsync(texture).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is ArgumentException)
                    {
                        progress?.Report(material.Name + ": " + kind + " map skipped (" + error.Message + ").");
                        return null;
                    }
                }

                foreach (ObjMaterial material in model.Triangles.Select(triangle => model.Materials[triangle.Material]).Distinct())
                {
                    if (material.Texture != null)
                    {
                        string relativePath = await FetchAsync(material.Texture).ConfigureAwait(false);
                        if (!overlayMaterials.Contains(material.Name) && !decalMaterials.Contains(material.Name) && !material.AlphaModeGiven &&
                            NeverOpaque(Full(relativePath)))
                        {
                            if (!converted.TryGetValue(relativePath + "|solid", out string solid))
                            {
                                solid = textureDir + "/material-" + textures.Count + "-solid.png";
                                Solidify(Full(relativePath), Full(solid));
                                converted[relativePath + "|solid"] = solid;
                            }
                            relativePath = solid;
                        }
                        if (overlayMaterials.Contains(material.Name))
                        {
                            string key = relativePath + "|" + string.Join(",", material.Diffuse);
                            if (!converted.TryGetValue(key, out string composite))
                            {
                                composite = textureDir + "/material-" + textures.Count + ".png";
                                CompositeOverColor(Full(relativePath), Full(composite), material.Diffuse);
                                converted[key] = composite;
                            }
                            relativePath = composite;
                        }
                        textures.Add(material.Name, relativePath);
                    }

                    var extra = new MaterialMaps { Normal = await FetchMapAsync(material, material.NormalTexture, "normal").ConfigureAwait(false) };
                    string packed = await FetchMapAsync(material, material.PackedTexture, "metalness/roughness").ConfigureAwait(false);
                    if (packed != null)
                    {
                        if (!converted.TryGetValue(packed, out string metallicRoughness))
                        {
                            metallicRoughness = textureDir + "/metal-rough-" + converted.Count + ".png";
                            PackMetallicRoughness(Full(packed), Full(metallicRoughness));
                            converted[packed] = metallicRoughness;
                        }
                        extra.MetallicRoughness = metallicRoughness;
                    }
                    string emissive = await FetchMapAsync(material, material.EmissiveTexture, "emissive").ConfigureAwait(false);
                    float[] strength = material.Emissive ?? new float[] { 1, 1, 1 };
                    float peak = strength.Max();
                    if (emissive != null && peak > 0 && !IsBlack(Full(emissive)))
                    {
                        extra.Emissive = emissive;
                        extra.EmissiveStrength = Math.Max(1, peak);
                        extra.EmissiveFactor = strength.Select(value => value / extra.EmissiveStrength).ToArray();
                    }
                    if (extra.Normal != null || extra.MetallicRoughness != null || extra.Emissive != null)
                        maps[material.Name] = extra;
                }
                if (maps.Count > 0)
                    progress?.Report("PBR maps: " + maps.Values.Count(m => m.Normal != null) + " normal, " +
                        maps.Values.Count(m => m.MetallicRoughness != null) + " metalness/roughness, " +
                        maps.Values.Count(m => m.Emissive != null) + " emissive.");

                TextureAtlas.Result atlas = null;
                if (singleTexture || format == ExportFormat.Deadlock)
                {
                    progress?.Report("Merging " + model.Triangles.Select(t => t.Material).Distinct().Count() + " materials into one texture set...");
                    atlas = TextureAtlas.Build(model, staging, textures, maps, name, cancellation);
                    textures = atlas.Textures;
                    maps = atlas.Maps;
                    progress?.Report("Single texture: " + atlas.Width + "x" + atlas.Height + " (" + string.Join(", ",
                        atlas.Files.Except(atlas.GltfOnlyFiles)) + ").");
                }

                string fileName = name + (format == ExportFormat.Glb ? ".glb" : format == ExportFormat.Gltf ? ".gltf" : ".fbx");
                if (scale < 1)
                    progress?.Report("Scale: " + scale.ToString("0.##", CultureInfo.InvariantCulture) + " of full size.");
                bool game = format == ExportFormat.TowerUnite || format == ExportFormat.Source2 || format == ExportFormat.Deadlock ||
                    format == ExportFormat.GtaVLegacy;
                if (!source && !game)
                    progress?.Report("Writing " + format.ToString().ToUpperInvariant() + ": " + model.Triangles.Count + " triangles...");
                if (format == ExportFormat.SourceFilmmaker)
                {
                    fileName = SourceExporter.Export(new ExportScene(model, rig, face, scale), textures, maps, staging, name, garrysMod, progress, cancellation,
                        username, itemLabel, itemType, gearGroups, sfm, accessoryGroups: accessoryBodygroups);
                    Directory.Delete(Path.Combine(staging, textureDir), true);
                    foreach (string file in atlas?.Files ?? new List<string>())
                        if (File.Exists(Full(file)))
                            File.Move(Full(file), Path.Combine(staging, "src", file));
                    // SFM Workshop preview image: the avatar's headshot, the item's or the bundle's picture.
                    byte[] picture = null;
                    try
                    {
                        // A model file has no Roblox picture: its Workshop image is a picture of its parts.
                        picture = fromFile ? FilePicture(fileContents, model, localTextures) : bundle != null ? await DownloadPictureAsync(bundle, cancellation).ConfigureAwait(false)
                            : await DownloadThumbnailAsync(id, avatar, cancellation, background: true).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                    {
                        progress?.Report("Thumbnail unavailable (" + error.Message + "); the Workshop image is a plain background.");
                    }
                    Workshop.WriteIcon(picture, Path.Combine(staging, Workshop.IconFile), avatar && bundle == null || fromFile);
                    // SFM Workshop page image, as for Garry's Mod: a bundle's picture, or an avatar's profile background with its
                    // full-body render.
                    try
                    {
                        if (bundle != null)
                        {
                            if (picture != null)
                                Workshop.WritePreview(null, null, picture, Path.Combine(staging, Workshop.PreviewFile));
                        }
                        else if (avatar)
                        {
                            KeyValuePair<byte[], int?> background = new KeyValuePair<byte[], int?>(null, null);
                            try
                            {
                                background = await DownloadProfileBackgroundAsync(id, cancellation).ConfigureAwait(false);
                            }
                            catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                            {
                                progress?.Report("Profile background unavailable (" + error.Message + ").");
                            }
                            Workshop.WritePreview(background.Key, background.Value, await DownloadAvatarRenderAsync(id, cancellation).ConfigureAwait(false),
                                Path.Combine(staging, Workshop.PreviewFile));
                        }
                    }
                    catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                    {
                        progress?.Report("Workshop page image skipped (" + error.Message + ").");
                    }
                    // A re-export keeps the SFM Workshop item of the last upload, so uploading again updates it.
                    string previousId = Path.Combine(destination, SfmWorkshop.IdFile);
                    if (File.Exists(previousId))
                        File.Copy(previousId, Path.Combine(staging, SfmWorkshop.IdFile), true);
                }
                else if (format == ExportFormat.Left4Dead2 || format == ExportFormat.TeamFortress2 || format == ExportFormat.CounterStrikeSource)
                {
                    // The replaced character's HUD pictures: the avatar's headshot and full-body render, or the bundle's picture.
                    byte[] head = null, body = null;
                    try
                    {
                        // A prop has no HUD pictures to replace.
                        if (avatar && bundle != null)
                            body = await DownloadPictureAsync(bundle, cancellation).ConfigureAwait(false);
                        else if (avatar)
                        {
                            head = await DownloadThumbnailAsync(id, true, cancellation).ConfigureAwait(false);
                            body = await DownloadAvatarRenderAsync(id, cancellation).ConfigureAwait(false);
                        }
                    }
                    catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                    {
                        progress?.Report("Avatar picture unavailable (" + error.Message + ").");
                    }
                    // The replacement and its first-person arms, packed into a .vpk beside their sources.
                    fileName = SourceExporter.Export(new ExportScene(model, rig, face, scale), textures, maps, staging, name, null, progress, cancellation,
                        username, itemLabel, itemType, gearGroups, accessoryGroups: accessoryBodygroups, l4d2: l4d2, survivor: survivor, headshot: head, bodyShot: body,
                        tf2: tf2, tf2Class: playerClass, hands: firstPersonHands, css: css, cssCharacter: character);
                    Directory.Delete(Path.Combine(staging, textureDir), true);
                    foreach (string file in atlas?.Files ?? new List<string>())
                        if (File.Exists(Full(file)))
                            File.Move(Full(file), Path.Combine(staging, "src", file));
                }
                else if (format == ExportFormat.GarrysMod)
                {
                    // Playermodels are listed under the account's username so players can find their avatar. Bundles have their
                    // own spawn menu category.
                    fileName = SourceExporter.Export(new ExportScene(model, rig, face, scale), textures, maps, staging, name, garrysMod, progress, cancellation,
                        username, itemLabel, itemType, gearGroups, playerCategory: bundle == null ? null : bundle.IsOutfit ? "Outfits" : "Bundles", accessoryGroups: accessoryBodygroups,
                        hands: firstPersonHands, npcs: npcs);
                    Directory.Delete(Path.Combine(staging, textureDir), true);
                    // The merged PNGs are source art for a Source model; keep them with the other sources.
                    foreach (string file in atlas?.Files ?? new List<string>())
                        if (File.Exists(Full(file)))
                            File.Move(Full(file), Path.Combine(staging, "src", file));

                    // Workshop icon: the avatar's headshot with its background, or the item's thumbnail.
                    byte[] thumbnail = null;
                    try
                    {
                        thumbnail = fromFile ? FilePicture(fileContents, model, localTextures) : bundle != null ? await DownloadPictureAsync(bundle, cancellation).ConfigureAwait(false)
                            : await DownloadThumbnailAsync(id, avatar, cancellation, background: true).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                    {
                        progress?.Report("Thumbnail unavailable (" + error.Message + "); the Workshop icon is a plain background.");
                    }
                    Workshop.WriteIcon(thumbnail, Path.Combine(staging, Workshop.IconFile), avatar && bundle == null || fromFile);
                    if (bundle != null)
                    {
                        // Workshop page image for a bundle: its catalog picture on a plain background.
                        if (thumbnail != null)
                            Workshop.WritePreview(null, null, thumbnail, Path.Combine(staging, Workshop.PreviewFile));
                    }
                    else if (avatar)
                        try
                        {
                            // Workshop page image: the profile background with the full-body render on top.
                            KeyValuePair<byte[], int?> background = new KeyValuePair<byte[], int?>(null, null);
                            try
                            {
                                background = await DownloadProfileBackgroundAsync(id, cancellation).ConfigureAwait(false);
                            }
                            catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                            {
                                progress?.Report("Profile background unavailable (" + error.Message + ").");
                            }
                            byte[] render = await DownloadAvatarRenderAsync(id, cancellation).ConfigureAwait(false);
                            Workshop.WritePreview(background.Key, background.Value, render, Path.Combine(staging, Workshop.PreviewFile));
                            progress?.Report("Workshop page image: " + Workshop.PreviewFile + " (add it on the Workshop page; gmpublish cannot upload it).");
                        }
                        catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                        {
                            progress?.Report("Workshop page image skipped (" + error.Message + ").");
                        }
                    // A re-export keeps the Workshop item of the last upload, so uploading again updates it.
                    long? published = Workshop.IsAddon(destination) ? Workshop.PublishedId(destination) : null;
                    if (published.HasValue)
                        Workshop.SetPublishedId(staging, published.Value);
                }
                else if (game)
                {
                    // A Deadlock hero takes the player's head for its icons and their headshot with its background for its cards.
                    byte[] head = null, portrait = null;
                    if (format == ExportFormat.Deadlock && avatar && bundle == null && !fromFile)
                        try
                        {
                            head = await DownloadThumbnailAsync(id, avatar, cancellation).ConfigureAwait(false);
                            portrait = await DownloadThumbnailAsync(id, avatar, cancellation, background: true).ConfigureAwait(false);
                        }
                        catch (Exception error) when (error is HttpRequestException || error is InvalidDataException || error is JsonException)
                        {
                            progress?.Report("Head picture unavailable (" + error.Message + "); the hero keeps the icons it has.");
                        }
                    // The game's files are written beside the model with their own names; the downloads are no longer needed.
                    fileName = format == ExportFormat.Deadlock
                        ? DeadlockExporter.Export(new ExportScene(model, rig, face, scale), textures, staging, name, deadlockHero, username ?? name, head, portrait, progress, cancellation)
                        : donor != null
                        ? GtaVPedExporter.Export(new ExportScene(model, rig, face, scale), textures, staging, name, donor, progress, cancellation)
                        : format == ExportFormat.GtaVLegacy
                        ? GtaVExporter.Export(new ExportScene(model, rig, face, scale), textures, staging, name, progress, cancellation)
                        : format == ExportFormat.TowerUnite
                        ? TowerUniteExporter.Export(new ExportScene(model, rig, face, scale), textures, maps, staging, name, towerUnite, progress, cancellation)
                        : Source2Exporter.Export(new ExportScene(model, rig, face, scale), textures, maps, staging, name, progress, cancellation);
                    Directory.Delete(Path.Combine(staging, textureDir), true);
                    foreach (string file in atlas?.Files ?? new List<string>())
                        if (File.Exists(Full(file)))
                            File.Delete(Full(file));
                }
                else if (format == ExportFormat.Fbx)
                    FbxWriter.Write(new ExportScene(model, rig, face, scale), textures, maps, Path.Combine(staging, fileName), cancellation);
                else
                    GltfWriter.Write(new ExportScene(model, rig, face, scale), textures, maps, Path.Combine(staging, fileName), format, cancellation);
                if (format != ExportFormat.Gltf)
                    foreach (string file in atlas?.GltfOnlyFiles ?? new List<string>())
                        File.Delete(Full(file));
                if (format == ExportFormat.Glb)
                {
                    Directory.Delete(Path.Combine(staging, textureDir), true);
                }
                else if (!source && !game)
                {
                    // Raw downloads replaced by composites, packed maps, or the atlas are not referenced by the model. FBX
                    // materials have no metalness/roughness input, so those maps are kept beside it instead.
                    var referenced = new HashSet<string>(textures.Values
                        .Concat(maps.Values.SelectMany(m => new[] { m.Normal, m.MetallicRoughness, m.Emissive }))
                        .Where(relative => relative != null).Select(relative => Path.GetFullPath(Full(relative))), StringComparer.OrdinalIgnoreCase);
                    string folder = Path.Combine(staging, textureDir);
                    foreach (string file in Directory.GetFiles(folder))
                        if (!referenced.Contains(Path.GetFullPath(file)))
                            File.Delete(file);
                    if (Directory.GetFileSystemEntries(folder).Length == 0)
                        Directory.Delete(folder);
                }
                // A place's own sky has no place in a model file: its six images are saved beside the model.
                if (fileContents?.IsPlace == true && !source && !game)
                    await ModelFileBuilder.WriteSkyAsync(fileContents, Path.Combine(staging, "Sky"), (assetId, token) => DownloadAssetAsync(assetId, token),
                        progress, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (flat)
                {
                    MergeInto(staging, shared, name);
                    // A shared folder holds many exports, so it is not offered for Workshop upload.
                    ExportFolder = null;
                    return Path.Combine(shared, fileName);
                }
                await PublishAsync(staging, destination, progress, cancellation).ConfigureAwait(false);
                ExportFolder = destination;
                return Path.Combine(destination, fileName);
            }
            catch (Exception)
            {
                // The export's own error is the one to show; leftover temporary files only get a note.
                DeleteStaging(staging, progress);
                throw;
            }
        }

        // Creates the export's temporary folder and checks that a file can be written in it. Windows' Controlled folder access
        // (and some antivirus programs) keeps unknown programs from writing to Documents, RoPorter's default output folder,
        // and Windows then reports the new folder as not found or access denied, which on its own explains nothing.
        private static void CreateStaging(string staging, string outputRoot)
        {
            try
            {
                Directory.CreateDirectory(staging);
                string probe = Path.Combine(staging, "write.test");
                File.WriteAllBytes(probe, new byte[0]);
                File.Delete(probe);
            }
            catch (Exception error) when (error is IOException && !(error is PathTooLongException) || error is UnauthorizedAccessException)
            {
                try
                {
                    if (Directory.Exists(staging))
                        Directory.Delete(staging, true);
                }
                catch (Exception cleanupError) when (cleanupError is IOException || cleanupError is UnauthorizedAccessException)
                {
                }
                throw new IOException("RoPorter could not write to the output folder " + outputRoot + " (" + error.Message + ") " +
                    SourceExporter.BlockedFolderHint(Environment.ProcessPath ?? "RoPorter"), error);
            }
        }

        // A model file's picture for its Workshop icon (PNG): its built model with meshes and textures, as RoPorter's preview
        // shows it, or else its parts as boxes; null when there is nothing to draw.
        private static byte[] FilePicture(ModelContents contents, WavefrontModel model, Dictionary<string, byte[]> textures)
        {
            if (contents == null)
                return null;
            using (Picture picture = (model != null ? PlaceRender.Render(model, textures, Workshop.IconSize) : null) ?? PlaceRender.Preview(contents, Workshop.IconSize))
                return picture?.Encode(PictureFormat.Png);
        }

        // A place as a map: for Garry's Mod an addon (the map, its materials and prop models, and an addon.json of type "map"),
        // for Team Fortress 2 the map with its materials and models packed in.
        private async Task<string> ExportPlaceMapAsync(ModelContents contents, string staging, string name, string label, float scale,
            MapGame game, string destination, IProgress<string> progress, CancellationToken cancellation)
        {
            string map = await SourceMap.ExportAsync(contents, (assetId, token) => DownloadAssetAsync(assetId, token), staging, name, scale,
                game, progress, cancellation).ConfigureAwait(false);
            string mapName = Path.GetFileNameWithoutExtension(map);
            if (!game.Addon)
            {
                progress?.Report("Map " + mapName + ": copy " + Path.GetFileName(map) + " (in the export's maps folder) into Team Fortress 2\\tf\\maps, " +
                    "then start Team Fortress 2 and enter \"map " + mapName + "\" in the console.");
                return map;
            }
            // gmad cannot parse addon.json with a byte order mark.
            File.WriteAllText(Path.Combine(staging, "addon.json"), "{\n\t\"title\": " + JsonConvert.ToString(label) +
                ",\n\t\"description\": " + JsonConvert.ToString(SourceExporter.WorkshopDescription) +
                ",\n\t\"type\": \"map\",\n\t\"tags\": [\"build\", \"fun\"],\n\t\"ignore\": [\"src/*\", \"" + Workshop.IconFile + "\", \"" + Workshop.PreviewFile + "\"]\n}\n",
                new UTF8Encoding(false));
            // A re-export keeps the Workshop item of the last upload, so uploading again updates it.
            long? published = Workshop.IsAddon(destination) ? Workshop.PublishedId(destination) : null;
            if (published.HasValue)
                Workshop.SetPublishedId(staging, published.Value);
            progress?.Report("Map " + Path.GetFileNameWithoutExtension(map) + ": start a game in Garry's Mod and pick it from the map list (Sandbox).");
            return map;
        }

        // The shared Garry's Mod addon that collects exports when the output folder is Garry's Mod's addons folder.
        private const string SharedAddon = "RoPorter";

        private static bool IsAddonsFolder(string folder) =>
            string.Equals(Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), "addons", StringComparison.OrdinalIgnoreCase);

        // Moves a finished export into a shared output folder, replacing files of the same name. Source sources go into
        // src\<name> and the per-export Workshop files are dropped, since a shared folder is never uploaded as one item. A
        // shared Garry's Mod addon has one addon.json: an existing one is kept, and a new one is titled "RoPorter".
        private static void MergeInto(string staging, string outputRoot, string name)
        {
            foreach (string drop in new[] { Workshop.IconFile, Workshop.PreviewFile, SfmWorkshop.IdFile })
                File.Delete(Path.Combine(staging, drop));
            string addon = Path.Combine(staging, "addon.json");
            if (File.Exists(addon))
            {
                if (File.Exists(Path.Combine(outputRoot, "addon.json")))
                    File.Delete(addon);
                else
                {
                    JObject json = JObject.Parse(File.ReadAllText(addon));
                    json["title"] = SharedAddon;
                    // gmad cannot parse addon.json with a byte order mark.
                    File.WriteAllText(addon, json.ToString(Formatting.Indented).Replace("  ", "\t") + "\n", new UTF8Encoding(false));
                }
            }
            string src = Path.Combine(staging, "src");
            if (Directory.Exists(src))
            {
                string named = Path.Combine(staging, "src-" + Guid.NewGuid().ToString("N"));
                Directory.Move(src, named);
                Directory.CreateDirectory(src);
                Directory.Move(named, Path.Combine(src, name));
            }
            string root = Path.GetFullPath(staging).TrimEnd('\\') + "\\";
            foreach (string file in Directory.GetFiles(staging, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(outputRoot, Path.GetFullPath(file).Substring(root.Length));
                if (Directory.Exists(target))
                    Directory.Delete(target, true);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(file, target, true);
            }
            Directory.Delete(staging, true);
        }

        private static async Task PublishAsync(string staging, string destination, IProgress<string> progress,
            CancellationToken cancellation)
        {
            // A previous export of the same name is set aside first and only deleted once the new one is in place.
            string previous = null;
            if (Directory.Exists(destination) || File.Exists(destination))
            {
                previous = Path.Combine(Path.GetDirectoryName(destination), ".replaced-" + Guid.NewGuid().ToString("N"));
                try
                {
                    await MoveAsync(destination, previous, progress, cancellation).ConfigureAwait(false);
                }
                catch (Exception error) when ((error is IOException || error is UnauthorizedAccessException) && Directory.Exists(destination))
                {
                    // Something holds a handle inside the folder (Garry's Mod watches its addons' Lua folders, Explorer, an
                    // editor), so Windows refuses to rename it. Its files can still be overwritten.
                    ReplaceInPlace(staging, destination, progress, cancellation);
                    return;
                }
            }
            try
            {
                await MoveAsync(staging, destination, progress, cancellation).ConfigureAwait(false);
            }
            catch
            {
                if (previous != null)
                    Directory.Move(previous, destination);
                throw;
            }
            if (previous != null)
            {
                try
                {
                    Directory.Delete(previous, true);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    progress?.Report("The previous export could not be fully removed from " + previous + ": " + error.Message);
                }
            }
        }

        // Copies the new export over the previous one and removes the previous export's other files where possible.
        private static void ReplaceInPlace(string staging, string destination, IProgress<string> progress, CancellationToken cancellation)
        {
            string root = Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(staging, "*", SearchOption.AllDirectories))
            {
                cancellation.ThrowIfCancellationRequested();
                string target = Path.GetFullPath(Path.Combine(destination, Path.GetFullPath(file).Substring(root.Length)));
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    if (File.Exists(target))
                        File.SetAttributes(target, FileAttributes.Normal);
                    File.Copy(file, target, true);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    throw new IOException("The previous export at " + destination + " is in use and " + target + " could not be replaced (" +
                        error.Message + "). Close the program using it (for example Garry's Mod) and export again.", error);
                }
                written.Add(target);
            }
            int kept = 0;
            foreach (string file in Directory.GetFiles(destination, "*", SearchOption.AllDirectories))
                if (!written.Contains(Path.GetFullPath(file)))
                    try
                    {
                        File.Delete(file);
                    }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    {
                        kept++;
                    }
            foreach (string folder in Directory.GetDirectories(destination, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(folder).Any())
                        Directory.Delete(folder);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                }
            DeleteStaging(staging, progress);
            progress?.Report("The previous export is open in another program (for example Garry's Mod), so its files were replaced in place." +
                (kept > 0 ? " " + kept + " old file(s) in use could not be removed." : ""));
        }

        // Removes the export's temporary folder. A folder synced by OneDrive (or scanned by antivirus) is held for a moment
        // after its files are written, so removing it was refused ("Access to the path ... is denied"): it is tried again
        // for a few seconds, with read-only flags cleared. What still can't be removed gets a plain note.
        private static void DeleteStaging(string staging, IProgress<string> progress)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (!Directory.Exists(staging))
                        return;
                    foreach (string file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                        File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(staging, true);
                    return;
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    if (attempt < 5)
                    {
                        Thread.Sleep(250 * (attempt + 1));
                        continue;
                    }
                    if (Directory.Exists(staging))
                        progress?.Report("RoPorter's temporary folder " + staging + " could not be removed (" + error.Message + "). It is safe to " +
                            "delete it yourself; if the folder is synced by OneDrive, choosing an output folder outside OneDrive avoids this.");
                    return;
                }
            }
        }

        private static async Task MoveAsync(string source, string destination, IProgress<string> progress, CancellationToken cancellation)
        {
            for (int attempt = 0; ; attempt++)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    Directory.Move(source, destination);
                    return;
                }
                catch (IOException error) when (attempt < 4 &&
                    ((error.HResult & 0xffff) == 5 || (error.HResult & 0xffff) == 32 || (error.HResult & 0xffff) == 33))
                {
                    // Windows scanners can briefly hold newly written files open during a directory rename.
                    progress?.Report("Export files are busy; retrying publication...");
                    await Task.Delay(100 * (1 << attempt), cancellation).ConfigureAwait(false);
                }
            }
        }
    }
}

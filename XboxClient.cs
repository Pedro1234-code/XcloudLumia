using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;
using Windows.Storage;

namespace GreenVitaUwp
{
    public sealed class GameItem
    {
        internal long CachedAt { get; set; }
        public string Title { get; set; }
        public string TitleId { get; set; }
        public string ProductId { get; set; }
        public string Description { get; set; }
        public string Publisher { get; set; }
        public Uri CoverUri { get; set; }
        public Uri BannerUri { get; set; }
        public Uri SquareArtUri { get; set; }
    }

    public sealed class DeviceCode
    {
        public string UserCode { get; set; }
        public string VerificationUri { get; set; }
        public int IntervalSeconds { get; set; }
        public DateTime ExpiresUtc { get; set; }
    }

    public sealed class CloudSession
    {
        public string SessionPath { get; set; }
        public string EndpointHost { get; set; }
        public string EndpointToken { get; set; }
        public JsonObject Response { get; set; }
        public string State { get; set; }
        public string AnswerSdp { get; set; }
        internal CloudVideoPreferences Video { get; set; }
    }

    internal sealed class CloudVideoPreferences
    {
        private CloudVideoPreferences(int width, int height, int fps, string deviceOs)
        {
            Width = width;
            Height = height;
            Fps = fps;
            DeviceOs = deviceOs;
        }

        public int Width { get; }
        public int Height { get; }
        public int Fps { get; }
        public string DeviceOs { get; }
        public bool IsCompact => DeviceOs == null;

        public static string DefaultResolution =>
            Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Mobile" ? "720p" : "1080p";

        public static CloudVideoPreferences FromSettings(string resolution, string fps)
        {
            var frameRate = fps == "30" ? 30 : 60;
            if (resolution != "544p" && resolution != "720p" && resolution != "1080p")
                resolution = DefaultResolution;
            switch (resolution)
            {
                case "544p": return new CloudVideoPreferences(960, 544, frameRate, null);
                case "1080p": return new CloudVideoPreferences(1920, 1080, frameRate, "windows");
                default: return new CloudVideoPreferences(1280, 720, frameRate, "android");
            }
        }
    }

    public sealed class CloudIceCandidate
    {
        public string Candidate { get; set; }
        public string SdpMid { get; set; }
        public uint SdpMLineIndex { get; set; }
        public string UsernameFragment { get; set; }
    }

    internal sealed class RemoteIceBatch
    {
        public bool Pending { get; set; }
        public int ReceivedCount { get; set; }
        public int TeredoFallbackCount { get; set; }
        public List<CloudIceCandidate> Candidates { get; } = new List<CloudIceCandidate>();
    }

    public sealed class XboxClient
    {
        private const string ClientId = "1f907974-e22b-4810-a9de-d9647380c97e";
        private const string Scope = "xboxlive.signin openid profile offline_access";
        private static readonly HttpClient Http = new HttpClient();
        private string deviceCode;
        private DateTime deviceCodeExpiresUtc;
        private string refreshToken;
        private string accessToken;
        private Endpoint cloud;
        private Endpoint cloudF2p;
        private int pollIntervalSeconds = 5;
        public string Locale { get; set; } = "en-US";
        public string ServerRegions { get; set; } = "";

        private sealed class Endpoint { public string Host; public string Token; }
        public string UserCode { get; private set; }
        public string VerificationUri { get; private set; }
        public bool DeviceCodeExpired { get { return DateTime.UtcNow >= deviceCodeExpiresUtc; } }
        public int PollIntervalSeconds { get { return pollIntervalSeconds; } }

        internal static bool HasSavedSession => ApplicationData.Current.LocalSettings.Values.ContainsKey("refreshTokenProtected");

        public async Task<bool> LoadSavedLoginAsync()
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            if (!values.ContainsKey("refreshTokenProtected")) return false;
            try
            {
                var encrypted = CryptographicBuffer.DecodeFromBase64String((string)values["refreshTokenProtected"]);
                var provider = new DataProtectionProvider("LOCAL=user");
                var clear = await provider.UnprotectAsync(encrypted);
                refreshToken = CryptographicBuffer.ConvertBinaryToString(BinaryStringEncoding.Utf8, clear);
            }
            catch
            {
                values.Remove("refreshTokenProtected");
                refreshToken = null;
                return false;
            }
            try
            {
                await RefreshAccessTokenAsync();
                cloud = await GetCloudEndpointAsync();
                return true;
            }
            catch
            {
                values.Remove("refreshTokenProtected");
                refreshToken = accessToken = null;
                cloud = cloudF2p = null;
                return false;
            }
        }

        public async Task<DeviceCode> BeginDeviceCodeAsync()
        {
            var form = new Dictionary<string, string> { { "client_id", ClientId }, { "scope", Scope } };
            var json = await PostFormJsonAsync("https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode", form);
            deviceCode = RequiredString(json, "device_code");
            UserCode = RequiredString(json, "user_code");
            VerificationUri = json.GetNamedString("verification_uri", "https://microsoft.com/devicelogin");
            var interval = (int)json.GetNamedNumber("interval", 5);
            pollIntervalSeconds = Math.Max(1, interval);
            deviceCodeExpiresUtc = DateTime.UtcNow.AddSeconds(json.GetNamedNumber("expires_in", 900));
            return new DeviceCode { UserCode = UserCode, VerificationUri = VerificationUri, IntervalSeconds = pollIntervalSeconds, ExpiresUtc = deviceCodeExpiresUtc };
        }

        public async Task<bool> PollDeviceCodeAsync()
        {
            if (string.IsNullOrEmpty(deviceCode) || DeviceCodeExpired) return false;
            var form = new Dictionary<string, string> {
                { "grant_type", "urn:ietf:params:oauth:grant-type:device_code" }, { "client_id", ClientId }, { "device_code", deviceCode }
            };
            using (var response = await Http.PostAsync("https://login.microsoftonline.com/consumers/oauth2/v2.0/token", new FormUrlEncodedContent(form)))
            {
                var text = await response.Content.ReadAsStringAsync();
                JsonObject json;
                try { json = JsonObject.Parse(text); } catch { throw new InvalidOperationException("Microsoft sign-in returned an unreadable response."); }
                if (!response.IsSuccessStatusCode)
                {
                    var code = json.GetNamedString("error", "");
                    if (code == "authorization_pending") return false;
                    if (code == "slow_down") { pollIntervalSeconds += 5; return false; }
                    if (code == "expired_token" || code == "bad_verification_code") { deviceCodeExpiresUtc = DateTime.MinValue; return false; }
                    throw new InvalidOperationException(json.GetNamedString("error_description", "Device-code sign-in failed."));
                }
                refreshToken = RequiredString(json, "refresh_token");
                await SaveRefreshTokenAsync();
            }
            await RefreshAccessTokenAsync();
            cloud = await GetCloudEndpointAsync();
            return true;
        }

        public async Task<List<GameItem>> GetCatalogAsync()
        {
            if (cloud == null) { await RefreshAccessTokenAsync(); cloud = await GetCloudEndpointAsync(); }
            var json = await SendJsonAsync(HttpMethod.Get, cloud.Host.TrimEnd('/') + "/v2/titles", cloud.Token, null);
            var games = new List<GameItem>();
            JsonArray titles = null;
            if (json.ContainsKey("titles") && json["titles"].ValueType == JsonValueType.Array) titles = json.GetNamedArray("titles");
            else if (json.ContainsKey("results") && json["results"].ValueType == JsonValueType.Array) titles = json.GetNamedArray("results");
            if (titles == null) return games;
            foreach (var value in titles)
            {
                if (value.ValueType != JsonValueType.Object) continue;
                var item = value.GetObject();
                var id = item.GetNamedString("titleId", "");
                if (string.IsNullOrEmpty(id)) continue;
                var hasEntitlement = false;
                if (item.ContainsKey("details") && item["details"].ValueType == JsonValueType.Object)
                {
                    var details = item.GetNamedObject("details");
                    hasEntitlement = details.GetNamedBoolean("hasEntitlement", false);
                    var programs = details.ContainsKey("programs") && details["programs"].ValueType == JsonValueType.Array ? details.GetNamedArray("programs") : null;
                    var subscriptions = details.ContainsKey("userSubscriptions") && details["userSubscriptions"].ValueType == JsonValueType.Array ? details.GetNamedArray("userSubscriptions") : null;
                    if (programs != null && subscriptions != null)
                    {
                        foreach (var program in programs)
                            foreach (var subscription in subscriptions)
                                if (program.ValueType == JsonValueType.String && subscription.ValueType == JsonValueType.String && program.GetString() == subscription.GetString()) hasEntitlement = true;
                    }
                }
                if (!hasEntitlement) continue;
                var productId = item.ContainsKey("details") && item["details"].ValueType == JsonValueType.Object
                    ? CatalogString(item.GetNamedObject("details"), "productId")
                    : null;
                productId = productId ?? CatalogString(item, "productId");
                var title = CatalogString(item, "titleName") ?? CatalogString(item, "name");
                if (string.IsNullOrWhiteSpace(title) || string.Equals(title, id, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(title, productId, StringComparison.OrdinalIgnoreCase))
                    title = "Jogo Xbox";
                games.Add(new GameItem { Title = title, TitleId = id, ProductId = productId });
            }
            await LoadCatalogMetadataAsync(games, Locale ?? "en-US");
            games.Sort((left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left.Title, right.Title));
            return games;
        }

        private static async Task LoadCatalogMetadataAsync(List<GameItem> games, string locale)
        {
            var products = new Dictionary<string, List<GameItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (var game in games)
            {
                if (string.IsNullOrWhiteSpace(game.ProductId)) continue;
                if (!products.TryGetValue(game.ProductId, out var entries))
                {
                    entries = new List<GameItem>();
                    products.Add(game.ProductId, entries);
                }
                entries.Add(game);
            }
            var ids = await Task.Run(() => CatalogCache.Missing(products, locale));
            if (ids.Count == 0) return;
            string market;
            try { market = new RegionInfo(locale).TwoLetterISORegionName; }
            catch (ArgumentException) { market = "US"; }

            const int batchSize = 30;
            const int parallelism = 3;
            // Keep concurrency bounded so catalogue lookup does not flood a phone or the Store.
            var workers = new List<Task>();
            for (var worker = 0; worker < parallelism && worker * batchSize < ids.Count; worker++)
                workers.Add(LoadCatalogBatchesAsync(ids, products, market, locale, worker * batchSize,
                    batchSize, parallelism * batchSize));
            await Task.WhenAll(workers);
            await Task.Run(() => CatalogCache.Save(products, locale));
        }

        private static async Task LoadCatalogBatchesAsync(List<string> ids, Dictionary<string, List<GameItem>> products,
            string market, string locale, int first, int batchSize, int stride)
        {
            for (var start = first; start < ids.Count; start += stride)
            {
                var batch = ids.GetRange(start, Math.Min(batchSize, ids.Count - start));
                var localized = await FetchCatalogBatchAsync(batch, market, locale, products).ConfigureAwait(false);
                if (localized == null || (market == "US" && locale == "en-US")) continue;
                batch.RemoveAll(localized.Contains);
                if (batch.Count != 0)
                    await FetchCatalogBatchAsync(batch, "US", "en-US", products).ConfigureAwait(false);
            }
        }

        private static async Task<HashSet<string>> FetchCatalogBatchAsync(List<string> ids, string market,
            string locale, Dictionary<string, List<GameItem>> products)
        {
            try
            {
                var encodedIds = new string[ids.Count];
                for (var i = 0; i < ids.Count; i++)
                    encodedIds[i] = Uri.EscapeDataString(ids[i]);
                var url = "https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds=" +
                    string.Join(",", encodedIds) + "&market=" + Uri.EscapeDataString(market) +
                    "&languages=" + Uri.EscapeDataString(locale) + "&fieldsTemplate=Details";
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
                using (var response = await Http.GetAsync(url, timeout.Token).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var root = JsonObject.Parse(content);
                    var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var requested = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
                    if (!root.ContainsKey("Products") || root["Products"].ValueType != JsonValueType.Array) return found;
                    foreach (var value in root.GetNamedArray("Products"))
                    {
                        if (value.ValueType != JsonValueType.Object) continue;
                        var product = value.GetObject();
                        var id = CatalogString(product, "ProductId");
                        if (id == null || !requested.Contains(id) ||
                            !products.TryGetValue(id, out var games) || !product.ContainsKey("LocalizedProperties") ||
                            product["LocalizedProperties"].ValueType != JsonValueType.Array) continue;
                        var properties = product.GetNamedArray("LocalizedProperties");
                        if (properties.Count == 0 || properties[0].ValueType != JsonValueType.Object) continue;
                        var item = properties[0].GetObject();
                        var title = CatalogString(item, "ProductTitle");
                        if (string.IsNullOrWhiteSpace(title)) continue;
                        var cover = CatalogImage(item, 320, "h", "Poster", "BoxArt");
                        var banner = CatalogImage(item, 960, "w", "SuperHeroArt", "Screenshot", "TitledHeroArt");
                        var square = CatalogImage(item, 360, "w", "BoxArt");
                        foreach (var game in games)
                        {
                            game.Title = title;
                            game.Description = CatalogString(item, "ShortDescription") ?? CatalogString(item, "ProductDescription");
                            game.Publisher = CatalogString(item, "PublisherName");
                            game.CoverUri = cover ?? banner;
                            game.BannerUri = banner ?? cover;
                            game.SquareArtUri = square ?? cover ?? banner;
                        }
                        found.Add(id);
                    }
                    return found;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException ||
                                       ex is ArgumentException || ex is FormatException || ex is System.Runtime.InteropServices.COMException)
            {
                System.Diagnostics.Debug.WriteLine("Store metadata: " + ex.Message);
                return null;
            }
        }

        private static string CatalogString(JsonObject value, string key)
        {
            return value.ContainsKey(key) && value[key].ValueType == JsonValueType.String ? value[key].GetString() : null;
        }

        private static Uri CatalogImage(JsonObject item, int size, string axis, params string[] purposes)
        {
            if (!item.ContainsKey("Images") || item["Images"].ValueType != JsonValueType.Array) return null;
            var images = item.GetNamedArray("Images");
            foreach (var purpose in purposes)
            foreach (var value in images)
            {
                if (value.ValueType != JsonValueType.Object) continue;
                var image = value.GetObject();
                if (!string.Equals(CatalogString(image, "ImagePurpose"), purpose, StringComparison.OrdinalIgnoreCase)) continue;
                var url = CatalogString(image, "Uri");
                if (string.IsNullOrWhiteSpace(url)) continue;
                if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) continue;
                return new Uri(uri.AbsoluteUri + (string.IsNullOrEmpty(uri.Query) ? "?" : "&") + axis + "=" + size);
            }
            return null;
        }

        internal static async Task<byte[]> DownloadTileArtAsync(Uri imageUri)
        {
            const int limit = 2 * 1024 * 1024;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            using (var response = await Http.GetAsync(imageUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > limit)
                    throw new InvalidOperationException("A arte excede o tamanho permitido para download.");
                using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var buffer = new MemoryStream())
                {
                    var chunk = new byte[8192];
                    int read;
                    while ((read = await source.ReadAsync(chunk, 0, chunk.Length, timeout.Token).ConfigureAwait(false)) > 0)
                    {
                        if (buffer.Length + read > limit)
                            throw new InvalidOperationException("A arte excede o tamanho permitido para download.");
                        buffer.Write(chunk, 0, read);
                    }
                    return buffer.ToArray();
                }
            }
        }

        internal async Task<CloudSession> StartCloudGameAsync(string titleId, CloudVideoPreferences video)
        {
            if (cloud == null) { await RefreshAccessTokenAsync(); cloud = await GetCloudEndpointAsync(); }
            var settings = new JsonObject();
            settings.Add("nanoVersion", JsonValue.CreateStringValue("V3;WebrtcTransport.dll"));
            settings.Add("enableOptionalDataCollection", JsonValue.CreateBooleanValue(false));
            settings.Add("enableTextToSpeech", JsonValue.CreateBooleanValue(false));
            settings.Add("highContrast", JsonValue.CreateNumberValue(0));
            settings.Add("locale", JsonValue.CreateStringValue(Locale ?? "en-US"));
            settings.Add("useIceConnection", JsonValue.CreateBooleanValue(false));
            settings.Add("timezoneOffsetMinutes", JsonValue.CreateNumberValue((int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes));
            settings.Add("sdkType", JsonValue.CreateStringValue("web"));
            settings.Add("osName", JsonValue.CreateStringValue(video.DeviceOs ?? "windows"));
            var body = new JsonObject();
            body.Add("clientSessionId", JsonValue.CreateStringValue(Guid.NewGuid().ToString()));
            body.Add("titleId", JsonValue.CreateStringValue(titleId));
            body.Add("systemUpdateGroup", JsonValue.CreateStringValue(""));
            body.Add("serverId", JsonValue.CreateStringValue(""));
            body.Add("settings", settings);
            var fallbackRegions = new JsonArray();
            foreach (var region in (ServerRegions ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = region.Trim();
                if (name.Length > 0) fallbackRegions.Add(JsonValue.CreateStringValue(name));
            }
            body.Add("fallbackRegionNames", fallbackRegions);
            JsonObject result;
            var sessionEndpoint = cloud;
            var deviceInfo = MakeVideoDeviceInfo(video);
            try { result = await SendJsonAsync(HttpMethod.Post, cloud.Host.TrimEnd('/') + "/v5/sessions/cloud/play", cloud.Token, body, deviceInfo: deviceInfo); }
            catch (InvalidOperationException ex) when (ex.Message.IndexOf("OfferingDoesNotContainTitle", StringComparison.OrdinalIgnoreCase) >= 0 && cloudF2p != null)
            {
                sessionEndpoint = cloudF2p;
                result = await SendJsonAsync(HttpMethod.Post, cloudF2p.Host.TrimEnd('/') + "/v5/sessions/cloud/play", cloudF2p.Token, body, deviceInfo: deviceInfo);
            }
            var path = result.GetNamedString("sessionPath", "");
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("xCloud did not return a session path.");
            return new CloudSession { SessionPath = path, EndpointHost = sessionEndpoint.Host, EndpointToken = sessionEndpoint.Token, Response = result, State = "New", Video = video };
        }

        public async Task<string> PollSessionStateAsync(CloudSession session)
        {
            if (session == null || string.IsNullOrEmpty(session.SessionPath)) throw new ArgumentException("A valid cloud session is required.");
            var state = await SendJsonAsync(HttpMethod.Get, SessionUrl(session, "state"), session.EndpointToken, null);
            session.State = state.GetNamedString("state", "Unknown");
            return session.State;
        }

        // xCloud requires the separate Passport.NET transfer token at ReadyToConnect.
        public async Task ConnectCloudSessionAsync(CloudSession session)
        {
            if (session == null) throw new ArgumentNullException("session");
            if (string.IsNullOrEmpty(refreshToken)) throw new InvalidOperationException("Sign in again to connect this session.");
            var form = new Dictionary<string, string> {
                { "client_id", ClientId },
                { "scope", "service::http://Passport.NET/purpose::PURPOSE_XBOX_CLOUD_CONSOLE_TRANSFER_TOKEN" },
                { "grant_type", "refresh_token" },
                { "refresh_token", refreshToken }
            };
            var passport = await PostFormJsonAsync("https://login.live.com/oauth20_token.srf", form);
            var userToken = RequiredString(passport, "access_token");
            var body = new JsonObject();
            body.Add("userToken", JsonValue.CreateStringValue(userToken));
            await SendJsonAsync(HttpMethod.Post, SessionUrl(session, "connect"), session.EndpointToken, body);
        }

        public async Task<string> SubmitSdpOfferAsync(CloudSession session, string sdp)
        {
            if (session == null) throw new ArgumentNullException("session");
            var configuration = new JsonObject();
            configuration.Add("chatConfiguration", JsonObject.Parse("{\"bytesPerSample\":2,\"expectedClipDurationMs\":20,\"format\":{\"codec\":\"opus\",\"container\":\"webm\"},\"numChannels\":1,\"sampleFrequencyHz\":24000}"));
            configuration.Add("chat", JsonObject.Parse("{\"minVersion\":1,\"maxVersion\":1}"));
            configuration.Add("control", JsonObject.Parse("{\"minVersion\":1,\"maxVersion\":3}"));
            configuration.Add("input", JsonObject.Parse("{\"minVersion\":1,\"maxVersion\":9}"));
            configuration.Add("message", JsonObject.Parse("{\"minVersion\":1,\"maxVersion\":1}"));
            configuration.Add("reliableinput", JsonObject.Parse("{\"minVersion\":9,\"maxVersion\":9}"));
            configuration.Add("unreliableinput", JsonObject.Parse("{\"minVersion\":9,\"maxVersion\":9}"));
            var body = new JsonObject();
            body.Add("messageType", JsonValue.CreateStringValue("offer"));
            body.Add("sdp", JsonValue.CreateStringValue(sdp));
            body.Add("requestId", JsonValue.CreateStringValue("1"));
            body.Add("configuration", configuration);
            await SendJsonAsync(HttpMethod.Post, SessionUrl(session, "sdp"), session.EndpointToken, body);
            for (var attempt = 0; attempt < 120; attempt++)
            {
                await Task.Delay(500);
                var response = await SendJsonAsync(HttpMethod.Get, SessionUrl(session, "sdp"), session.EndpointToken, null);
                if (response.ContainsKey("status") && response["status"].ValueType == JsonValueType.Number && response.GetNamedNumber("status") == 204) continue;
                if (response.ContainsKey("errorDetails") && response["errorDetails"].ValueType != JsonValueType.Null)
                    throw new InvalidOperationException("xCloud SDP exchange failed: " + response["errorDetails"].Stringify());
                var exchange = RequiredString(response, "exchangeResponse");
                var answer = JsonObject.Parse(exchange);
                session.AnswerSdp = RequiredString(answer, "sdp");
                return session.AnswerSdp;
            }
            throw new TimeoutException("Timed out waiting for the xCloud SDP answer.");
        }

        public async Task UploadIceCandidatesAsync(CloudSession session, IList<CloudIceCandidate> candidates)
        {
            if (session == null) throw new ArgumentNullException("session");
            if (candidates == null || candidates.Count == 0) return;
            var encoded = new JsonArray();
            foreach (var candidate in candidates)
            {
                if (candidate == null || string.IsNullOrWhiteSpace(candidate.Candidate)) continue;
                var item = new JsonObject();
                item.Add("candidate", JsonValue.CreateStringValue(candidate.Candidate));
                item.Add("sdpMid", JsonValue.CreateStringValue(string.IsNullOrEmpty(candidate.SdpMid) ? "0" : candidate.SdpMid));
                item.Add("sdpMLineIndex", JsonValue.CreateNumberValue(candidate.SdpMLineIndex));
                if (!string.IsNullOrEmpty(candidate.UsernameFragment)) item.Add("usernameFragment", JsonValue.CreateStringValue(candidate.UsernameFragment));
                encoded.Add(JsonValue.CreateStringValue(item.Stringify()));
            }
            var body = new JsonObject();
            body.Add("candidates", encoded);
            var response = await SendJsonAsync(HttpMethod.Post, SessionUrl(session, "ice"), session.EndpointToken, body);
            ThrowIfExchangeFailed(response, "ICE upload");
        }

        public Task<JsonObject> SendKeepaliveAsync(CloudSession session)
        {
            if (session == null) throw new ArgumentNullException("session");
            return SendJsonAsync(HttpMethod.Post, SessionUrl(session, "keepalive"), session.EndpointToken, null);
        }

        internal async Task<RemoteIceBatch> PollIceCandidatesAsync(CloudSession session)
        {
            if (session == null) throw new ArgumentNullException("session");
            var response = await SendJsonAsync(HttpMethod.Get, SessionUrl(session, "ice"), session.EndpointToken, null);
            var batch = new RemoteIceBatch();
            if (response.ContainsKey("status") && response["status"].ValueType == JsonValueType.Number &&
                response.GetNamedNumber("status") == 204)
            {
                batch.Pending = true;
                return batch;
            }
            ThrowIfExchangeFailed(response, "ICE polling");
            IJsonValue exchange = response.ContainsKey("exchangeResponse") ? response["exchangeResponse"] : response;
            if (exchange.ValueType == JsonValueType.String)
            {
                if (!JsonValue.TryParse(exchange.GetString(), out var parsed))
                    throw new InvalidOperationException("xCloud ICE exchangeResponse is not valid JSON.");
                exchange = parsed;
            }
            if (exchange.ValueType == JsonValueType.Object)
            {
                var wrapper = exchange.GetObject();
                if (!wrapper.ContainsKey("candidates"))
                    throw new InvalidOperationException("xCloud ICE response has no candidate array.");
                exchange = wrapper["candidates"];
            }
            if (exchange.ValueType != JsonValueType.Array)
                throw new InvalidOperationException("xCloud ICE response has an invalid candidate array.");

            var values = exchange.GetArray();
            batch.ReceivedCount = values.Count;
            foreach (var value in values)
            {
                JsonObject item;
                if (value.ValueType == JsonValueType.Object) item = value.GetObject();
                else if (value.ValueType == JsonValueType.String && JsonObject.TryParse(value.GetString(), out var parsed)) item = parsed;
                else continue;

                var candidate = ReadIceString(item, "candidate")?.Trim();
                if (string.IsNullOrEmpty(candidate)) continue;
                if (candidate.StartsWith("a=", StringComparison.OrdinalIgnoreCase)) candidate = candidate.Substring(2);
                if (!candidate.StartsWith("candidate:", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = candidate.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 8 || !TryGetIceMediaLine(item, out var mediaLine)) continue;
                var mid = ReadIceString(item, "sdpMid");
                if (string.IsNullOrWhiteSpace(mid)) mid = "0";
                var usernameFragment = ReadIceString(item, "usernameFragment");
                batch.Candidates.Add(new CloudIceCandidate
                {
                    Candidate = candidate, SdpMid = mid, SdpMLineIndex = mediaLine, UsernameFragment = usernameFragment
                });
                if (string.Equals(parts[2], "UDP", StringComparison.OrdinalIgnoreCase) &&
                    TryDecodeTeredo(parts[4], out var address, out var port))
                {
                    AddTeredoFallback(batch, "10", address, 9002, mid, mediaLine, usernameFragment);
                    if (port != 0 && port != 9002)
                        AddTeredoFallback(batch, "11", address, port, mid, mediaLine, usernameFragment);
                }
            }
            return batch;
        }

        private static string ReadIceString(JsonObject candidate, string name)
        {
            if (!candidate.ContainsKey(name)) return null;
            var value = candidate[name];
            return value.ValueType == JsonValueType.String ? value.GetString() : null;
        }

        private static bool TryGetIceMediaLine(JsonObject item, out ushort index)
        {
            index = 0;
            if (!item.ContainsKey("sdpMLineIndex")) return true;
            var value = item["sdpMLineIndex"];
            if (value.ValueType == JsonValueType.Null) return true;
            if (value.ValueType == JsonValueType.String)
                return ushort.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out index);
            if (value.ValueType != JsonValueType.Number) return false;
            var number = value.GetNumber();
            if (number < 0 || number > ushort.MaxValue || number != Math.Truncate(number)) return false;
            index = (ushort)number;
            return true;
        }

        private static bool TryDecodeTeredo(string candidateAddress, out IPAddress address, out int port)
        {
            address = null;
            port = 0;
            if (!IPAddress.TryParse(candidateAddress, out var parsed)) return false;
            var bytes = parsed.GetAddressBytes();
            if (bytes.Length != 16 || bytes[0] != 0x20 || bytes[1] != 0x01 || bytes[2] != 0 || bytes[3] != 0)
                return false;

            port = ((bytes[10] << 8) | bytes[11]) ^ 0xffff;
            address = new IPAddress(new[] { (byte)(bytes[12] ^ 0xff), (byte)(bytes[13] ^ 0xff),
                (byte)(bytes[14] ^ 0xff), (byte)(bytes[15] ^ 0xff) });
            return true;
        }

        private static void AddTeredoFallback(RemoteIceBatch batch, string foundation, IPAddress address, int port,
            string mid, ushort mediaLine, string usernameFragment)
        {
            batch.Candidates.Add(new CloudIceCandidate
            {
                Candidate = string.Format(CultureInfo.InvariantCulture, "candidate:{0} 1 UDP 1 {1} {2} typ host", foundation, address, port),
                SdpMid = mid,
                SdpMLineIndex = mediaLine,
                UsernameFragment = usernameFragment
            });
            batch.TeredoFallbackCount++;
        }

        private static void ThrowIfExchangeFailed(JsonObject response, string operation)
        {
            if (response.ContainsKey("errorDetails") && response["errorDetails"].ValueType != JsonValueType.Null)
                throw new InvalidOperationException("xCloud " + operation + " failed: " + response["errorDetails"].Stringify());
        }

        private string SessionUrl(CloudSession session, string suffix)
        {
            var path = session.SessionPath.StartsWith("/") ? session.SessionPath : "/" + session.SessionPath;
            var host = string.IsNullOrEmpty(session.EndpointHost) ? cloud.Host : session.EndpointHost;
            return host.TrimEnd('/') + path.TrimEnd('/') + "/" + suffix;
        }

        public async Task StopSessionAsync(CloudSession session)
        {
            if (session == null || string.IsNullOrEmpty(session.SessionPath)) return;
            var path = session.SessionPath.StartsWith("/") ? session.SessionPath : "/" + session.SessionPath;
            var host = string.IsNullOrEmpty(session.EndpointHost) ? cloud.Host : session.EndpointHost;
            await SendJsonAsync(HttpMethod.Delete, host.TrimEnd('/') + path, session.EndpointToken ?? cloud.Token, null);
        }

        public async Task LogoutAsync()
        {
            refreshToken = accessToken = null; cloud = cloudF2p = null;
            ApplicationData.Current.LocalSettings.Values.Remove("refreshTokenProtected");
        }

        private async Task SaveRefreshTokenAsync()
        {
            var clear = CryptographicBuffer.ConvertStringToBinary(refreshToken, BinaryStringEncoding.Utf8);
            var provider = new DataProtectionProvider("LOCAL=user");
            var encrypted = await provider.ProtectAsync(clear);
            ApplicationData.Current.LocalSettings.Values["refreshTokenProtected"] = CryptographicBuffer.EncodeToBase64String(encrypted);
        }

        private async Task RefreshAccessTokenAsync()
        {
            var form = new Dictionary<string, string> { { "client_id", ClientId }, { "grant_type", "refresh_token" }, { "refresh_token", refreshToken }, { "scope", Scope } };
            var json = await PostFormJsonAsync("https://login.microsoftonline.com/consumers/oauth2/v2.0/token", form);
            accessToken = RequiredString(json, "access_token");
            if (json.ContainsKey("refresh_token")) { refreshToken = json.GetNamedString("refresh_token"); await SaveRefreshTokenAsync(); }
        }

        private async Task<Endpoint> GetCloudEndpointAsync()
        {
            var userProperties = new JsonObject();
            userProperties.Add("AuthMethod", JsonValue.CreateStringValue("RPS"));
            userProperties.Add("RpsTicket", JsonValue.CreateStringValue("d=" + accessToken));
            userProperties.Add("SiteName", JsonValue.CreateStringValue("user.auth.xboxlive.com"));
            var user = new JsonObject();
            user.Add("Properties", userProperties);
            user.Add("RelyingParty", JsonValue.CreateStringValue("http://auth.xboxlive.com"));
            user.Add("TokenType", JsonValue.CreateStringValue("JWT"));
            var userResult = await SendJsonAsync(HttpMethod.Post, "https://user.auth.xboxlive.com/user/authenticate", null, user, true);
            var xstsProperties = new JsonObject();
            xstsProperties.Add("SandboxId", JsonValue.CreateStringValue("RETAIL"));
            var userTokens = new JsonArray(); userTokens.Add(JsonValue.CreateStringValue(userResult.GetNamedString("Token")));
            xstsProperties.Add("UserTokens", userTokens);
            var xsts = new JsonObject(); xsts.Add("Properties", xstsProperties);
            xsts.Add("RelyingParty", JsonValue.CreateStringValue("http://gssv.xboxlive.com/"));
            xsts.Add("TokenType", JsonValue.CreateStringValue("JWT"));
            var xstsResult = await SendJsonAsync(HttpMethod.Post, "https://xsts.auth.xboxlive.com/xsts/authorize", null, xsts, true);
            var gssvToken = xstsResult.GetNamedString("Token");
            var gssv = await GetStreamingEndpointAsync(gssvToken, "xgpuweb");
            try { cloudF2p = await GetStreamingEndpointAsync(gssvToken, "xgpuwebf2p"); } catch { cloudF2p = null; }
            cloud = gssv;
            return gssv;
        }

        private static async Task<Endpoint> GetStreamingEndpointAsync(string gssvToken, string offering)
        {
            var login = new JsonObject(); login.Add("token", JsonValue.CreateStringValue(gssvToken));
            login.Add("offeringId", JsonValue.CreateStringValue(offering));
            var gssv = await SendJsonAsync(HttpMethod.Post, "https://" + offering + ".gssv-play-prod.xboxlive.com/v2/login/user", null, login);
            var regions = gssv.GetNamedObject("offeringSettings").GetNamedArray("regions");
            foreach (var item in regions)
            {
                var region = item.GetObject();
                if (region.GetNamedBoolean("isDefault", false)) return new Endpoint { Host = region.GetNamedString("baseUri"), Token = gssv.GetNamedString("gsToken") };
            }
            throw new InvalidOperationException("xCloud offering " + offering + " response did not include a default region.");
        }

        private static async Task<JsonObject> PostFormJsonAsync(string url, Dictionary<string, string> form)
        {
            using (var response = await Http.PostAsync(url, new FormUrlEncodedContent(form)))
            {
                var text = await response.Content.ReadAsStringAsync();
                JsonObject json; try { json = JsonObject.Parse(text); } catch { throw new InvalidOperationException("Service returned unreadable JSON (HTTP " + (int)response.StatusCode + ")."); }
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(json.GetNamedString("error_description", json.GetNamedString("error", "HTTP " + (int)response.StatusCode)));
                return json;
            }
        }

        private const string DefaultDeviceInfo = "{\"appInfo\":{\"env\":{\"clientAppId\":\"www.xbox.com\",\"clientAppType\":\"browser\",\"clientAppVersion\":\"26.1.97\",\"clientSdkVersion\":\"10.3.7\",\"httpEnvironment\":\"prod\",\"sdkInstallId\":\"\"}},\"dev\":{\"hw\":{\"make\":\"Microsoft\",\"model\":\"Windows 10 Mobile\",\"sdktype\":\"web\"},\"os\":{\"name\":\"windows\",\"platform\":\"mobile\"}}}";

        private static string MakeVideoDeviceInfo(CloudVideoPreferences video)
        {
            var info = JsonObject.Parse(DefaultDeviceInfo);
            var device = info.GetNamedObject("dev");
            if (!video.IsCompact)
            {
                var os = device.GetNamedObject("os");
                os["name"] = JsonValue.CreateStringValue(video.DeviceOs);
                os["platform"] = JsonValue.CreateStringValue("desktop");
            }
            var dimensions = new JsonObject
            {
                { "widthInPixels", JsonValue.CreateNumberValue(video.Width) },
                { "heightInPixels", JsonValue.CreateNumberValue(video.Height) }
            };
            device["displayInfo"] = new JsonObject { { "dimensions", dimensions } };
            return info.Stringify();
        }

        private static Task<JsonObject> SendJsonAsync(HttpMethod method, string url, string bearer, JsonObject body, bool xboxAuth = false, string deviceInfo = null)
        {
            var request = new HttpRequestMessage(method, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrEmpty(bearer)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (body != null) request.Content = new StringContent(body.Stringify(), Encoding.UTF8, "application/json");
            if (xboxAuth) request.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");
            if (url.IndexOf("gssv-play-prod", StringComparison.OrdinalIgnoreCase) >= 0 || !string.IsNullOrEmpty(bearer)) request.Headers.TryAddWithoutValidation("X-Gssv-Client", "XboxComBrowser");
            request.Headers.TryAddWithoutValidation("X-MS-Device-Info", deviceInfo ?? DefaultDeviceInfo);
            return SendCoreAsync(request);
        }

        private static async Task<JsonObject> SendCoreAsync(HttpRequestMessage request)
        {
            using (request)
            using (var response = await Http.SendAsync(request))
            {
                // A v5 exchange is still pending when the service responds with no content.
                if (response.StatusCode == HttpStatusCode.NoContent)
                {
                    return new JsonObject
                    {
                        { "status", JsonValue.CreateNumberValue((int)HttpStatusCode.NoContent) }
                    };
                }
                var text = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode && string.IsNullOrWhiteSpace(text)) return new JsonObject();
                JsonObject json; try { json = JsonObject.Parse(text); } catch { throw new InvalidOperationException("Xbox service returned unreadable JSON (HTTP " + (int)response.StatusCode + "): " + text); }
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException(json.GetNamedString("message", json.GetNamedString("code", "HTTP " + (int)response.StatusCode)));
                return json;
            }
        }

        private static string RequiredString(JsonObject json, string name)
        {
            if (!json.ContainsKey(name) || json[name].ValueType != JsonValueType.String) throw new InvalidOperationException("Response is missing " + name + ".");
            return json.GetNamedString(name);
        }
    }
}

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using UnityEngine.Networking;
using UnityEngine.Scripting;

namespace Nebula.Shared
{
    /// <summary>Release channel selected for publishing or consumption.</summary>
    public enum Channel
    {
        Dev,
        Production
    }

    /// <summary>Current release and concurrency token for a channel.</summary>
    [Preserve]
    public sealed class ChannelView
    {
        /// <summary>Channel name returned by the server.</summary>
        public string Channel { get; set; }
        /// <summary>Identifier of the active release.</summary>
        public string ReleaseId { get; set; }
        /// <summary>Revision token used to detect concurrent promotions.</summary>
        public string ETag { get; set; }
    }

    /// <summary>Identity and authorization scope reported by the server.</summary>
    [Preserve]
    public sealed class IdentityView
    {
        /// <summary>Stable subject identifier for this authenticated identity.</summary>
        public string SubjectId { get; set; }
        /// <summary>Credential or session category reported by the server.</summary>
        public string Kind { get; set; }
        /// <summary>Actions granted to this identity.</summary>
        public string[] Permissions { get; set; }
        /// <summary>Channels this identity can read.</summary>
        public string[] Channels { get; set; }
        /// <summary>Explicit container assignments. An empty list can also indicate global scope.</summary>
        public string[] ContainerIds { get; set; }
        /// <summary>Whether the identity has scope over present and future containers.</summary>
        public bool AllContainers { get; set; }

        /// <summary>Checks the requested action and container scope before contacting the server.</summary>
        public bool CanPublishTo(string containerId, string permission = "publish")
        {
            if (string.IsNullOrWhiteSpace(containerId) || Permissions == null ||
                Array.IndexOf(Permissions, permission) < 0 || (Kind != "User" && Kind != "Publishing"))
            {
                return false;
            }
            var administrator = Kind == "User" && Array.IndexOf(Permissions, "administrator") >= 0;
            if (permission == "promoteProduction")
            {
                return administrator;
            }
            if (permission != "publish" && permission != "promoteDev")
            {
                return false;
            }
            return administrator || AllContainers ||
                (ContainerIds != null && Array.IndexOf(ContainerIds, containerId) >= 0);
        }
    }

    /// <summary>Target, channel and transfer limits supported by a deployment.</summary>
    [Preserve]
    public sealed class Capabilities
    {
        /// <summary>Supported build target identifiers.</summary>
        public string[] Targets { get; set; }
        /// <summary>Release channels supported by this deployment.</summary>
        public string[] Channels { get; set; }
        /// <summary>Largest permitted artifact upload in bytes.</summary>
        public long MaxUploadBytes { get; set; }
        /// <summary>Maximum number of results in one page.</summary>
        public int MaxPageSize { get; set; }
        /// <summary>Lifetime of a download grant in seconds.</summary>
        public int DownloadLifetimeSeconds { get; set; }
    }

    /// <summary>Describes an API or transport failure without exposing the bearer credential.</summary>
    public sealed class NebulaException : Exception
    {
        /// <summary>HTTP status, or zero when no HTTP response was received.</summary>
        public int Status { get; }
        /// <summary>Machine-readable failure code supplied by the API or transport.</summary>
        public string Code { get; }
        /// <summary>Human-readable explanation of the failure.</summary>
        public string Detail => Message;
        /// <summary>Whether the failure may be transient. Only retry operations safe to repeat.</summary>
        public bool Retryable { get; }
        /// <summary>Build targets required for a complete publication.</summary>
        public string[] MissingTargets { get; }
        /// <summary>Server correlation identifier for diagnostics.</summary>
        public string TraceId { get; }
        /// <summary>Delay requested by the server before another attempt.</summary>
        public int RetryAfterSeconds { get; }

        /// <summary>Creates a failure with its HTTP status, service code and optional retry details.</summary>
        public NebulaException(int status, string code, string detail, bool retryable = false,
            string[] missingTargets = null, string traceId = null, int retryAfterSeconds = 0)
            : base(detail)
        {
            Status = status;
            Code = code;
            Retryable = retryable;
            MissingTargets = missingTargets ?? Array.Empty<string>();
            TraceId = traceId;
            RetryAfterSeconds = retryAfterSeconds;
        }
    }

    /// <summary>Transport contract for a single Nebula identity and deployment.</summary>
    public interface INebulaApi
    {
        /// <summary>Normalized HTTPS API endpoint for this identity.</summary>
        string Endpoint { get; }
        /// <summary>Sends an API-relative request and deserializes its response into the requested type.</summary>
        Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
            string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default);
    }

    /// <summary>Adds conditional reads for cached server representations.</summary>
    public interface IConditionalNebulaApi : INebulaApi
    {
        /// <summary>Checks a stored ETag and returns the response only when the representation has changed.</summary>
        Task<(bool NotModified, string ETag, T Value)> GetAsync<T>(string path, string etag, CancellationToken ct);
    }

    /// <summary>One identity per client. Keep credentials in memory and use Unity's main thread.</summary>
    public sealed class NebulaApi : IConditionalNebulaApi
    {
        [Preserve]
        private sealed class Session
        {
            public string SubjectId { get; set; }
            public string AccessToken { get; set; }
            public DateTimeOffset ExpiresAt { get; set; }
            public DateTimeOffset RefreshUntil { get; set; }
        }

        [Preserve]
        private sealed class Problem
        {
            public string Code { get; set; }
            public string Detail { get; set; }
            public string TraceId { get; set; }
            public string[] MissingTargets { get; set; }
            public bool Retryable { get; set; }
        }

        internal TransferPolicy Policy { get; set; } = new TransferPolicy(60, 2, NebulaLogLevel.Off);
        /// <summary>Normalized HTTPS API endpoint for this identity.</summary>
        public string Endpoint { get; }
        internal PlayerIdentity Player { get; private set; }
        // Only a public app key can bootstrap public installations without the network.
        /// <summary>Credential-derived cache scope available only to public App clients.</summary>
        public string PublicCacheScope
        {
            get
            {
                if (_credential == null || !_credential.StartsWith("app_", StringComparison.Ordinal))
                {
                    return null;
                }
                using var sha = System.Security.Cryptography.SHA256.Create();
                return "app:" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(_credential))).Replace("-", "");
            }
        }

        private readonly SemaphoreSlim _renew = new SemaphoreSlim(1);
        private readonly JsonSerializerSettings _settings = new JsonSerializerSettings
        {
            ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy() }
        };
        private string _credential;
        private Session _session;

        /// <summary>Pass the server base URL and a public app key, an Editor-only Publishing key or an active session.</summary>
        public NebulaApi(string endpoint, string credential) : this(endpoint)
        {
            if (string.IsNullOrWhiteSpace(credential))
            {
                throw new ArgumentException("Supply an app key or session.", nameof(credential));
            }
            _credential = credential;
        }

        private NebulaApi(string endpoint) => Endpoint = NormalizeEndpoint(endpoint);

        /// <summary>Bind to one host account. Supply the current raw access token per request.
        /// Keep the random 32-byte cache secret stable in secure storage across token rotations.</summary>
        public static NebulaApi ForPlayer(string endpoint, string subject, byte[] cacheSecret,
            Func<CancellationToken, Task<string>> getBearerAsync)
        {
            var api = new NebulaApi(endpoint);
            api.Player = new PlayerIdentity(api.Endpoint, subject, cacheSecret, getBearerAsync,
                (token, ct) => new NebulaApi(api.Endpoint, token) { Policy = api.Policy }.MeAsync(ct));
            return api;
        }

        /// <summary>Validates an HTTPS deployment URL and appends the API path if needed.</summary>
        public static string NormalizeEndpoint(string endpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.Query != "" || uri.Fragment != "" || uri.UserInfo != "")
            {
                throw new ArgumentException("Expected an HTTPS server URL without credentials or a query string.", nameof(endpoint));
            }
            var root = uri.AbsoluteUri.TrimEnd('/');
            if (System.Text.RegularExpressions.Regex.IsMatch(root, @"/api/v[0-9]+$"))
            {
                throw new ArgumentException("Use the server base URL or the unversioned /api endpoint.", nameof(endpoint));
            }
            return root.EndsWith("/api", StringComparison.Ordinal) ? root : root + "/api";
        }

        /// <summary>Probes the deployment's capabilities without sending credentials.</summary>
        public static async Task CheckConnectionAsync(string endpoint, CancellationToken ct = default)
        {
            var api = new NebulaApi(endpoint) { Policy = new TransferPolicy(10, 0) };
            var capabilities = await api.SendAsync<Newtonsoft.Json.Linq.JObject>("GET", "/capabilities", ct: ct);
            if (!(capabilities["targets"] is Newtonsoft.Json.Linq.JArray))
            {
                throw new InvalidDataException("Server did not return Nebula capabilities.");
            }
        }

        /// <summary>Starts a browser approval flow for the current device.</summary>
        public static async Task<DeviceLogin> BeginDeviceLoginAsync(string endpoint, CancellationToken ct = default)
        {
            var api = new NebulaApi(endpoint);
            var device = await api.SendAsync<DeviceLogin>("POST", "/auth/device", ct: ct);
            device.Bind(api);
            return device;
        }

        /// <summary>Authenticates a user with optional multi-factor verification.</summary>
        public static async Task<NebulaApi> LoginAsync(string endpoint, string email, string password,
            string authenticatorCode = null, CancellationToken ct = default)
        {
            var api = new NebulaApi(endpoint);
            api.Accept(await api.SendAsync<Session>("POST", "/auth/login", new { email, password, authenticatorCode }, ct: ct));
            return api;
        }

        /// <summary>Requests the current identity and its permissions.</summary>
        public Task<IdentityView> MeAsync(CancellationToken ct = default) =>
            SendAsync<IdentityView>("GET", "/me", ct: ct);

        /// <summary>Reads deployment limits and supported targets.</summary>
        public Task<Capabilities> CapabilitiesAsync(CancellationToken ct = default) =>
            SendAsync<Capabilities>("GET", "/capabilities", ct: ct);

        /// <summary>Renews a built-in user session while refresh is still permitted.</summary>
        public async Task RefreshSessionAsync(CancellationToken ct = default)
        {
            if (_session == null)
            {
                throw new InvalidOperationException("Only a signed-in session can renew.");
            }
            var current = _session;
            await _renew.WaitAsync(ct);
            try
            {
                if (_session == current)
                {
                    Accept(await SendAsync<Session>("POST", "/auth/refresh", ct: ct));
                }
            }
            finally
            {
                _renew.Release();
            }
        }

        /// <summary>Sends an API-relative request and deserializes its response into the requested type.</summary>
        public async Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
            string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default)
        {
            var result = await SendCoreAsync<T>(method, path, body, key, ifMatch, uploadFile, progress, null, ct);
            return result.Value;
        }

        /// <summary>Checks a stored ETag and returns the response only when the representation has changed.</summary>
        public Task<(bool NotModified, string ETag, T Value)> GetAsync<T>(string path, string etag, CancellationToken ct) =>
            SendCoreAsync<T>("GET", path, null, null, null, null, null, etag, ct);

        internal byte[] UgcScopeKey()
        {
            if (Player != null)
            {
                return Player.Derive("ugc");
            }
            using var sha = System.Security.Cryptography.SHA256.Create();
            return sha.ComputeHash(Encoding.UTF8.GetBytes("ugc-v1\n" + Endpoint + "\n" + _credential));
        }

        internal async Task CompleteDeviceLoginAsync(string deviceCode, CancellationToken ct) =>
            Accept(await SendAsync<Session>("POST", "/auth/device/token", new { deviceCode }, ct: ct));

        private void Accept(Session session)
        {
            if (string.IsNullOrEmpty(session.SubjectId) || string.IsNullOrEmpty(session.AccessToken) ||
                (_session != null && session.SubjectId != _session.SubjectId))
            {
                throw new InvalidDataException("Invalid Nebula session.");
            }
            _credential = session.AccessToken;
            _session = session;
        }

        private async Task<(bool NotModified, string ETag, T Value)> SendCoreAsync<T>(string method, string path,
            object body, string key, string ifMatch, string uploadFile, IProgress<float> progress, string etag, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(path) || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal) ||
                path.Contains("\\") || !new Uri(Endpoint + path).AbsoluteUri.StartsWith(Endpoint + "/", StringComparison.Ordinal))
            {
                throw new ArgumentException("Expected a relative API path starting with '/'.", nameof(path));
            }
            if (_session != null && path != "/auth/refresh" && _session.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2) &&
                _session.RefreshUntil > _session.ExpiresAt)
            {
                await RefreshSessionAsync(ct);
            }

            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var bearer = Player == null ? _credential : await Player.BearerAsync(ct);
                ct.ThrowIfCancellationRequested();
                using var request = new UnityWebRequest(Endpoint + path, method)
                {
                    redirectLimit = 0,
                    timeout = uploadFile == null ? Policy.Timeout : 1800,
                    downloadHandler = new DownloadHandlerBuffer()
                };
                if (bearer != null)
                {
                    request.SetRequestHeader("Authorization", "Bearer " + bearer);
                }
                if (key != null)
                {
                    request.SetRequestHeader("Idempotency-Key", key);
                }
                if (etag != null)
                {
                    request.SetRequestHeader("If-None-Match", etag);
                }
                if (ifMatch != null)
                {
                    request.SetRequestHeader("If-Match", ifMatch);
                }
                if (uploadFile != null)
                {
                    request.uploadHandler = new UploadHandlerFile(uploadFile) { contentType = "application/zip" };
                }
                else if (body != null)
                {
                    request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body, _settings)))
                    { contentType = "application/json" };
                }

#if UNITY_EDITOR
                Nebula.Shared.LocalDevelopmentCertificate.Apply(request);
#endif
                Policy.Trace($"Sending {method} request.");
                var operation = request.SendWebRequest();
                while (!operation.isDone)
                {
                    if (ct.IsCancellationRequested)
                    {
                        request.Abort();
                        ct.ThrowIfCancellationRequested();
                    }
                    progress?.Report(request.uploadProgress);
                    await Task.Yield();
                }
                ct.ThrowIfCancellationRequested();
                Player?.CheckAccount();
                if (etag != null && request.responseCode == 304)
                {
                    return (true, etag, default);
                }
                if (request.result == UnityWebRequest.Result.Success && request.responseCode >= 200 && request.responseCode < 300)
                {
                    progress?.Report(1f);
                    try
                    {
                        var response = JsonConvert.DeserializeObject<T>(request.downloadHandler.text);
                        if (response is null)
                        {
                            throw new InvalidDataException("Nebula returned an empty response.");
                        }
                        return (false, request.GetResponseHeader("ETag"), response);
                    }
                    catch (JsonException)
                    {
                        throw new InvalidDataException("Nebula returned invalid JSON.");
                    }
                }
                var error = ReadError(request);
                if (error.Status == 401)
                {
                    Player?.Reject(bearer);
                }
                if (!TransferPolicy.SafeRequest(method, path) || !error.Retryable ||
                    !Policy.CanRetry(attempt, error.Status, error.RetryAfterSeconds))
                {
                    throw error;
                }
                request.Dispose();
                await Policy.WaitAsync(attempt, error.RetryAfterSeconds, ct);
            }
        }

        private static NebulaException ReadError(UnityWebRequest request)
        {
            Problem problem = null;
            try
            {
                problem = JsonConvert.DeserializeObject<Problem>(request.downloadHandler.text);
            }
            catch (JsonException)
            {
            }
            var status = (int)request.responseCode;
            int.TryParse(request.GetResponseHeader("Retry-After"), out var delay);
            return new NebulaException(status, problem?.Code ?? (status == 0 ? "networkError" : "httpError"),
                problem?.Detail ?? $"Nebula request failed (HTTP {status}).",
                problem?.Retryable ?? (status == 0 || status == 408 || status == 429 || status >= 500),
                problem?.MissingTargets, problem?.TraceId, Math.Max(0, delay));
        }
    }
}

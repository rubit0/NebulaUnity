using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using UnityEngine.Networking;
using UnityEngine.Scripting;

namespace Nebula.Shared.V2
{
    public enum Channel { Dev, Production }

    [Preserve]
    public sealed class ChannelView
    {
        public string Channel, ReleaseId, ETag;
    }

    [Preserve]
    public sealed class IdentityView
    {
        public string SubjectId, Kind;
        public string[] Permissions, Channels, ContainerIds;
        public bool AllContainers;

        public bool CanPublishTo(string containerId, string permission = "publish")
        {
            if (string.IsNullOrWhiteSpace(containerId) || Permissions == null ||
                Array.IndexOf(Permissions, permission) < 0 || (Kind != "User" && Kind != "Publishing"))
                return false;
            var administrator = Kind == "User" && Array.IndexOf(Permissions, "administrator") >= 0;
            if (permission == "promoteProduction") return administrator;
            if (permission != "publish" && permission != "promoteDev") return false;
            return administrator || AllContainers ||
                (ContainerIds != null && Array.IndexOf(ContainerIds, containerId) >= 0);
        }
    }

    [Preserve]
    public sealed class Capabilities
    {
        public string[] Targets, Channels;
        public long MaxUploadBytes;
        public int MaxPageSize, DownloadLifetimeSeconds;
    }

    public sealed class NebulaException : Exception
    {
        public int Status { get; }
        public string Code { get; }
        public string Detail => Message;
        public bool Retryable { get; }
        public string[] MissingTargets { get; }
        public string TraceId { get; }
        public int RetryAfterSeconds { get; }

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

    public interface INebulaApi
    {
        string Endpoint { get; }
        Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
            string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default);
    }

    public interface IConditionalNebulaApi : INebulaApi
    {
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

        private readonly SemaphoreSlim _renew = new SemaphoreSlim(1);
        private readonly JsonSerializerSettings _settings = new JsonSerializerSettings
        {
            ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy() }
        };
        private string _credential;
        private Session _session;

        public string Endpoint { get; }

        /// <summary>Pass the server base URL and a public app key, an Editor-only Publishing key or an active session.</summary>
        public NebulaApi(string endpoint, string credential) : this(endpoint)
        {
            if (string.IsNullOrWhiteSpace(credential)) throw new ArgumentException("Supply an app key or session.", nameof(credential));
            _credential = credential;
        }

        private NebulaApi(string endpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.Query != "" || uri.Fragment != "" || uri.UserInfo != "")
                throw new ArgumentException("Expected an HTTPS server URL without credentials or a query string.", nameof(endpoint));
            var root = uri.AbsoluteUri.TrimEnd('/');
            Endpoint = root.EndsWith("/api/v2", StringComparison.Ordinal) ? root : root + "/api/v2";
        }

        // Only a public app key can bootstrap public installations without the network.
        public string PublicCacheScope
        {
            get
            {
                if (_credential == null || !_credential.StartsWith("app_", StringComparison.Ordinal)) return null;
                using var sha = System.Security.Cryptography.SHA256.Create();
                return "app:" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(_credential))).Replace("-", "");
            }
        }

        public static async Task<DeviceLogin> BeginDeviceLoginAsync(string endpoint, CancellationToken ct = default)
        {
            var api = new NebulaApi(endpoint);
            var device = await api.SendAsync<DeviceLogin>("POST", "/auth/device", ct: ct);
            device.Bind(api);
            return device;
        }

        internal async Task CompleteDeviceLoginAsync(string deviceCode, CancellationToken ct) =>
            Accept(await SendAsync<Session>("POST", "/auth/device/token", new { deviceCode }, ct: ct));

        public static async Task<NebulaApi> LoginAsync(string endpoint, string email, string password,
            string authenticatorCode = null, CancellationToken ct = default)
        {
            var api = new NebulaApi(endpoint);
            api.Accept(await api.SendAsync<Session>("POST", "/auth/login", new { email, password, authenticatorCode }, ct: ct));
            return api;
        }

        public Task<IdentityView> MeAsync(CancellationToken ct = default) =>
            SendAsync<IdentityView>("GET", "/me", ct: ct);

        public Task<Capabilities> CapabilitiesAsync(CancellationToken ct = default) =>
            SendAsync<Capabilities>("GET", "/capabilities", ct: ct);

        private void Accept(Session session)
        {
            if (string.IsNullOrEmpty(session.SubjectId) || string.IsNullOrEmpty(session.AccessToken) ||
                (_session != null && session.SubjectId != _session.SubjectId))
                throw new InvalidDataException("Invalid Nebula session.");
            _credential = session.AccessToken;
            _session = session;
        }

        public async Task RefreshSessionAsync(CancellationToken ct = default)
        {
            if (_session == null) throw new InvalidOperationException("Only a signed-in session can renew.");
            var current = _session;
            await _renew.WaitAsync(ct);
            try
            {
                if (_session == current) Accept(await SendAsync<Session>("POST", "/auth/refresh", ct: ct));
            }
            finally { _renew.Release(); }
        }

        public async Task<T> SendAsync<T>(string method, string path, object body = null, string key = null,
            string ifMatch = null, string uploadFile = null, IProgress<float> progress = null, CancellationToken ct = default)
        {
            var result = await SendCoreAsync<T>(method, path, body, key, ifMatch, uploadFile, progress, null, ct);
            return result.Value;
        }

        public Task<(bool NotModified, string ETag, T Value)> GetAsync<T>(string path, string etag, CancellationToken ct) =>
            SendCoreAsync<T>("GET", path, null, null, null, null, null, etag, ct);

        private async Task<(bool NotModified, string ETag, T Value)> SendCoreAsync<T>(string method, string path,
            object body, string key, string ifMatch, string uploadFile, IProgress<float> progress, string etag, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(path) || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal) ||
                path.Contains("\\") || !new Uri(Endpoint + path).AbsoluteUri.StartsWith(Endpoint + "/", StringComparison.Ordinal))
                throw new ArgumentException("Expected a relative API path starting with '/'.", nameof(path));
            if (_session != null && path != "/auth/refresh" && _session.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2) &&
                _session.RefreshUntil > _session.ExpiresAt)
                await RefreshSessionAsync(ct);

            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                using var request = new UnityWebRequest(Endpoint + path, method)
                {
                    redirectLimit = 0, timeout = uploadFile == null ? 60 : 1800,
                    downloadHandler = new DownloadHandlerBuffer()
                };
                if (_credential != null) request.SetRequestHeader("Authorization", "Bearer " + _credential);
                if (key != null) request.SetRequestHeader("Idempotency-Key", key);
                if (etag != null) request.SetRequestHeader("If-None-Match", etag);
                if (ifMatch != null) request.SetRequestHeader("If-Match", ifMatch);
                if (uploadFile != null)
                    request.uploadHandler = new UploadHandlerFile(uploadFile) { contentType = "application/zip" };
                else if (body != null)
                    request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body, _settings)))
                        { contentType = "application/json" };

                var operation = request.SendWebRequest();
                while (!operation.isDone)
                {
                    if (ct.IsCancellationRequested) { request.Abort(); ct.ThrowIfCancellationRequested(); }
                    progress?.Report(request.uploadProgress);
                    await Task.Yield();
                }
                ct.ThrowIfCancellationRequested();
                if (etag != null && request.responseCode == 304) return (true, etag, default);
                if (request.result == UnityWebRequest.Result.Success && request.responseCode >= 200 && request.responseCode < 300)
                {
                    progress?.Report(1f);
                    try
                    {
                        var response = JsonConvert.DeserializeObject<T>(request.downloadHandler.text);
                        if (response is null) throw new InvalidDataException("Nebula returned an empty response.");
                        return (false, request.GetResponseHeader("ETag"), response);
                    }
                    catch (JsonException) { throw new InvalidDataException("Nebula returned invalid JSON."); }
                }
                var error = ReadError(request);
                if (method != "GET" || attempt >= 2 || !error.Retryable || error.RetryAfterSeconds > 30) throw error;
                await Task.Delay(Math.Max(error.RetryAfterSeconds * 1000, (300 << attempt) + Math.Abs(Guid.NewGuid().GetHashCode() % 200)), ct);
            }
        }

        private static NebulaException ReadError(UnityWebRequest request)
        {
            Problem problem = null;
            try { problem = JsonConvert.DeserializeObject<Problem>(request.downloadHandler.text); }
            catch (JsonException) { }
            var status = (int)request.responseCode;
            int.TryParse(request.GetResponseHeader("Retry-After"), out var delay);
            return new NebulaException(status, problem?.Code ?? (status == 0 ? "networkError" : "httpError"),
                problem?.Detail ?? $"Nebula request failed (HTTP {status}).",
                problem?.Retryable ?? (status == 0 || status == 429 || status >= 500),
                problem?.MissingTargets, problem?.TraceId, Math.Max(0, delay));
        }
    }
}

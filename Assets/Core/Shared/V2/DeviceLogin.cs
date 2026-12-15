using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine.Scripting;

namespace Nebula.Shared.V2
{
    /// <summary>Display UserCode separately from VerificationUri. Do not persist or log the codes.</summary>
    [Preserve]
    public sealed class DeviceLogin
    {
        [JsonProperty] private string DeviceCode { get; set; }
        [JsonProperty] public string UserCode { get; private set; }
        [JsonProperty] public string VerificationUri { get; private set; }
        [JsonProperty] public DateTimeOffset ExpiresAt { get; private set; }
        [JsonProperty] public int IntervalSeconds { get; private set; }
        private NebulaApi _api;

        internal void Bind(NebulaApi api)
        {
            if (string.IsNullOrWhiteSpace(DeviceCode) || string.IsNullOrWhiteSpace(UserCode) ||
                !Uri.TryCreate(VerificationUri, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.UserInfo != "" || !string.Equals(uri.Authority, new Uri(api.Endpoint).Authority, StringComparison.OrdinalIgnoreCase) ||
                ExpiresAt <= DateTimeOffset.UtcNow || IntervalSeconds < 1)
                throw new InvalidDataException("Invalid device authorization response.");
            _api = api;
        }

        public async Task<NebulaApi> WaitForApprovalAsync(CancellationToken ct = default)
        {
            var api = _api ?? throw new InvalidOperationException("Request another device code.");
            _api = null;
            var seconds = IntervalSeconds;
            try
            {
                while (true)
                {
                    var remaining = ExpiresAt - DateTimeOffset.UtcNow;
                    if (remaining.TotalSeconds <= seconds)
                        throw new NebulaException(410, "expiredCode", "Device code expired. Start sign-in again.");
                    await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
                    try
                    {
                        await api.CompleteDeviceLoginAsync(DeviceCode, ct);
                        return api;
                    }
                    catch (NebulaException ex) when (ex.Status == 400 && ex.Code == "authorizationPending" || ex.Status == 429)
                    {
                        seconds = Math.Max(IntervalSeconds, ex.RetryAfterSeconds);
                    }
                }
            }
            finally { DeviceCode = null; UserCode = null; }
        }
    }
}

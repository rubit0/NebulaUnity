using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine.Scripting;

namespace Nebula.Shared
{
    /// <summary>Display UserCode separately from VerificationUri. Do not persist or log the codes.</summary>
    [Preserve]
    public sealed class DeviceLogin
    {
        [JsonProperty] private string DeviceCode { get; set; }

        /// <summary>Short code the user confirms in the browser.</summary>
        [JsonProperty] public string UserCode { get; private set; }

        /// <summary>Browser destination where the user grants access.</summary>
        [JsonProperty] public string VerificationUri { get; private set; }

        /// <summary>Deadline for completing this sign-in request.</summary>
        [JsonProperty] public DateTimeOffset ExpiresAt { get; private set; }

        /// <summary>Initial delay between approval checks in seconds.</summary>
        [JsonProperty] public int IntervalSeconds { get; private set; }

        private NebulaApi _api;

        /// <summary>Polls this one-time request and returns the approved user session.</summary>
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
                    {
                        throw new NebulaException(410, "expiredCode", "Device code expired. Start sign-in again.");
                    }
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
            finally
            {
                DeviceCode = null;
                UserCode = null;
            }
        }

        internal void Bind(NebulaApi api)
        {
            if (string.IsNullOrWhiteSpace(DeviceCode) || string.IsNullOrWhiteSpace(UserCode) ||
                !Uri.TryCreate(VerificationUri, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.UserInfo != "" || !string.Equals(uri.Authority, new Uri(api.Endpoint).Authority, StringComparison.OrdinalIgnoreCase) ||
                ExpiresAt <= DateTimeOffset.UtcNow || IntervalSeconds < 1)
            {
                throw new InvalidDataException("Invalid device authorization response.");
            }
            _api = api;
        }
    }
}

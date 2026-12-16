using System;
using UnityEngine;

namespace Nebula.Shared
{
    /// <summary>Controls diagnostics for network attempts and retries.</summary>
    public enum NebulaLogLevel
    {
        Off,
        Warnings,
        Verbose
    }

    /// <summary>Runtime defaults shared by content clients and the publishing workspace.</summary>
    [CreateAssetMenu(menuName = "Nebula/Create Settings", fileName = "Nebula Settings")]
    public class NebulaSettings : ScriptableObject
    {
        /// <summary>HTTPS deployment base URL or API endpoint.</summary>
        [field: SerializeField, Tooltip("HTTPS server URL")]
        public string Endpoint { get; set; }

        /// <summary>Extractable App credential for public Production content only.</summary>
        [field: SerializeField, Tooltip("Public Production access only. Extractable from builds. Never enter private credentials.")]
        public string PublicAppKey { get; set; } = "";

        /// <summary>Must match the compatibility ID used to publish bundles for this player.</summary>
        [field: SerializeField, Tooltip("Match the published compatibility ID. Change only when existing bundles become incompatible.")]
        public string ContentCompatibilityVersion { get; set; } = "1";

        /// <summary>Release channel to read. Public App keys require Production.</summary>
        [field: SerializeField]
        public Channel Channel { get; set; } = Channel.Production;

        /// <summary>Disk budget in mebibytes for each content cache scope.</summary>
        [field: SerializeField, Min(1)]
        public int CacheSizeMiB { get; set; } = 1024;

        /// <summary>Maximum number of addresses installed concurrently in a batch.</summary>
        [field: SerializeField, Range(1, 8)]
        public int ConcurrentDownloads { get; set; } = 4;

        /// <summary>API request timeout and bundle transfer inactivity limit in seconds.</summary>
        [field: SerializeField, Tooltip("API request limit and maximum idle time while downloading bundles."), Min(1)]
        public int RequestTimeoutSeconds { get; set; } = 30;

        /// <summary>Maximum additional attempts for transient read failures.</summary>
        [field: SerializeField, Range(0, 6)]
        public int RetryAttempts { get; set; } = 3;

        /// <summary>Diagnostic detail for requests and retries.</summary>
        [field: SerializeField]
        public NebulaLogLevel Logging { get; set; } = NebulaLogLevel.Warnings;

        /// <summary>Rejects unsupported cache, concurrency, timeout and retry settings.</summary>
        public void ValidateLimits()
        {
            if (CacheSizeMiB < 1 || ConcurrentDownloads < 1 || ConcurrentDownloads > 8 ||
                RequestTimeoutSeconds < 1 || RetryAttempts < 0 || RetryAttempts > 6)
            {
                throw new ArgumentException("Invalid Nebula cache, download, timeout or retry limits.");
            }
        }
    }
}

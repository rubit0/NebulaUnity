using System;
using UnityEngine;

namespace Nebula.Shared
{
    public enum NebulaLogLevel { Off, Warnings, Verbose }

    [CreateAssetMenu(menuName = "Nebula/Create Settings", fileName = "Nebula Settings")]
    public class NebulaSettings : ScriptableObject
    {
        [field: SerializeField, Tooltip("HTTPS server URL")]
        public string Endpoint { get; set; }
        [Tooltip("Public Production access only. Extractable from builds. Never enter private credentials.")]
        public string PublicAppKey = "";
        [Tooltip("Match the published compatibility ID. Change only when existing bundles become incompatible.")]
        public string ContentCompatibilityVersion = "1";
        public Channel Channel = Channel.Production;
        [Min(1)] public int CacheSizeMiB = 1024;
        [Range(1, 8)] public int ConcurrentDownloads = 4;
        [Tooltip("API request limit and maximum idle time while downloading bundles.")]
        [Min(1)] public int RequestTimeoutSeconds = 30;
        [Range(0, 6)] public int RetryAttempts = 3;
        public NebulaLogLevel Logging = NebulaLogLevel.Warnings;

        public void ValidateLimits()
        {
            if (CacheSizeMiB < 1 || ConcurrentDownloads < 1 || ConcurrentDownloads > 8 ||
                RequestTimeoutSeconds < 1 || RetryAttempts < 0 || RetryAttempts > 6)
                throw new ArgumentException("Invalid Nebula cache, download, timeout or retry limits.");
        }
    }
}

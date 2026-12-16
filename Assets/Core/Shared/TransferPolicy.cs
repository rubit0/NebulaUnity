using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("NebulaUnity")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Nebula.Tests")]

namespace Nebula.Shared
{
    internal sealed class TransferPolicy
    {
        internal readonly int Timeout, Retries;
        private readonly NebulaLogLevel logging;

        internal TransferPolicy(int timeout = 30, int retries = 3, NebulaLogLevel level = NebulaLogLevel.Warnings)
            => (Timeout, Retries, logging) = (timeout, retries, level);

        internal static bool SafeRequest(string method, string path) =>
            method == "GET" || method == "POST" && (path == "/content/resolve" || path == "/ugc/check" ||
            path.StartsWith("/artifacts/", StringComparison.Ordinal) && path.EndsWith("/download", StringComparison.Ordinal));

        internal bool CanRetry(int attempt, int status, int after) =>
            attempt < Retries && after <= 30 && (status == 0 || status == 408 || status == 429 ||
            status == 500 || status == 502 || status == 503 || status == 504);

        internal Task WaitAsync(int attempt, int after, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var delay = Math.Max(after * 1000, Math.Min(8000, 1000 << attempt)) +
                Math.Abs(Guid.NewGuid().GetHashCode() % 400);
            if (logging != NebulaLogLevel.Off)
            {
                Debug.LogWarning($"[Nebula] Connection interrupted. Retry {attempt + 1}/{Retries} in {delay / 1000f:F1}s.");
            }
            return Task.Delay(delay, ct);
        }

        internal void Trace(string message)
        {
            if (logging == NebulaLogLevel.Verbose)
            {
                Debug.Log("[Nebula] " + message);
            }
        }
    }
}

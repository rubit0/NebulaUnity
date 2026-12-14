using System.Collections.Generic;

namespace Nebula.Runtime
{
    /// <summary>A catalog error stops the sync. Individual download failures leave other downloads eligible.</summary>
    public sealed class SyncResult
    {
        private readonly List<Asset> _downloaded = new();
        private readonly Dictionary<string, string> _failures = new();
        public IReadOnlyList<Asset> Downloaded => _downloaded;
        public IReadOnlyDictionary<string, string> Failures => _failures;
        public string FetchError { get; internal set; }
        public bool IsSuccess => FetchError == null && _failures.Count == 0;

        internal void Record(string id, Shared.API.WebResponse<Asset> result)
        {
            if (result.IsSuccess) _downloaded.Add(result.Content);
            else _failures.Add(id, result.ErrorMessage);
        }
    }
}

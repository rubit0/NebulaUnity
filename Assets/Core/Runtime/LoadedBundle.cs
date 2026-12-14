using System.Collections.Generic;
using System.Threading.Tasks;
using Nebula.Runtime.Misc;
using UnityEngine;

namespace Nebula.Runtime
{
    internal sealed class LoadedBundle
    {
        internal Asset Asset { get; private set; }
        internal AssetBundle Main { get; private set; }
        private readonly List<AssetBundle> _dependencies = new();

        internal static async Task<LoadedBundle> Open(AssetCache cache, Asset asset)
        {
            var result = new LoadedBundle { Asset = asset };
            try
            {
                var names = AssetCache.Dependencies(cache.DirectoryFor(asset.Id), asset.Id);
                foreach (var name in names)
                    result._dependencies.Add(await AssetManagementUtils.LoadFile(cache.BundlePath(asset.Id, name)));
                result.Main = await AssetManagementUtils.LoadFile(cache.BundlePath(asset.Id));
                return result;
            }
            catch
            {
                result.Unload();
                throw;
            }
        }

        internal void Unload()
        {
            if (Main) Main.Unload(true);
            foreach (var bundle in _dependencies)
                if (bundle) bundle.Unload(true);
        }
    }
}

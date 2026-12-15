using Unity.Loading;
using UnityEngine;

namespace Nebula.Shared.V2
{
    /// <summary>
    /// A portable scene reference for applications that don't need a custom ScriptableObject.
    /// Keep the asset lease alive until your application has finished unloading the scene.
    /// </summary>
    [CreateAssetMenu(fileName = "SceneReference", menuName = "Nebula/Scene Reference")]
    public sealed class NebulaSceneReference : ScriptableObject
    {
        public LoadableSceneId Scene;
    }
}

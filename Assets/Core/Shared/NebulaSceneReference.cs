using UnityEngine;

namespace Nebula.Shared
{
    /// <summary>
    /// A portable scene reference for applications that don't need a custom ScriptableObject.
    /// Keep the asset lease alive until your application has finished unloading the scene.
    /// </summary>
    [CreateAssetMenu(fileName = "SceneReference", menuName = "Nebula/Scene Reference")]
    public sealed class NebulaSceneReference : ScriptableObject
    {
        /// <summary>Editor asset identifier used to resolve the scene at build time.</summary>
        [field: SerializeField, HideInInspector]
        public string SceneGuid { get; set; }

        /// <summary>Scene path in the published bundle for the caller's scene transition.</summary>
        [field: SerializeField, HideInInspector]
        public string ScenePath { get; set; }
    }
}

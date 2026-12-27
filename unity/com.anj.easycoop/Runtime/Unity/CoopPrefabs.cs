using System.Collections.Generic;
using UnityEngine;

namespace EasyCoop
{
    /// <summary>
    /// Every prefab with a CoopEntity on it, so any PC can make one by name. The editor keeps it up to date by itself, as
    /// prefabs change and before a build.
    /// </summary>
    public sealed class CoopPrefabs : ScriptableObject
    {
        public const string ResourcePath = "EasyCoop/prefabs";
        public List<CoopEntity> prefabs = new List<CoopEntity>();
    }
}

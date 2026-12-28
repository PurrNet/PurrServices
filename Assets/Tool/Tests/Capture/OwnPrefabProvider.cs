using System.Collections.Generic;
using PurrNet;
using UnityEngine;

public class OwnPrefabProvider : ScriptableObject, IPrefabProvider
{
    [System.Serializable]
    public struct Entry
    {
        public string label;
        public int weight;
        public GameObject prefab;
    }

    public List<Texture> icons = new List<Texture>();
    public List<Transform> members = new List<Transform>();
    public Entry[] entries = new Entry[0];

    public IEnumerable<PrefabData> allPrefabs => new PrefabData[0];

    public bool TryGetPrefabData(int prefabId, out PrefabData prefabData)
    {
        prefabData = default;
        return false;
    }

    public bool TryGetPrefabData(GameObject prefab, out PrefabData prefabData)
    {
        prefabData = default;
        return false;
    }

    public void AddRuntimePrefab(string uniqueName, GameObject prefab, bool pooled = false, int warmup = 5)
    {
    }

    public void Refresh()
    {
    }
}

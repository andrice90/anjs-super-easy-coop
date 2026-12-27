using EasyCoop;
using UnityEngine;

namespace OrbRushSample
{
    /// <summary>
    /// A complete real-time co-op game in three scripts. Put this one on an empty object in an empty scene and press Play: it makes
    /// the arena and the prefabs in code. A real project makes its prefabs in the editor, and needs neither of those parts.
    /// </summary>
    public sealed class OrbRush : MonoBehaviour
    {
        const float Half = 12f;
        CoopEntity orbs, chasers;
        int left;

        void Awake()
        {
            var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            floor.transform.localScale = Vector3.one * Half / 5f;
            var camera = Camera.main != null ? Camera.main.gameObject : new GameObject("Camera", typeof(Camera)) { tag = "MainCamera" };
            camera.transform.rotation = Quaternion.Euler(60f, 0f, 0f);
            camera.AddComponent<CoopCamera>();
            if (FindObjectOfType<Light>() == null) new GameObject("Sun", typeof(Light)) { transform = { rotation = Quaternion.Euler(50f, 30f, 0f) } }.GetComponent<Light>().type = LightType.Directional;

            Prefab("OrbPlayer", PrimitiveType.Capsule, Color.white, typeof(OrbPlayer), typeof(CoopHealth));
            orbs = Prefab("Orb", PrimitiveType.Sphere, Color.yellow);
            orbs.syncTransform = false;
            chasers = Prefab("Chaser", PrimitiveType.Cube, Color.black, typeof(OrbChaser));
        }

        CoopEntity Prefab(string name, PrimitiveType shape, Color color, params System.Type[] scripts)
        {
            var go = GameObject.CreatePrimitive(shape);
            go.SetActive(false); // a prefab: nothing on it wakes up until it's spawned
            go.name = name;
            go.transform.SetParent(transform);
            Destroy(go.GetComponent<Collider>());
            go.GetComponent<Renderer>().material.color = color;
            var entity = go.AddComponent<CoopEntity>();
            foreach (var s in scripts)
            {
                var c = (Behaviour)go.AddComponent(s);
                if (s != typeof(CoopHealth)) entity.ownerOnly.Add(c);
            }
            if (name == "OrbPlayer") entity.tinted.Add(go.GetComponent<Renderer>());
            Coop.Manager.View.AddPrefab(entity);
            return entity;
        }

        void OnEnable()
        {
            Coop.GameReady += Begin;
            Coop.PlayerEntered += Enter;
        }

        void OnDisable()
        {
            Coop.GameReady -= Begin;
            Coop.PlayerEntered -= Enter;
        }

        static Vector3 Anywhere() => new Vector3(Random.Range(-Half, Half), 0.5f, Random.Range(-Half, Half)); // host only, so no seed to share

        void Begin()
        {
            if (!Coop.IsHost) return;
            left = Mathf.RoundToInt(12 * Coop.Scale("orbs"));
            for (int i = 0; i < left; i++) Coop.Spawn(orbs, Anywhere(), Quaternion.identity);
            for (int i = 0; i < Mathf.RoundToInt(2 * Coop.Scale("chasers")); i++) Coop.Spawn(chasers, new Vector3(i % 2 == 0 ? Half : -Half, 0.5f, Half), Quaternion.identity);
        }

        void Enter(Seat seat)
        {
            if (!Coop.IsHost || Coop.PlayerOf(seat) != null) return; // the config's playerPrefab may have done it
            Coop.Spawn("OrbPlayer", new Vector3(seat.Id % 4 * 1.5f - 2f, 1f, -4f), Quaternion.identity, seat);
        }

        void Update()
        {
            if (!Coop.IsHost || !Coop.Running) return;
            foreach (var seat in Coop.Players)
            {
                var player = Coop.PlayerOf(seat);
                if (player == null) continue;
                foreach (var e in new System.Collections.Generic.List<CoopEntity>(Coop.Entities))
                {
                    if (e.Thing.Kind != "Orb" || (e.transform.position - player.transform.position).sqrMagnitude > 1.5f) continue;
                    Coop.Despawn(e);
                    if (--left <= 0) { Coop.Session.EndGame("ALL ORBS FOUND!"); return; }
                }
            }
        }
    }
}

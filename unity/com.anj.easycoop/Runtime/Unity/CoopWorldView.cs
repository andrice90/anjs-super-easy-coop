using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace EasyCoop
{
    /// <summary>Makes a GameObject for each thing in the session's world, and takes it away again.</summary>
    public sealed class CoopWorldView
    {
        const string ScenePrefix = "scene:";
        readonly CoopManager manager;
        readonly List<CoopEntity> all = new List<CoopEntity>();
        struct Placed { public CoopEntity Entity; public Vector3 At; public Quaternion Turned; }
        /// <summary>What the scene came with. Switched off rather than destroyed when it goes, so a replay in the same scene has it back.</summary>
        readonly Dictionary<string, Placed> placed = new Dictionary<string, Placed>();
        Dictionary<string, CoopEntity> prefabs;
        bool held = true;

        CoopEntity[] copy;
        /// <summary>A copy, made again only when something came or went: asking for a hit in a loop may take a thing away.</summary>
        public IReadOnlyList<CoopEntity> All => copy ?? (copy = all.ToArray());

        internal CoopWorldView(CoopManager manager)
        {
            this.manager = manager;
            var world = manager.Session.World;
            world.Spawned += t => { if (!held) Make(t); };
            world.Despawned += Remove;
            world.Teleported += t => { if (t.Tag is CoopEntity e && e != null) e.SnapTo(t.Pose); };
        }

        /// <summary>No scene to put things in yet.</summary>
        internal void Hold() => held = true;

        /// <summary>The scene is up. The host shares what's placed in it; other PCs hide theirs until they hear it's still there.</summary>
        internal void Bind()
        {
            held = false;
            Tidy();
            foreach (string key in new List<string>(placed.Keys))
            {
                var p = placed[key];
                if (p.Entity == null) { placed.Remove(key); continue; } // its scene is gone
                p.Entity.Detach();
                p.Entity.transform.SetPositionAndRotation(p.At, p.Turned);
                p.Entity.gameObject.SetActive(manager.Session.IsHost);
            }
            foreach (var e in Find())
            {
                if (e.Thing != null || Known(e)) continue;
                placed[ScenePrefix + PathOf(e.transform)] = new Placed { Entity = e, At = e.transform.position, Turned = e.transform.rotation };
                if (!manager.Session.IsHost) e.gameObject.SetActive(false);
            }
            foreach (var t in new List<CoopThing>(manager.Session.World.Things)) if (!(t.Tag is CoopEntity made) || made == null) Make(t);
            if (!manager.Session.IsHost) return;
            var keys = new List<string>(placed.Keys);
            keys.Sort(string.CompareOrdinal);
            foreach (string key in keys)
                if (placed[key].Entity.Thing == null) manager.Session.World.Spawn(key, CoopEntity.ToPose(placed[key].At, placed[key].Turned));
        }

        static CoopEntity[] Find()
        {
#if UNITY_2022_2_OR_NEWER
            return Object.FindObjectsByType<CoopEntity>(FindObjectsSortMode.None);
#else
            return Object.FindObjectsOfType<CoopEntity>();
#endif
        }

        bool Known(CoopEntity e)
        {
            foreach (var p in placed.Values) if (p.Entity == e) return true;
            return false;
        }

        /// <summary>The same for the same object on every PC: its name and which one of that name it is, all the way up.</summary>
        static string PathOf(Transform t)
        {
            var b = new StringBuilder(t.gameObject.scene.name);
            var parts = new List<string>();
            for (; t != null; t = t.parent) parts.Add(t.name + "#" + Nth(t));
            for (int i = parts.Count - 1; i >= 0; i--) b.Append('/').Append(parts[i]);
            return b.ToString();
        }

        /// <summary>Counted among those of the same name only, so an extra object made in code on one PC doesn't shift the rest.</summary>
        static int Nth(Transform t)
        {
            int n = 0;
            if (t.parent != null)
            {
                foreach (Transform c in t.parent) { if (c == t) break; if (c.name == t.name) n++; }
                return n;
            }
            foreach (var root in t.gameObject.scene.GetRootGameObjects()) { if (root == t.gameObject) break; if (root.name == t.name) n++; }
            return n;
        }

        void Make(CoopThing t)
        {
            CoopEntity e;
            if (t.Kind.StartsWith(ScenePrefix, System.StringComparison.Ordinal))
            {
                e = placed.TryGetValue(t.Kind, out var p) ? p.Entity : null;
                if (e == null) { CoopLog.Error("This PC's scene has no " + t.Kind + ". Are both builds the same?"); return; }
            }
            else
            {
                var prefab = Prefab(t.Kind);
                if (prefab == null) { CoopLog.Error("There's no prefab named \"" + t.Kind + "\" with a CoopEntity on it (menu: Easy Co-op/Collect Prefabs)."); return; }
                e = Object.Instantiate(prefab, new Vector3(t.Pose.X, t.Pose.Y, t.Pose.Z), new Quaternion(t.Pose.Qx, t.Pose.Qy, t.Pose.Qz, t.Pose.Qw));
                e.name = t.Kind;
            }
            e.gameObject.SetActive(true); // before it's attached, so Awake has run
            e.Attach(t);
            if (!t.Mine && e.syncTransform) e.SnapTo(t.Pose);
            all.Add(e);
            copy = null;
            e.RaiseSpawned();
        }

        void Remove(CoopThing t)
        {
            var e = t.Tag as CoopEntity;
            t.Tag = null;
            if (e == null) return;
            all.Remove(e);
            copy = null;
            if (t.Kind.StartsWith(ScenePrefix, System.StringComparison.Ordinal))
            {
                e.gameObject.SetActive(false);
                e.Detach();
            }
            else Object.Destroy(e.gameObject);
        }

        internal void Clear()
        {
            held = true;
            Tidy();
        }

        internal void Update() => Tidy();
        void Tidy() { if (all.RemoveAll(e => e == null) > 0) copy = null; }

        public CoopEntity EntityOf(CoopThing t) => t.Tag as CoopEntity;

        public CoopEntity PlayerOf(Seat s)
        {
            string kind = manager.Session.Config.PlayerPrefab;
            CoopEntity first = null;
            foreach (var e in all)
            {
                if (e == null || e.Thing == null || e.Thing.Seat != s.Id) continue;
                if (e.Thing.Kind == kind) return e;
                if (first == null) first = e; // no prefab named in the config: the first thing they were given
            }
            return first;
        }

        CoopEntity Prefab(string name)
        {
            if (prefabs == null)
            {
                prefabs = new Dictionary<string, CoopEntity>();
                var list = Resources.Load<CoopPrefabs>(CoopPrefabs.ResourcePath);
                if (list != null) foreach (var p in list.prefabs) if (p != null) prefabs[p.name] = p;
            }
            return prefabs.TryGetValue(name, out var found) ? found : null;
        }

        /// <summary>A prefab made in code (as the samples do). Every PC must add it before the game starts.</summary>
        public void AddPrefab(CoopEntity prefab)
        {
            Prefab("");
            prefabs[prefab.name] = prefab;
        }
    }
}

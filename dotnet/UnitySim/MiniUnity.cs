// Just enough of UnityEngine to run the kit's scripts: objects, components and their messages in the right order, scenes,
// coroutines and time. No physics, no drawing.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine.SceneManagement;

namespace UnityEngine
{
    [AttributeUsage(AttributeTargets.All, AllowMultiple = true)] public class TooltipAttribute : Attribute { public TooltipAttribute(string s) { } }
    public class DisallowMultipleComponent : Attribute { }
    public class RequireComponent : Attribute { public readonly Type T; public RequireComponent(Type t) { T = t; } }
    public class DefaultExecutionOrder : Attribute { public readonly int Order; public DefaultExecutionOrder(int o) { Order = o; } }
    public enum RuntimeInitializeLoadType { AfterSceneLoad, BeforeSceneLoad, SubsystemRegistration }
    public class RuntimeInitializeOnLoadMethodAttribute : Attribute { public readonly RuntimeInitializeLoadType When; public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType w) { When = w; } }
    public enum RuntimePlatform { WindowsPlayer, WebGLPlayer }
    public enum PrimitiveType { Plane, Capsule, Sphere, Cube }
    public enum LightType { Directional }
    public enum RigidbodyType2D { Dynamic, Kinematic }
    public enum AnimatorControllerParameterType { Float, Int, Bool, Trigger }
    public enum SendMessageOptions { DontRequireReceiver }
    public enum FontStyle { Bold }
    public enum TextAnchor { MiddleCenter, MiddleLeft, UpperCenter }
    public enum TextureFormat { RGB24 }
    public enum FilterMode { Point }
    public enum TextureWrapMode { Clamp }

    public struct Vector2
    {
        public float x, y;
        public Vector2(float x, float y) { this.x = x; this.y = y; }
        public static Vector2 zero => default;
        public float magnitude => MathF.Sqrt(sqrMagnitude);
        public float sqrMagnitude => x * x + y * y;
        public void Normalize() { float m = magnitude; if (m > 0) { x /= m; y /= m; } }
        public static Vector2 operator -(Vector2 a, Vector2 b) => new Vector2(a.x - b.x, a.y - b.y);
        public static Vector2 operator *(Vector2 a, float f) => new Vector2(a.x * f, a.y * f);
        public static implicit operator Vector2(Vector3 v) => new Vector2(v.x, v.y);
    }

    public struct Vector2Int { public int x, y; public Vector2Int(int x, int y) { this.x = x; this.y = y; } }

    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public static Vector3 one => new Vector3(1, 1, 1);
        public static Vector3 right => new Vector3(1, 0, 0);
        public static Vector3 forward => new Vector3(0, 0, 1);
        public static Vector3 positiveInfinity => one * float.PositiveInfinity;
        public static Vector3 negativeInfinity => one * float.NegativeInfinity;
        public float sqrMagnitude => x * x + y * y + z * z;
        public float magnitude => MathF.Sqrt(sqrMagnitude);
        public Vector3 normalized { get { float m = magnitude; return m > 1e-5f ? this / m : default; } }
        public static Vector3 operator +(Vector3 a, Vector3 b) => new Vector3(a.x + b.x, a.y + b.y, a.z + b.z);
        public static Vector3 operator -(Vector3 a, Vector3 b) => new Vector3(a.x - b.x, a.y - b.y, a.z - b.z);
        public static Vector3 operator *(Vector3 a, float f) => new Vector3(a.x * f, a.y * f, a.z * f);
        public static Vector3 operator /(Vector3 a, float f) => new Vector3(a.x / f, a.y / f, a.z / f);
        public static Vector3 Min(Vector3 a, Vector3 b) => new Vector3(MathF.Min(a.x, b.x), MathF.Min(a.y, b.y), MathF.Min(a.z, b.z));
        public static Vector3 Max(Vector3 a, Vector3 b) => new Vector3(MathF.Max(a.x, b.x), MathF.Max(a.y, b.y), MathF.Max(a.z, b.z));
        public static Vector3 MoveTowards(Vector3 a, Vector3 b, float d) { var w = b - a; return w.magnitude <= d ? b : a + w.normalized * d; }
        public static Vector3 SmoothDamp(Vector3 a, Vector3 b, ref Vector3 v, float t) => a + (b - a) * MathF.Min(1, Time.deltaTime / t * 2);
        public override string ToString() => $"({x:0.##}, {y:0.##}, {z:0.##})";
    }

    public struct Quaternion
    {
        public float x, y, z, w;
        public Quaternion(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public static Quaternion identity => new Quaternion(0, 0, 0, 1);
        public static Quaternion Inverse(Quaternion q) => new Quaternion(-q.x, -q.y, -q.z, q.w);
        public static Quaternion Euler(float x, float y, float z)
        {
            var q = System.Numerics.Quaternion.CreateFromYawPitchRoll(y * Mathf.Deg2Rad, x * Mathf.Deg2Rad, z * Mathf.Deg2Rad);
            return new Quaternion(q.X, q.Y, q.Z, q.W);
        }
        public static Vector3 operator *(Quaternion q, Vector3 v)
        {
            var r = System.Numerics.Vector3.Transform(new System.Numerics.Vector3(v.x, v.y, v.z), new System.Numerics.Quaternion(q.x, q.y, q.z, q.w));
            return new Vector3(r.X, r.Y, r.Z);
        }
    }

    public struct Color
    {
        public float r, g, b, a;
        public Color(float r, float g, float b, float a = 1) { this.r = r; this.g = g; this.b = b; this.a = a; }
        public static Color white => new Color(1, 1, 1); public static Color black => new Color(0, 0, 0); public static Color yellow => new Color(1, 1, 0);
        public static Color green => new Color(0, 1, 0); public static Color cyan => new Color(0, 1, 1);
    }

    public static class ColorUtility
    {
        public static bool TryParseHtmlString(string s, out Color c)
        {
            int v = Convert.ToInt32(s.Substring(1), 16);
            c = new Color((v >> 16) / 255f, (v >> 8 & 255) / 255f, (v & 255) / 255f);
            return true;
        }
    }

    public struct Rect
    {
        public float x, y, width, height;
        public Rect(float x, float y, float w, float h) { this.x = x; this.y = y; width = w; height = h; }
        public bool Contains(Vector2 p) => p.x >= x && p.x < x + width && p.y >= y && p.y < y + height;
        public Vector2 center => new Vector2(x + width / 2, y + height / 2);
    }

    public struct Matrix4x4 { public static Matrix4x4 Scale(Vector3 v) => default; }

    public static class Mathf
    {
        public const float Deg2Rad = MathF.PI / 180f;
        public static float Max(float a, float b) => MathF.Max(a, b); public static float Min(float a, float b) => MathF.Min(a, b);
        public static int Max(int a, int b) => Math.Max(a, b); public static int Min(int a, int b) => Math.Min(a, b);
        public static float Clamp(float v, float a, float b) => Math.Clamp(v, a, b); public static int Clamp(int v, int a, int b) => Math.Clamp(v, a, b);
        public static float Tan(float v) => MathF.Tan(v); public static float Sqrt(float v) => MathF.Sqrt(v);
        public static int RoundToInt(float v) => (int)MathF.Round(v); public static int CeilToInt(float v) => (int)MathF.Ceiling(v);
        public static float SmoothDamp(float a, float b, ref float v, float t) => a + (b - a) * MathF.Min(1, Time.deltaTime / t * 2);
    }

    public static class Random
    {
        static readonly System.Random r = new System.Random(3);
        public static float Range(float a, float b) => a + (b - a) * (float)r.NextDouble();
    }

    public static class Time
    {
        internal static double Now = 100, Game;
        internal const double Step = 1 / 60.0;
        public static float timeScale = 1f;
        public static float deltaTime => (float)Step * timeScale;
        public static float unscaledTime => (float)Now;
        public static float realtimeSinceStartup => (float)Now;
        public static double realtimeSinceStartupAsDouble => Now;
        public static int frameCount;
    }

    public static class Debug
    {
        public static readonly List<string> Errors = new List<string>();
        public static void Log(string s) { }
        public static void LogWarning(string s) { }
        public static void LogError(string s) { Errors.Add(s); Console.WriteLine("    error: " + s); }
    }

    public static class Application { public static bool runInBackground; public static string streamingAssetsPath = ""; public static RuntimePlatform platform = RuntimePlatform.WindowsPlayer; }
    public static class Screen { public static int width = 1280, height = 720; }
    public static class SystemInfo { public static string deviceName = "SIM"; }
    public static class PlayerPrefs
    {
        static readonly Dictionary<string, string> all = new Dictionary<string, string>();
        public static string GetString(string k, string f) => all.TryGetValue(k, out var v) ? v : f;
        public static void SetString(string k, string v) => all[k] = v;
    }

    public static class Resources
    {
        public static readonly Dictionary<string, Object> All = new Dictionary<string, Object>();
        public static T Load<T>(string path) where T : Object => All.TryGetValue(path, out var o) ? (T)o : null;
    }

    public class Object
    {
        internal bool Dead;
        public virtual string name { get; set; } = "";
        public static bool operator ==(Object a, Object b) => (a is null || a.Dead) ? (b is null || b.Dead) : ReferenceEquals(a, b);
        public static bool operator !=(Object a, Object b) => !(a == b);

        public static void Destroy(Object o) { if (o != null) Engine.Doomed.Add(o); }
        public static void DestroyImmediate(Object o) => Engine.Kill(o);
        public static void DontDestroyOnLoad(GameObject g) => g.Kept = true;
        public static T[] FindObjectsOfType<T>() where T : Component => Engine.All.Where(g => !g.Dead && g.activeInHierarchy).SelectMany(g => g.Parts).OfType<T>().ToArray();
        public static T FindObjectOfType<T>() where T : Component => FindObjectsOfType<T>().FirstOrDefault();
        public static GameObject Instantiate(GameObject g, Transform parent) => Engine.Clone(g, parent);
        public static T Instantiate<T>(T c, Vector3 at, Quaternion turned) where T : Component
        {
            var g = Engine.Clone(c.gameObject, null, at, turned);
            return g.GetComponent<T>();
        }
    }

    public class ScriptableObject : Object { }
    public class TextAsset : Object { public string text; }
    public class Material : Object { public Color color; }
    public class Texture : Object { }
    public class Texture2D : Texture
    {
        public static Texture2D whiteTexture => null;
        public FilterMode filterMode; public TextureWrapMode wrapMode;
        public Texture2D(int w, int h, TextureFormat f, bool m) { }
        public void SetPixel(int x, int y, Color c) { }
        public void Apply() { }
    }

    public class Component : Object
    {
        public GameObject gameObject { get; internal set; }
        public Transform transform => gameObject.transform;
        public override string name { get => gameObject.name; set => gameObject.name = value; }
        public string tag { get => gameObject.tag; set => gameObject.tag = value; }
        public T GetComponent<T>() => gameObject.GetComponent<T>();
        public bool TryGetComponent<T>(out T c) { c = GetComponent<T>(); return c != null; }
        public T GetComponentInChildren<T>() => GetComponent<T>();
        public void SendMessage(string m, object v, SendMessageOptions o) { foreach (var p in gameObject.Parts) p.GetType().GetMethod(m, Engine.Any)?.Invoke(p, new[] { v }); }
    }

    public class Transform : Component, IEnumerable
    {
        public Vector3 position, localScale = Vector3.one;
        public Quaternion rotation = Quaternion.identity;
        public Vector3 forward => rotation * Vector3.forward;
        public Vector3 right => rotation * Vector3.right;
        public Transform parent { get; private set; }
        internal readonly List<Transform> Children = new List<Transform>();
        public void SetParent(Transform p) { parent?.Children.Remove(this); parent = p; p?.Children.Add(this); }
        public void SetPositionAndRotation(Vector3 p, Quaternion r) { position = p; rotation = r; }
        public IEnumerator GetEnumerator() => Children.GetEnumerator();
    }

    public class Behaviour : Component
    {
        bool on = true;
        internal bool Awoken, Started, Live;
        public bool enabled { get => on; set { on = value; Engine.Refresh(this); } }
        public bool isActiveAndEnabled => on && gameObject.activeInHierarchy;
    }

    public class MonoBehaviour : Behaviour
    {
        internal readonly List<Stack<IEnumerator>> Routines = new List<Stack<IEnumerator>>();
        public void StartCoroutine(IEnumerator e) { var s = new Stack<IEnumerator>(); s.Push(e); Routines.Add(s); Engine.Advance(this, s); }
        public void StopAllCoroutines() => Routines.Clear();
    }

    public class YieldInstruction { internal Func<bool> Done = () => true; }
    public class AsyncOperation : YieldInstruction { }
    public class WaitForSecondsRealtime : YieldInstruction { public WaitForSecondsRealtime(float s) { double end = Time.Now + s; Done = () => Time.Now >= end; } }

    public class Renderer : Component { public Material material = new Material(); }
    public class Collider : Component { }
    public class AudioListener : Behaviour { }
    public class Light : Behaviour { public LightType type; }
    public class Rigidbody : Component { public bool isKinematic; public Vector3 position; public Quaternion rotation; }
    public class Rigidbody2D : Component { public RigidbodyType2D bodyType; public Vector2 position; }
    public class CharacterController : Collider { public bool enabled = true; }
    public class AnimatorControllerParameter { public string name; public int nameHash => name.GetHashCode(); public AnimatorControllerParameterType type; }
    public class Animator : Behaviour
    {
        public AnimatorControllerParameter[] parameters = new AnimatorControllerParameter[0];
        public readonly Dictionary<int, float> Values = new Dictionary<int, float>();
        public float GetFloat(int h) => Values.TryGetValue(h, out float v) ? v : 0; public int GetInteger(int h) => (int)GetFloat(h); public bool GetBool(int h) => GetFloat(h) > 0;
        public void SetFloat(int h, float v) => Values[h] = v; public void SetInteger(int h, int v) => Values[h] = v; public void SetBool(int h, bool v) => Values[h] = v ? 1 : 0;
    }

    public class Camera : Behaviour
    {
        public static Camera main => Object.FindObjectsOfType<Camera>().FirstOrDefault(c => c.tag == "MainCamera");
        public bool orthographic; public float orthographicSize = 5, fieldOfView = 60, aspect = 16f / 9f; public Rect rect = new Rect(0, 0, 1, 1);
        public Vector3 WorldToScreenPoint(Vector3 p) => new Vector3(640 + p.x * 20, 360 + p.z * 20, 10);
    }

    public class GameObject : Object
    {
        internal readonly List<Component> Parts = new List<Component>();
        internal bool Kept;
        bool on = true;
        public string tag = "Untagged";
        public Scene scene { get; internal set; } = SceneManager.Active;
        public Transform transform { get; }
        public bool activeSelf => on;
        public bool activeInHierarchy { get { for (var t = transform; t != null; t = t.parent) if (!t.gameObject.on) return false; return true; } }

        public GameObject(string name = "", params Type[] parts)
        {
            this.name = name;
            transform = new Transform { gameObject = this };
            Parts.Add(transform);
            Engine.All.Add(this);
            foreach (var p in parts) AddComponent(p);
        }

        public static GameObject CreatePrimitive(PrimitiveType t) => new GameObject(t.ToString(), typeof(Renderer), typeof(Collider));

        public T AddComponent<T>() where T : Component => (T)AddComponent(typeof(T));
        public Component AddComponent(Type t)
        {
            foreach (RequireComponent r in t.GetCustomAttributes(typeof(RequireComponent), true)) if (!Parts.Any(p => r.T.IsInstanceOfType(p))) AddComponent(r.T);
            var c = (Component)Activator.CreateInstance(t, true);
            c.gameObject = this;
            Parts.Add(c);
            if (c is Behaviour b) Engine.Refresh(b);
            return c;
        }

        public T GetComponent<T>() => Parts.Where(p => !p.Dead).OfType<T>().FirstOrDefault();
        public bool TryGetComponent<T>(out T c) { c = GetComponent<T>(); return c != null; }
        public void SetActive(bool v) { if (on == v) return; on = v; Engine.RefreshTree(this); }
    }

    // ---------- The loop ----------

    public static class Engine
    {
        internal const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        internal static readonly List<GameObject> All = new List<GameObject>();
        internal static readonly List<Object> Doomed = new List<Object>();

        internal static void Call(Component c, string message)
        {
            for (var t = c.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
            {
                var m = t.GetMethod(message, Any | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (m == null) continue;
                try { m.Invoke(c, null); }
                catch (TargetInvocationException e) { Debug.LogError(c.GetType().Name + "." + message + ": " + e.InnerException); }
                return;
            }
        }

        internal static void Refresh(Behaviour b)
        {
            if (b.Dead) return;
            if (!b.Awoken && b.gameObject.activeInHierarchy) { b.Awoken = true; Call(b, "Awake"); }
            bool live = b.Awoken && b.isActiveAndEnabled;
            if (live == b.Live) return;
            b.Live = live;
            Call(b, live ? "OnEnable" : "OnDisable");
        }

        internal static void RefreshTree(GameObject g)
        {
            foreach (var p in g.Parts.ToArray()) if (p is Behaviour b) Refresh(b);
            foreach (var c in g.transform.Children.ToArray()) RefreshTree(c.gameObject);
        }

        internal static void Kill(Object o)
        {
            if (o is null || o.Dead) return;
            if (o is GameObject g)
            {
                foreach (var c in g.transform.Children.ToArray()) Kill(c.gameObject);
                foreach (var p in g.Parts.ToArray()) Kill(p);
                g.transform.SetParent(null);
                All.Remove(g);
            }
            else if (o is Component c)
            {
                if (c is Behaviour b) { if (b.Live) { b.Live = false; Call(b, "OnDisable"); } if (b.Awoken) Call(b, "OnDestroy"); }
                if (!(c is Transform)) c.gameObject.Parts.Remove(c);
            }
            o.Dead = true;
        }

        /// <summary>Copies public fields, with references inside the object turned to the copy's own parts, as Unity does.</summary>
        internal static GameObject Clone(GameObject g, Transform parent, Vector3? at = null, Quaternion? turned = null)
        {
            var copy = new GameObject(g.name + "(Clone)") { tag = g.tag };
            bool on = g.activeSelf;
            copy.SetActive(false);
            copy.transform.SetParent(parent);
            copy.transform.SetPositionAndRotation(at ?? g.transform.position, turned ?? g.transform.rotation);
            copy.transform.localScale = g.transform.localScale;
            var parts = g.Parts.Skip(1).ToList();
            foreach (var p in parts) copy.AddComponent(p.GetType());
            for (int i = 0; i < parts.Count; i++)
                foreach (var f in parts[i].GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
                    f.SetValue(copy.Parts[i + 1], Turn(f.GetValue(parts[i]), g, copy));
            for (int i = 0; i < parts.Count; i++) if (parts[i] is Behaviour b) ((Behaviour)copy.Parts[i + 1]).enabled = b.enabled;
            if (on) copy.SetActive(true);
            return copy;
        }

        static object Turn(object v, GameObject from, GameObject to)
        {
            if (v is Component c && c.gameObject == from) return to.Parts[from.Parts.IndexOf(c)];
            if (v is Array a && a.Rank == 1)
            {
                var copy = Array.CreateInstance(a.GetType().GetElementType(), a.Length);
                for (int i = 0; i < a.Length; i++) copy.SetValue(Turn(a.GetValue(i), from, to), i);
                return copy;
            }
            if (v is IList l)
            {
                var copy = (IList)Activator.CreateInstance(v.GetType());
                foreach (var x in l) copy.Add(Turn(x, from, to));
                return copy;
            }
            return v;
        }

        internal static void Advance(MonoBehaviour owner, Stack<IEnumerator> s)
        {
            while (s.Count > 0)
            {
                if (s.Peek().Current is YieldInstruction y && !y.Done()) return;
                bool more;
                try { more = s.Peek().MoveNext(); }
                catch (Exception e) { Debug.LogError(owner.GetType().Name + " coroutine: " + e); owner.Routines.Remove(s); return; }
                if (more) return;
                s.Pop();
            }
            owner.Routines.Remove(s);
        }

        static IEnumerable<Behaviour> Live() => All.SelectMany(g => g.Parts).OfType<Behaviour>().Where(b => b.Live)
            .OrderBy(b => ((DefaultExecutionOrder)Attribute.GetCustomAttribute(b.GetType(), typeof(DefaultExecutionOrder)))?.Order ?? 0).ToList();

        public static void Frame()
        {
            Time.Now += Time.Step;
            Time.frameCount++;
            foreach (var b in Live()) if (!b.Dead && b.Live && !b.Started) { b.Started = true; Call(b, "Start"); }
            foreach (var b in Live()) if (!b.Dead && b.Live && b.Started) Call(b, "Update");
            foreach (var b in Live()) if (b is MonoBehaviour m) foreach (var s in m.Routines.ToArray()) if (m.Routines.Contains(s)) Advance(m, s);
            foreach (var b in Live()) if (!b.Dead && b.Live && b.Started) Call(b, "LateUpdate");
            foreach (var b in Live()) if (!b.Dead && b.Live && b.Started) Call(b, "OnGUI");
            foreach (var o in Doomed.ToArray()) Kill(o);
            Doomed.Clear();
            SceneManager.Work();
            InputSystem.InputSystem.EndFrame();
        }

        /// <summary>As pressing Play does.</summary>
        public static void Boot(string scene)
        {
            foreach (var when in new[] { RuntimeInitializeLoadType.SubsystemRegistration, RuntimeInitializeLoadType.BeforeSceneLoad, RuntimeInitializeLoadType.AfterSceneLoad })
            {
                foreach (var t in typeof(Engine).Assembly.GetTypes())
                    foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                        if (m.GetCustomAttribute<RuntimeInitializeOnLoadMethodAttribute>()?.When == when) m.Invoke(null, null);
                if (when == RuntimeInitializeLoadType.BeforeSceneLoad) SceneManager.Open(scene);
            }
        }

        public static void Quit()
        {
            foreach (var g in All.ToArray()) Kill(g);
            All.Clear();
            Doomed.Clear();
            Time.timeScale = 1f;
            Debug.Errors.Clear();
        }
    }

    // ---------- Drawing that isn't ----------

    public class GUIStyleState { public Texture2D background; }
    public class GUIStyle { public int fontSize; public FontStyle fontStyle; public TextAnchor alignment; public bool wordWrap; public GUIStyleState normal; public GUIStyle() { } public GUIStyle(GUIStyle s) { } }
    public class GUISkin { public GUIStyle label = new GUIStyle(), button = new GUIStyle(); }
    public static class GUI
    {
        public static readonly List<(Rect at, string text)> Seen = new List<(Rect, string)>();
        public static GUISkin skin = new GUISkin();
        public static Color color, backgroundColor; public static bool enabled; public static int depth; public static Matrix4x4 matrix;
        public static void Label(Rect r, string s, GUIStyle g) => Seen.Add((r, s));
        public static void DrawTexture(Rect r, Texture t) { }
    }
    public static class Gizmos { public static Color color; public static void DrawWireSphere(Vector3 p, float r) { } public static void DrawRay(Vector3 p, Vector3 d) { } }
}

namespace UnityEngine.SceneManagement
{
    public struct Scene { internal int Id; public string name { get; internal set; } public bool isLoaded => SceneManager.Active.Id == Id && !SceneManager.Unloading;
        public GameObject[] GetRootGameObjects() { int id = Id; return Engine.All.Where(g => !g.Dead && !g.Kept && g.transform.parent == null && g.scene.Id == id).ToArray(); } }

    public static class SceneManager
    {
        /// <summary>What each scene has in it.</summary>
        public static readonly Dictionary<string, Action> Scenes = new Dictionary<string, Action>();
        internal static Scene Active;
        internal static bool Unloading;
        static (string scene, double at, bool done) loading;
        static int ids;
        /// <summary>A slow disk.</summary>
        public static double LoadSeconds = 0.1;

        public static AsyncOperation LoadSceneAsync(string scene)
        {
            if (!Scenes.ContainsKey(scene)) throw new Exception("no scene " + scene);
            int mine = ++ids;
            loading = (scene, Time.Now + LoadSeconds, false);
            return new AsyncOperation { Done = () => Active.Id == mine };
        }

        internal static void Work()
        {
            if (loading.scene == null || Time.Now < loading.at) return;
            string scene = loading.scene;
            loading = default;
            Open(scene, ids);
        }

        public static void Open(string scene) => Open(scene, ++ids);

        static void Open(string scene, int id)
        {
            Unloading = true;
            foreach (var g in Engine.All.ToArray()) if (!g.Dead && !g.Kept && g.transform.parent == null) Engine.Kill(g);
            Unloading = false;
            Active = new Scene { Id = id, name = scene };
            Scenes[scene]();
        }
    }
}

namespace UnityEngine.InputSystem.Controls
{
    public class InputControl<T> { public T Value; public T ReadValue() => Value; }
    public class ButtonControl : InputControl<float>
    {
        public bool isPressed { get; internal set; }
        public bool wasPressedThisFrame { get; internal set; }
        /// <summary>Held from now until Release.</summary>
        public void Press() { isPressed = wasPressedThisFrame = true; InputSystem.Fresh.Add(this); }
        /// <summary>Down and up again inside one frame.</summary>
        public void Tap() { wasPressedThisFrame = true; InputSystem.Fresh.Add(this); }
        public void Release() => isPressed = false;
    }
    public class DpadControl : InputControl<Vector2> { public ButtonControl up = new ButtonControl(), down = new ButtonControl(), left = new ButtonControl(), right = new ButtonControl(); }
}

namespace UnityEngine.InputSystem
{
    using Controls;
    public enum InputDeviceChange { Added, Removed, Disconnected, Reconnected }
    public enum Key { Digit1 = 41 }
    public class InputDevice { static int ids; public int deviceId { get; } = ++ids; }

    public static class InputSystem
    {
        internal static readonly List<ButtonControl> Fresh = new List<ButtonControl>();
        public static event Action<InputDevice, InputDeviceChange> onDeviceChange;
        public static void Raise(InputDevice d, InputDeviceChange c) => onDeviceChange?.Invoke(d, c);
        internal static void EndFrame() { foreach (var b in Fresh) b.wasPressedThisFrame = false; Fresh.Clear(); if (Pointer.current != null) Pointer.current.delta.Value = default; }
    }

    public class Pointer : InputDevice
    {
        public static Pointer current;
        public InputControl<Vector2> delta = new InputControl<Vector2>(), position = new InputControl<Vector2>();
        public ButtonControl press = new ButtonControl();
    }

    public class Mouse : Pointer
    {
        public new static Mouse current;
        public ButtonControl leftButton => press;
        public ButtonControl rightButton = new ButtonControl();
    }

    public class Keyboard : InputDevice
    {
        public static Keyboard current;
        public event Action<char> onTextInput;
        public void Type(string s) { foreach (char c in s) onTextInput?.Invoke(c); }
        readonly ButtonControl[] digits = Enumerable.Range(0, 200).Select(_ => new ButtonControl()).ToArray();
        public ButtonControl this[Key k] => digits[(int)k];
        public ButtonControl wKey = new ButtonControl(), aKey = new ButtonControl(), sKey = new ButtonControl(), dKey = new ButtonControl(), eKey = new ButtonControl(), fKey = new ButtonControl(), qKey = new ButtonControl(),
            spaceKey = new ButtonControl(), leftCtrlKey = new ButtonControl(), leftShiftKey = new ButtonControl(), rightShiftKey = new ButtonControl(), rightCtrlKey = new ButtonControl(), enterKey = new ButtonControl(), numpadEnterKey = new ButtonControl(),
            tabKey = new ButtonControl(), escapeKey = new ButtonControl(), backspaceKey = new ButtonControl(), leftArrowKey = new ButtonControl(), rightArrowKey = new ButtonControl(), upArrowKey = new ButtonControl(),
            downArrowKey = new ButtonControl(), slashKey = new ButtonControl(), periodKey = new ButtonControl();
    }

    public class Gamepad : InputDevice
    {
        public static readonly List<Gamepad> all = new List<Gamepad>();
        public static Gamepad current => all.LastOrDefault();
        public InputControl<Vector2> leftStick = new InputControl<Vector2>(), rightStick = new InputControl<Vector2>();
        public DpadControl dpad = new DpadControl();
        public ButtonControl buttonSouth = new ButtonControl(), buttonEast = new ButtonControl(), buttonWest = new ButtonControl(), buttonNorth = new ButtonControl(), leftShoulder = new ButtonControl(), rightShoulder = new ButtonControl(),
            leftTrigger = new ButtonControl(), rightTrigger = new ButtonControl(), startButton = new ButtonControl(), selectButton = new ButtonControl();
        public float Shaking;
        public void SetMotorSpeeds(float a, float b) => Shaking = a;
    }
}

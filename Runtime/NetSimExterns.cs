using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRC.Udon.Common.Delegates;
using VRC.Udon.Common.Interfaces;

namespace ClientSimNet
{
    /// <summary>
    /// Udon externs that must act in the running client's world: physics queries ask that world's physics scene,
    /// VRCInstantiate spawns into that world. Swapped in the wrapper's extern table, like isLocal.
    /// </summary>
    public partial class NetSim
    {
        readonly List<(Dictionary<string, UdonExternDelegate> table, string key, UdonExternDelegate orig)> _externs =
            new List<(Dictionary<string, UdonExternDelegate>, string, UdonExternDelegate)>();
        readonly HashSet<GameObject> _yourSpawns = new HashSet<GameObject>();

        Dictionary<string, UdonExternDelegate> ExternTable(string module)
        {
            var wrapper = _um.GetWrapper();
            var mod = wrapper.GetType().GetMethod("GetWrapperModuleByName").Invoke(wrapper, new object[] { module });
            var lazy = mod.GetType().GetField("_functionDelegates", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(mod);
            return (Dictionary<string, UdonExternDelegate>)lazy.GetType().GetProperty("Value").GetValue(lazy);
        }

        void SwapExterns(string module, Func<string, bool> which, Func<string, UdonExternDelegate, UdonExternDelegate> wrap)
        {
            try
            {
                var table = ExternTable(module);
                foreach (var key in table.Keys.Where(which).ToArray())
                {
                    var orig = table[key];
                    table[key] = wrap(key, orig);
                    _externs.Add((table, key, orig));
                }
            }
            catch (Exception e)
            {
                AddLog(LogType.Warning, $"Couldn't patch {module} externs (SDK changed?): remote worlds use your side for them. {e.Message}");
            }
        }

        void PatchExterns(bool on)
        {
            if (!on)
            {
                foreach (var (table, key, orig) in _externs) table[key] = orig;
                _externs.Clear();
                return;
            }
            SwapExterns("UnityEnginePhysics", k => Query.Parse(k) != null, (key, orig) =>
            {
                var q = Query.Parse(key);
                return (heap, a) => { if (QueryScene(out var ps)) q.Run(ps, heap, a); else orig(heap, a); };
            });
            SwapExterns("VRCInstantiate", k => k.StartsWith("__Instantiate__"), (key, orig) => (heap, a) =>
            {
                orig(heap, a);
                PlaceSpawn(heap.GetHeapVariable(a[a.Length - 1]) as GameObject);
            });
        }

        /// <summary>The physics scene of the client running this code, when it isn't the default one.</summary>
        bool QueryScene(out PhysicsScene ps)
        {
            var w = Ctx;
            Scene s = default;
            if (w != null && w != _possessed) s = w.Scene;          // their world steps its own physics scene
            else if (w == null && _possessed != null) s = _yourHold; // you, while your world waits aside
            ps = s.IsValid() ? s.GetPhysicsScene() : default;
            return s.IsValid();
        }

        /// <summary>VRCInstantiate puts the clone in the active scene (yours): move it into the spawning client's world.</summary>
        void PlaceSpawn(GameObject go)
        {
            if (!go || go.transform.parent) return;
            var all = go.GetComponentsInChildren<Transform>(true).Select(t => t.gameObject).ToList();
            var w = Ctx;
            if (w != null) { go.transform.SetParent(w.Root.transform, true); w.Vis.Add(all); }
            else
            {
                _yourSpawns.Add(go); // goes aside with your world while you control someone
                _mainVis?.Add(all);
                if (_possessed != null && _yourHold.IsValid()) SceneManager.MoveGameObjectToScene(go, _yourHold);
            }
            ApplyView();
        }

        /// <summary>One Physics query extern mapped onto PhysicsScene. Arguments are read by type, in order.</summary>
        internal class Query
        {
            enum Shape { Ray, Line, Sphere, Capsule, Box }
            enum Kind { Cast, Overlap, Check }
            Shape _shape; Kind _kind; string[] _args; string _ret;

            public static Query Parse(string key)
            {
                // __Name__T1_T2__Ret (no-arg externs are __Name__Ret)
                var parts = key.Split(new[] { "__" }, StringSplitOptions.None);
                if (parts.Length != 4 || parts[0] != "") return null;
                var q = new Query { _args = parts[2].Split('_'), _ret = parts[3] };
                string n = parts[1];
                if (n.StartsWith("Raycast")) q._shape = Shape.Ray;
                else if (n == "Linecast") q._shape = Shape.Line;
                else if (n.StartsWith("SphereCast") || n.StartsWith("OverlapSphere") || n == "CheckSphere") q._shape = Shape.Sphere;
                else if (n.StartsWith("CapsuleCast") || n.StartsWith("OverlapCapsule") || n == "CheckCapsule") q._shape = Shape.Capsule;
                else if (n.StartsWith("BoxCast") || n.StartsWith("OverlapBox") || n == "CheckBox") q._shape = Shape.Box;
                else return null;
                q._kind = n.StartsWith("Overlap") ? Kind.Overlap : n.StartsWith("Check") ? Kind.Check : Kind.Cast;
                return q;
            }

            const int Max = 256; // ponytail: *All / Overlap returns at most 256 hits; raise if a world needs more

            public void Run(PhysicsScene ps, IUdonHeap heap, Span<uint> a)
            {
                var v = new List<Vector3>(); var f = new List<float>();
                Quaternion rot = Quaternion.identity; int? mask = null; var qti = QueryTriggerInteraction.UseGlobal;
                int hitRef = -1; RaycastHit[] hits = null; Collider[] cols = null;
                for (int i = 0; i < _args.Length; i++)
                    switch (_args[i])
                    {
                        case "UnityEngineVector3": v.Add(heap.GetHeapVariable<Vector3>(a[i])); break;
                        case "UnityEngineRay": var r = heap.GetHeapVariable<Ray>(a[i]); v.Add(r.origin); v.Add(r.direction); break;
                        case "SystemSingle": f.Add(heap.GetHeapVariable<float>(a[i])); break;
                        case "UnityEngineQuaternion": rot = heap.GetHeapVariable<Quaternion>(a[i]); break;
                        case "SystemInt32": mask = heap.GetHeapVariable<int>(a[i]); break;
                        case "UnityEngineQueryTriggerInteraction": qti = heap.GetHeapVariable<QueryTriggerInteraction>(a[i]); break;
                        case "UnityEngineRaycastHitRef": hitRef = i; break;
                        case "UnityEngineRaycastHitArray": hits = heap.GetHeapVariable<RaycastHit[]>(a[i]); break;
                        case "UnityEngineColliderArray": cols = heap.GetHeapVariable<Collider[]>(a[i]); break;
                    }
                // Unity's defaults: casts and Check* hit DefaultRaycastLayers, Overlap* hits AllLayers
                int m = mask ?? (_kind == Kind.Overlap ? Physics.AllLayers : Physics.DefaultRaycastLayers);
                uint ret = a[a.Length - 1];

                if (_kind != Kind.Cast)
                {
                    var buf = cols ?? new Collider[_kind == Kind.Check ? 1 : Max];
                    int n = _shape == Shape.Sphere ? ps.OverlapSphere(v[0], f[0], buf, m, qti)
                          : _shape == Shape.Capsule ? ps.OverlapCapsule(v[0], v[1], f[0], buf, m, qti)
                          : ps.OverlapBox(v[0], v[1], buf, rot, m, qti);
                    if (_kind == Kind.Check) heap.SetHeapVariable(ret, n > 0);
                    else if (cols != null) heap.SetHeapVariable(ret, n);
                    else heap.SetHeapVariable(ret, buf.Take(n).ToArray());
                    return;
                }

                Vector3 origin = v[0], dir; float radius = 0, dist; Vector3 p2 = default;
                int fi = 0;
                switch (_shape)
                {
                    case Shape.Line: dir = v[1] - v[0]; dist = dir.magnitude; break;
                    case Shape.Ray: dir = v[1]; dist = f.Count > fi ? f[fi] : float.PositiveInfinity; break;
                    case Shape.Sphere: radius = f[fi++]; dir = v[1]; dist = f.Count > fi ? f[fi] : float.PositiveInfinity; break;
                    case Shape.Capsule: p2 = v[1]; radius = f[fi++]; dir = v[2]; dist = f.Count > fi ? f[fi] : float.PositiveInfinity; break;
                    default: p2 = v[1]; dir = v[2]; dist = f.Count > fi ? f[fi] : float.PositiveInfinity; break; // box: p2 = half extents
                }

                if (_ret == "SystemBoolean")
                {
                    RaycastHit hit;
                    bool ok = _shape == Shape.Sphere ? ps.SphereCast(origin, radius, dir, out hit, dist, m, qti)
                            : _shape == Shape.Capsule ? ps.CapsuleCast(origin, p2, radius, dir, out hit, dist, m, qti)
                            : _shape == Shape.Box ? ps.BoxCast(origin, p2, dir, out hit, rot, dist, m, qti)
                            : ps.Raycast(origin, _shape == Shape.Line ? dir.normalized : dir, out hit, dist, m, qti);
                    if (hitRef >= 0) heap.SetHeapVariable(a[hitRef], hit);
                    heap.SetHeapVariable(ret, ok);
                    return;
                }
                var into = hits ?? new RaycastHit[Max];
                int count = _shape == Shape.Sphere ? ps.SphereCast(origin, radius, dir, into, dist, m, qti)
                          : _shape == Shape.Capsule ? ps.CapsuleCast(origin, p2, radius, dir, into, dist, m, qti)
                          : _shape == Shape.Box ? ps.BoxCast(origin, p2, dir, into, rot, dist, m, qti)
                          : ps.Raycast(origin, dir, into, dist, m, qti);
                if (hits != null) heap.SetHeapVariable(ret, count);
                else heap.SetHeapVariable(ret, into.Take(count).ToArray());
            }
        }
    }
}

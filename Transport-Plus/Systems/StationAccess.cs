using System;
using System.Collections.Generic;
using System.Diagnostics;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TransportPlus.Systems
{
    /// <summary>
    /// İstasyon çıkışları ve yürüme yolları (SKYLENS Atlas'taki metro girişi tespitinden esinlenir, kendi uygulamamız).
    ///
    /// Oyunda metro istasyonunun kendi binası yer üstündeki ilk girişidir (A). Oyuncu ayrıca "Subway Entrance" binaları
    /// koyup bunları yaya yollarıyla (çoğu zaman yer altı yaya tüneliyle) istasyona bağlar: bunlar B, C, ... çıkışlarıdır.
    /// Yaya ağı (PathwayData'lı yollar + istasyon ve giriş binalarının kendi alt ağları) bir çizge olarak kurulur;
    /// istasyondan her girişe ve aktarma çiftlerinde bir istasyondan ötekine en kısa yürüme yolu bulunur.
    /// Yolun yarıdan fazlası yer altındaysa "tünel" sayılır.
    /// </summary>
    internal sealed class StationAccess
    {
        public sealed class Exit
        {
            public string Letter;
            public float3 Pos;
            public float Meters;
            public bool Connected;
            public List<float3> Path;
        }

        public sealed class Walk
        {
            public List<float3> Path;
            public float Meters;
            public bool Tunnel;
        }

        private struct Arc { public Entity Edge, To; public float Len; public bool Under; }

        private readonly EntityManager m_EM;
        private readonly PrefabSystem m_Prefabs;
        private readonly Dictionary<Entity, List<Arc>> m_Graph = new Dictionary<Entity, List<Arc>>();
        private readonly Dictionary<Entity, float3> m_NodePos = new Dictionary<Entity, float3>();
        private readonly Dictionary<Entity, Entity> m_NodeOwner = new Dictionary<Entity, Entity>();   // düğüm → en üstteki bina
        private readonly List<KeyValuePair<Entity, float3>> m_Entrances = new List<KeyValuePair<Entity, float3>>();
        private readonly Dictionary<Entity, bool> m_EntrancePrefab = new Dictionary<Entity, bool>();
        private readonly Dictionary<int, List<Entity>> m_Cells = new Dictionary<int, List<Entity>>();
        private const float kCell = 64f;

        public bool Ready { get; private set; }

        public StationAccess(EntityManager em)
        {
            m_EM = em;
            m_Prefabs = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<PrefabSystem>();
        }

        // ---------------------------------------------------------------- çizge

        /// <summary>Yaya ağını ve giriş binalarını okur. stationBuildings: haritadaki istasyon binaları (alt ağları da sayılır).</summary>
        public void Build(HashSet<Entity> stationBuildings)
        {
            var sw = Stopwatch.StartNew();
            FindEntrances();
            var special = new HashSet<Entity>(stationBuildings);
            foreach (KeyValuePair<Entity, float3> e in m_Entrances) special.Add(e.Key);

            EntityQuery q = m_EM.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
            NativeArray<Entity> edges = q.ToEntityArray(Allocator.Temp);
            int used = 0;
            try
            {
                var pathPrefab = new Dictionary<Entity, bool>();
                foreach (Entity e in edges)
                {
                    Entity prefab = m_EM.GetComponentData<PrefabRef>(e).m_Prefab;
                    if (!pathPrefab.TryGetValue(prefab, out bool isPath)) pathPrefab[prefab] = isPath = m_EM.HasComponent<PathwayData>(prefab);
                    Entity top = Top(e);
                    if (!isPath && !(top != Entity.Null && special.Contains(top))) continue;
                    Edge ed = m_EM.GetComponentData<Edge>(e);
                    Curve c = m_EM.GetComponentData<Curve>(e);
                    bool under = m_EM.HasComponent<Elevation>(e) && math.cmax(m_EM.GetComponentData<Elevation>(e).m_Elevation) < -2f;
                    if (!under && m_EM.HasComponent<Elevation>(ed.m_Start) && m_EM.HasComponent<Elevation>(ed.m_End))
                        under = math.cmax(m_EM.GetComponentData<Elevation>(ed.m_Start).m_Elevation) < -2f && math.cmax(m_EM.GetComponentData<Elevation>(ed.m_End).m_Elevation) < -2f;
                    float len = math.max(0.5f, c.m_Length);
                    AddNode(ed.m_Start, c.m_Bezier.a, top);
                    AddNode(ed.m_End, c.m_Bezier.d, top);
                    Link(ed.m_Start, new Arc { Edge = e, To = ed.m_End, Len = len, Under = under });
                    Link(ed.m_End, new Arc { Edge = e, To = ed.m_Start, Len = len, Under = under });
                    used++;
                }
            }
            finally { edges.Dispose(); q.Dispose(); }
            Ready = true;
            Mod.log.Info($"Station access: {used} walkway edges, {m_NodePos.Count} nodes, {m_Entrances.Count} entrance buildings ({sw.ElapsedMilliseconds} ms)");
        }

        private void AddNode(Entity n, float3 p, Entity edgeTop)
        {
            if (m_NodePos.ContainsKey(n)) return;
            if (m_EM.HasComponent<Node>(n)) p = m_EM.GetComponentData<Node>(n).m_Position;
            m_NodePos[n] = p;
            Entity top = Top(n);
            m_NodeOwner[n] = top != Entity.Null ? top : edgeTop;
            int key = CellKey(p.xz);
            if (!m_Cells.TryGetValue(key, out List<Entity> list)) m_Cells[key] = list = new List<Entity>();
            list.Add(n);
        }

        private void Link(Entity n, Arc a)
        {
            if (!m_Graph.TryGetValue(n, out List<Arc> list)) m_Graph[n] = list = new List<Arc>();
            list.Add(a);
        }

        private static int CellKey(float2 p) => ((int)math.floor(p.x / kCell) * 73856093) ^ ((int)math.floor(p.y / kCell) * 19349663);

        /// <summary>Varlığın en üstteki sahibi (bina). Sahibi yoksa Entity.Null.</summary>
        private Entity Top(Entity e)
        {
            Entity cur = e, top = Entity.Null;
            for (int i = 0; i < 8 && m_EM.HasComponent<Owner>(cur); i++)
            {
                cur = m_EM.GetComponentData<Owner>(cur).m_Owner;
                if (cur == Entity.Null) break;
                top = cur;
            }
            return top;
        }

        /// <summary>Adında "entrance" geçen binalar (vanilla "SubwayStationEntrance" ve mod girişleri).</summary>
        private void FindEntrances()
        {
            m_Entrances.Clear();
            if (m_Prefabs == null) return;
            EntityQuery q = m_EM.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Buildings.Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Game.Objects.Transform>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
            NativeArray<Entity> all = q.ToEntityArray(Allocator.Temp);
            NativeArray<PrefabRef> refs = q.ToComponentDataArray<PrefabRef>(Allocator.Temp);
            try
            {
                for (int i = 0; i < all.Length; i++)
                {
                    Entity prefab = refs[i].m_Prefab;
                    if (!m_EntrancePrefab.TryGetValue(prefab, out bool yes))
                    {
                        yes = false;
                        try
                        {
                            if (m_Prefabs.TryGetPrefab(prefab, out PrefabBase pb) && pb != null)
                            {
                                string n = pb.name.ToLowerInvariant();
                                yes = n.Contains("entrance") && (n.Contains("subway") || n.Contains("metro") || n.Contains("station") || n.Contains("train"));
                            }
                        }
                        catch (Exception) { }
                        m_EntrancePrefab[prefab] = yes;
                    }
                    if (yes) m_Entrances.Add(new KeyValuePair<Entity, float3>(all[i], m_EM.GetComponentData<Game.Objects.Transform>(all[i]).m_Position));
                }
            }
            finally { all.Dispose(); refs.Dispose(); q.Dispose(); }
        }

        // ---------------------------------------------------------------- arama

        /// <summary>Bir binanın çizgedeki düğümleri: binanın kendi alt ağı, yoksa çevresindeki yaya düğümleri.</summary>
        private List<Entity> NodesOf(Entity building, float3 pos, float radius)
        {
            var own = new List<Entity>();
            var near = new List<Entity>();
            int r = (int)math.ceil(radius / kCell);
            int cx = (int)math.floor(pos.x / kCell), cz = (int)math.floor(pos.z / kCell);
            for (int dx = -r; dx <= r; dx++)
                for (int dz = -r; dz <= r; dz++)
                {
                    int key = ((cx + dx) * 73856093) ^ ((cz + dz) * 19349663);
                    if (!m_Cells.TryGetValue(key, out List<Entity> list)) continue;
                    foreach (Entity n in list)
                    {
                        if (building != Entity.Null && m_NodeOwner.TryGetValue(n, out Entity o) && o == building) own.Add(n);
                        else if (math.distance(m_NodePos[n].xz, pos.xz) <= radius) near.Add(n);
                    }
                }
            return own.Count > 0 ? own : near;
        }

        /// <summary>Kaynak düğümlerden en kısa yollar (Dijkstra, maxLen'e kadar).</summary>
        private void Search(List<Entity> sources, float maxLen, Dictionary<Entity, float> dist, Dictionary<Entity, Arc> prev, Dictionary<Entity, Entity> prevNode)
        {
            var open = new SortedSet<(float, int, Entity)>();
            int seq = 0;
            foreach (Entity s in sources) { dist[s] = 0f; open.Add((0f, seq++, s)); }
            while (open.Count > 0)
            {
                var top = open.Min;
                open.Remove(top);
                float d = top.Item1;
                Entity n = top.Item3;
                if (d > dist[n] + 1e-3f) continue;
                if (!m_Graph.TryGetValue(n, out List<Arc> arcs)) continue;
                foreach (Arc a in arcs)
                {
                    float nd = d + a.Len;
                    if (nd > maxLen) continue;
                    if (dist.TryGetValue(a.To, out float old) && old <= nd) continue;
                    dist[a.To] = nd;
                    prev[a.To] = a;
                    prevNode[a.To] = n;
                    open.Add((nd, seq++, a.To));
                }
            }
        }

        private List<float3> Trace(Entity end, Dictionary<Entity, Arc> prev, Dictionary<Entity, Entity> prevNode, out float under, out float total)
        {
            var pts = new List<float3>();
            under = total = 0f;
            Entity n = end;
            var guard = 0;
            pts.Add(m_NodePos[n]);
            while (prev.TryGetValue(n, out Arc a) && guard++ < 4000)
            {
                Entity from = prevNode[n];
                // kenarın eğrisini yürüme yönünde örnekle
                Bezier4x3 c = m_EM.GetComponentData<Curve>(a.Edge).m_Bezier;
                bool fwd = math.distancesq(c.d.xz, m_NodePos[n].xz) <= math.distancesq(c.a.xz, m_NodePos[n].xz);
                for (int k = 3; k >= 1; k--)
                {
                    float t = k / 4f;
                    pts.Add(MathUtils.Position(c, fwd ? t : 1f - t));
                }
                pts.Add(m_NodePos[from]);
                total += a.Len;
                if (a.Under) under += a.Len;
                n = from;
            }
            pts.Reverse();
            return pts;
        }

        // ---------------------------------------------------------------- dışa

        /// <summary>
        /// İstasyonun çıkışları: A istasyon binasının kendisi; B, C, ... yaya ağıyla bağlı giriş binaları (en yakından uzağa).
        /// Ağla bağlı olmayan ama 150 m içindeki ve en yakın istasyonu bu olan girişler "bağlı değil" olarak eklenir.
        /// </summary>
        public List<Exit> Exits(Entity building, float3 pos, Func<float3, float> nearestOtherStation)
        {
            var list = new List<Exit> { new Exit { Letter = "A", Pos = pos, Meters = 0f, Connected = true } };
            if (!Ready || m_Entrances.Count == 0) return list;
            var cand = new List<KeyValuePair<Entity, float3>>();
            foreach (KeyValuePair<Entity, float3> e in m_Entrances)
                if (math.distance(e.Value.xz, pos.xz) <= 900f) cand.Add(e);
            if (cand.Count == 0) return list;

            var dist = new Dictionary<Entity, float>();
            var prev = new Dictionary<Entity, Arc>();
            var prevNode = new Dictionary<Entity, Entity>();
            List<Entity> src = NodesOf(building, pos, 70f);
            if (src.Count > 0) Search(src, 1500f, dist, prev, prevNode);

            var found = new List<Exit>();
            foreach (KeyValuePair<Entity, float3> e in cand)
            {
                List<Entity> nodes = NodesOf(e.Key, e.Value, 30f);
                Entity best = Entity.Null; float bd = float.MaxValue;
                foreach (Entity n in nodes) if (dist.TryGetValue(n, out float d) && d < bd) { bd = d; best = n; }
                if (best != Entity.Null)
                {
                    List<float3> path = Trace(best, prev, prevNode, out _, out _);
                    // aynı giriş başka bir istasyona daha yakınsa onundur
                    if (nearestOtherStation != null && nearestOtherStation(e.Value) + 1f < math.distance(e.Value.xz, pos.xz) && bd > 400f) continue;
                    found.Add(new Exit { Pos = e.Value, Meters = bd, Connected = true, Path = path });
                }
                else if (math.distance(e.Value.xz, pos.xz) <= 150f && (nearestOtherStation == null || nearestOtherStation(e.Value) >= math.distance(e.Value.xz, pos.xz)))
                    found.Add(new Exit { Pos = e.Value, Meters = math.distance(e.Value.xz, pos.xz), Connected = false });
            }
            found.Sort((a, b) => a.Connected != b.Connected ? (a.Connected ? -1 : 1) : a.Meters.CompareTo(b.Meters));
            for (int i = 0; i < found.Count && i < 12; i++)
            {
                found[i].Letter = ((char)('B' + i)).ToString();
                list.Add(found[i]);
            }
            return list;
        }

        /// <summary>İki istasyon arasındaki yürüme yolu (aktarma). Bulunamazsa null.</summary>
        public Walk Between(Entity a, float3 pa, Entity b, float3 pb)
        {
            if (!Ready) return null;
            List<Entity> src = NodesOf(a, pa, 70f), dst = NodesOf(b, pb, 70f);
            if (src.Count == 0 || dst.Count == 0) return null;
            var dist = new Dictionary<Entity, float>();
            var prev = new Dictionary<Entity, Arc>();
            var prevNode = new Dictionary<Entity, Entity>();
            float straight = math.distance(pa.xz, pb.xz);
            Search(src, straight * 2.5f + 300f, dist, prev, prevNode);
            Entity best = Entity.Null; float bd = float.MaxValue;
            foreach (Entity n in dst) if (dist.TryGetValue(n, out float d) && d < bd) { bd = d; best = n; }
            if (best == Entity.Null) return null;
            List<float3> path = Trace(best, prev, prevNode, out float under, out float total);
            if (path.Count < 2) return null;
            return new Walk { Path = path, Meters = bd, Tunnel = total > 1f && under / total > 0.5f };
        }

        /// <summary>İstasyonun yer altı yaya ağının derinliği (m, eksi). Tünel aracı bu yükseklikten başlar. Bilinmiyorsa 0.</summary>
        public float Depth(Entity building, float3 pos)
        {
            float best = 0f;
            foreach (Entity n in NodesOf(building, pos, 70f))
                if (m_EM.HasComponent<Elevation>(n))
                {
                    float e = math.cmin(m_EM.GetComponentData<Elevation>(n).m_Elevation);
                    if (e < best) best = e;
                }
            return best;
        }
    }
}

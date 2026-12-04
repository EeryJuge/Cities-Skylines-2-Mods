using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Colossal.Mathematics;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Routes;
using Game.UI;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TransportPlus.Systems
{
    /// <summary>
    /// Oyundaki yolcu hatlarını (metro, tren, tramvay, vapur, otobüs) okuyup arayüzün beklediği JSON'a çevirir.
    /// Export: şematik ağ haritası { city, stations[], lines[], transfers[], water[], diag }.
    /// ExportRoutes: rota sekmesi { city, lines[] (durak sırası + güzergâh), roads[], water[] }.
    /// </summary>
    internal sealed class TransitExporter
    {
        private sealed class Station
        {
            public string Id;
            public string Name;
            public float3 Pos;
            public bool Outside;
            /// <summary>Ad oyuncunun verdiği ad mı (değiştirilmez) yoksa caddeden mi geldi</summary>
            public bool Custom;
            /// <summary>Adın geldiği caddenin (aggregate) varlığı; aynı adlı duraklar ayırt edilirken kullanılır</summary>
            public Entity Street;
            /// <summary>İstasyonun binası (yol kenarı duraklarında durağın kendisi)</summary>
            public Entity Building;
            /// <summary>Metro / tren istasyonlarında çıkışlar (A = istasyonun kendisi) ve yer altı derinliği</summary>
            public List<StationAccess.Exit> Exits;
            public float Depth;
        }

        /// <summary>Şehirdeki çizim için son dışa aktarmanın yürüme yolları: çıkış yolları (0), tünel aktarma (1), sokaktan aktarma (2).</summary>
        public readonly List<KeyValuePair<int, List<float3>>> Walks = new List<KeyValuePair<int, List<float3>>>();
        /// <summary>Çıkış noktaları (şehirde küçük halka).</summary>
        public readonly List<float3> ExitPoints = new List<float3>();

        /// <summary>Bir hattın durağa bağlı yol noktası ve o durak.</summary>
        private struct StopRef
        {
            public Entity Waypoint, Stop;
            /// <summary>Yol noktasının hattın RouteWaypoint dizisindeki sırası (güzergâh parçalarını bulmak için)</summary>
            public int Index;
        }

        /// <summary>Kaç hat bulundu, kaçı neden gösterilmedi. Arayüz bunu lejantın altında yazar; hata bildirimlerinde işe yarar.</summary>
        private sealed class Diag
        {
            public int Routes, Cargo, Other, FewStops, FerryOff;
            public readonly Dictionary<string, int> Shown = new Dictionary<string, int>();

            public void Count(string type)
            {
                int n;
                Shown.TryGetValue(type, out n);
                Shown[type] = n + 1;
            }

            public string ToJson()
            {
                var sb = new StringBuilder("{\"routes\":").Append(Routes).Append(",\"shown\":{");
                bool first = true;
                foreach (KeyValuePair<string, int> kv in Shown)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(kv.Key).Append("\":").Append(kv.Value);
                }
                return sb.Append("},\"cargo\":").Append(Cargo).Append(",\"other\":").Append(Other)
                    .Append(",\"few\":").Append(FewStops).Append(",\"ferryOff\":").Append(FerryOff).Append('}').ToString();
            }

            public override string ToString()
            {
                var sb = new StringBuilder();
                foreach (KeyValuePair<string, int> kv in Shown) sb.Append(kv.Key).Append(' ').Append(kv.Value).Append(", ");
                return $"{Routes} route entities; shown: {sb}skipped: {Cargo} cargo, {Other} other types, {FewStops} with fewer than 2 stops, {FerryOff} ferries (turned off)";
            }
        }

        private sealed class LineOut
        {
            public string Id, Type, Name, Color;
            public List<Station> Stops;
            public bool Loop;
            /// <summary>Durak arası gerçek güzergâh: Geo[k], Stops[k]'dan Stops[k+1]'e (ring hatta son parça başa döner)</summary>
            public List<List<float2>> Geo;
        }

        private readonly EntityManager m_EM;
        private readonly NameSystem m_Names;

        public TransitExporter(EntityManager em, NameSystem names)
        {
            m_EM = em;
            m_Names = names;
        }

        /// <summary>Yol ağı: tramvay rayı gibi adı olmayan ağlardaki duraklara yakındaki caddenin adını vermek için.</summary>
        private EntityQuery m_RoadQuery;
        private bool m_HasRoads;
        private List<RoadRef> m_Roads;
        private struct RoadRef { public Entity Street; public float2 A, B, C; }

        /// <param name="waterDepth">Dünya konumundaki su derinliği (metre). null ise su çizilmez.</param>
        /// <param name="manual">Elle eklenen / kaldırılan aktarmalar (Setting.ManualTransfers)</param>
        public string Export(EntityQuery lineQuery, string cityName, float mergeDistance, bool includeFerries, Func<float3, float> waterDepth = null, float transferDistance = 0f,
            EntityQuery? roadQuery = null, string manual = null)
        {
            m_HasRoads = roadQuery.HasValue;
            if (m_HasRoads) m_RoadQuery = roadQuery.Value;
            m_Roads = null;
            var stations = new List<Station>();
            var byEntity = new Dictionary<Entity, Station>();
            var lines = new List<LineOut>();
            var diag = new Diag();

            NativeArray<Entity> entities = lineQuery.ToEntityArray(Allocator.Temp);
            try
            {
                diag.Routes = entities.Length;
                foreach (Entity line in entities)
                {
                    string type;
                    if (!TryGetType(line, out type, diag)) continue;
                    if (type == "ship" && !includeFerries) { diag.FerryOff++; continue; }

                    // Rota, yol noktalarından oluşan kapalı bir döngü. Durağa bağlı olanlar gerçek duraklar.
                    List<StopRef> refs = StopsOf(line);
                    var seq = new List<Station>();
                    var first = new List<int>(); var last = new List<int>(); // istasyonun ilk ve son yol noktası
                    foreach (StopRef r in refs)
                    {
                        Station st = GetStation(r.Stop, r.Waypoint, stations, byEntity, mergeDistance);
                        if (st == null) continue;
                        if (seq.Count == 0 || seq[seq.Count - 1] != st) { seq.Add(st); first.Add(r.Index); last.Add(r.Index); }
                        else last[last.Count - 1] = r.Index;
                    }
                    if (seq.Count > 1 && seq[0] == seq[seq.Count - 1])
                    {
                        first[0] = first[seq.Count - 1];
                        seq.RemoveAt(seq.Count - 1); first.RemoveAt(first.Count - 1); last.RemoveAt(last.Count - 1);
                    }
                    if (seq.Count < 2)
                    {
                        diag.FewStops++;
                        Mod.log.Info($"Line skipped ({type}, entity {line.Index}): {refs.Count} stop waypoints, {seq.Count} separate stations");
                        continue;
                    }
                    diag.Count(type);

                    bool loop;
                    List<int> idx = UnfoldIdx(seq, out loop);
                    var path = new List<Station>(idx.Count);
                    foreach (int i in idx) path.Add(seq[i]);

                    // Durak arası gerçek güzergâh (coğrafi haritada kuş uçuşu yerine)
                    List<List<float2>> geo = null;
                    try
                    {
                        geo = new List<List<float2>>();
                        int legs = loop ? idx.Count : idx.Count - 1;
                        for (int k = 0; k < legs; k++)
                        {
                            int a = idx[k], b = idx[(k + 1) % idx.Count];
                            geo.Add(LegGeometry(line, last[a], first[b], seq[a].Pos.xz, seq[b].Pos.xz));
                        }
                    }
                    catch (Exception e) { Mod.log.Warn(e, "Line geometry could not be read, the geographic map draws straight lines"); geo = null; }

                    lines.Add(new LineOut
                    {
                        Id = LineCode(line, type),
                        Type = type,
                        Name = CustomName(line), // boşsa arayüz "ilk durak – son durak" yazar
                        Color = LineColor(line),
                        Stops = path,
                        Loop = loop,
                        Geo = geo
                    });
                }
            }
            finally
            {
                entities.Dispose();
            }

            List<WaterContours.Loop> water = null;
            if (waterDepth != null && lines.Count > 0)
            {
                try { water = BuildWater(lines, waterDepth); }
                catch (Exception e) { Mod.log.Warn(e, "Water outline could not be built"); }
            }
            try { DistinguishNames(stations, lines); }
            catch (Exception e) { Mod.log.Warn(e, "Station names could not be told apart"); }
            List<Transfer> transfers = FindTransfers(lines, mergeDistance, transferDistance);
            try { ApplyManualTransfers(transfers, lines, manual); }
            catch (Exception e) { Mod.log.Warn(e, "Manual transfers could not be applied"); }
            try { AddAccess(stations, lines, transfers); }
            catch (Exception e) { Mod.log.Warn(e, "Station exits could not be read"); }
            Mod.log.Info("Network map: " + diag);
            return ToJson(cityName, stations, lines, water, transfers, diag);
        }

        /// <summary>Hattın durağa bağlı yol noktaları, hat sırasıyla. Taksi durakları sayılmaz (oyunun kendi sayımı gibi).</summary>
        private List<StopRef> StopsOf(Entity line)
        {
            var list = new List<StopRef>();
            if (!m_EM.HasBuffer<RouteWaypoint>(line)) return list;
            DynamicBuffer<RouteWaypoint> waypoints = m_EM.GetBuffer<RouteWaypoint>(line, true);
            for (int i = 0; i < waypoints.Length; i++)
            {
                Entity wp = waypoints[i].m_Waypoint;
                if (wp == Entity.Null || !m_EM.HasComponent<Connected>(wp)) continue;
                Entity stop = m_EM.GetComponentData<Connected>(wp).m_Connected;
                if (stop == Entity.Null || !m_EM.Exists(stop)) continue;
                if (m_EM.HasComponent<Game.Routes.TaxiStand>(stop)) continue;
                list.Add(new StopRef { Waypoint = wp, Stop = stop, Index = i });
            }
            return list;
        }

        // ---------------------------------------------------------------- hat türü

        private bool TryGetType(Entity line, out string type, Diag diag)
        {
            type = null;
            if (!m_EM.HasComponent<PrefabRef>(line)) { diag.Other++; return false; }
            Entity prefab = m_EM.GetComponentData<PrefabRef>(line).m_Prefab;
            if (!m_EM.HasComponent<TransportLineData>(prefab)) { diag.Other++; return false; }
            TransportLineData data = m_EM.GetComponentData<TransportLineData>(prefab);
            if (!data.m_PassengerTransport) { diag.Cargo++; return false; } // yük trenleri ve yük gemileri haritaya girmez

            // Sayı değeriyle değil adıyla eşlenir: oyun güncellemesi ya da bir DLC enum'a yeni tür eklerse
            // (ör. Ferry) eski derlenmiş mod yanlış türü okumaz.
            switch (data.m_TransportType.ToString())
            {
                case "Subway": type = "subway"; return true;
                case "Train": type = "train"; return true;
                case "Tram": type = LineTypes.IsCableCar(m_EM, line) ? "cablecar" : "tram"; return true;
                case "Ship":
                case "Ferry": type = "ship"; return true;
                case "Bus": type = "bus"; return true;
                default: diag.Other++; return false; // taksi, uçak, helikopter vb.
            }
        }

        internal string LineCode(Entity line, string type)
        {
            // Oyuncu hatta "M1" gibi kısa bir ad verdiyse onu rozet olarak kullan
            string name = CustomName(line);
            if (!string.IsNullOrEmpty(name) && name.Length <= 4 && name.IndexOf(' ') < 0) return name;
            // "93B Topkapı Hacıosman" gibi adlarda rakam içeren ilk kelime hat kodu (LED tabelalarla aynı kural)
            string parsed = LineNames.Parse(name).Code;
            if (parsed.Length > 0) return parsed;

            int number = m_EM.HasComponent<RouteNumber>(line) ? m_EM.GetComponentData<RouteNumber>(line).m_Number : 0;
            // Otobüs hatları gerçek haritalardaki gibi yalnızca numarayla anılır
            string prefix = type == "subway" ? "M" : type == "train" ? "R" : type == "tram" ? "T" : type == "cablecar" ? "TF" : type == "bus" ? "" : "F";
            return prefix + number.ToString(CultureInfo.InvariantCulture);
        }

        private string LineColor(Entity line)
        {
            if (!m_EM.HasComponent<Color>(line)) return "#888888";
            UnityEngine.Color32 c = m_EM.GetComponentData<Color>(line).m_Color;
            return "#" + c.r.ToString("X2") + c.g.ToString("X2") + c.b.ToString("X2");
        }

        private string SafeName(Entity e)
        {
            try { return m_Names.GetRenderedLabelName(e) ?? string.Empty; }
            catch { return string.Empty; }
        }

        /// <summary>Yalnızca oyuncunun verdiği ad. Ad verilmemişse boş döner (varsayılan ad prefab adıdır, işe yaramaz).</summary>
        internal string CustomName(Entity e)
        {
            try { return m_Names.TryGetCustomName(e, out string custom) ? custom ?? string.Empty : string.Empty; }
            catch { return string.Empty; }
        }

        /// <summary>
        /// İstasyonun haritadaki adı: oyuncunun verdiği ad, yoksa bulunduğu caddenin adı, o da yoksa oyunun gösterdiği ad.
        /// </summary>
        internal string StationName(Entity building, Entity stop)
        {
            float3 pos;
            if (!TryGetPosition(building, out pos)) TryGetPosition(stop, out pos);
            return StationName(building, stop, pos, out _, out _);
        }

        /// <param name="custom">ad oyuncunun verdiği ad mı</param>
        /// <param name="street">adın geldiği cadde (yoksa Entity.Null)</param>
        private string StationName(Entity building, Entity stop, float3 pos, out bool custom, out Entity street)
        {
            street = Entity.Null;
            string name = CustomName(building);
            if (name.Length == 0 && building != stop) name = CustomName(stop);
            custom = name.Length > 0;
            if (name.Length == 0) name = StreetName(building, out street);
            if (name.Length == 0 && building != stop) name = StreetName(stop, out street);
            // Tramvay rayı, metro tüneli gibi adı "Tram Track" olan ağlarda durak en yakın caddenin adını alır
            if (name.Length == 0) name = NearestStreet(pos.xz, Entity.Null, string.Empty, 250f, out street);
            if (name.Length == 0) name = SafeName(building);
            return name;
        }

        /// <summary>Durağın bağlı olduğu yolun caddesi. Yalnızca gerçek yollar sayılır (ray ve tünel ağlarının adı "Tram Track" gibidir).</summary>
        private string StreetName(Entity e, out Entity street)
        {
            street = Entity.Null;
            Entity edge = Entity.Null;
            if (m_EM.HasComponent<Building>(e)) edge = m_EM.GetComponentData<Building>(e).m_RoadEdge;
            else if (m_EM.HasComponent<Game.Objects.Attached>(e)) edge = m_EM.GetComponentData<Game.Objects.Attached>(e).m_Parent;
            if (edge == Entity.Null || !m_EM.HasComponent<Game.Net.Road>(edge) || !m_EM.HasComponent<Game.Net.Aggregated>(edge)) return string.Empty;
            Entity agg = m_EM.GetComponentData<Game.Net.Aggregated>(edge).m_Aggregate;
            if (agg == Entity.Null) return string.Empty;
            street = agg;
            return SafeName(agg);
        }

        /// <summary>Bir noktaya en yakın caddenin adı (exclude caddesi ve excludeName adlı caddeler hariç).</summary>
        private string NearestStreet(float2 p, Entity exclude, string excludeName, float maxDist, out Entity street)
        {
            street = Entity.Null;
            if (!m_HasRoads) return string.Empty;
            if (m_Roads == null)
            {
                m_Roads = new List<RoadRef>();
                NativeArray<Entity> edges = m_RoadQuery.ToEntityArray(Allocator.Temp);
                try
                {
                    foreach (Entity edge in edges)
                    {
                        if (!m_EM.HasComponent<Game.Net.Aggregated>(edge)) continue;
                        Entity agg = m_EM.GetComponentData<Game.Net.Aggregated>(edge).m_Aggregate;
                        if (agg == Entity.Null) continue;
                        Bezier4x3 b = m_EM.GetComponentData<Game.Net.Curve>(edge).m_Bezier;
                        m_Roads.Add(new RoadRef { Street = agg, A = b.a.xz, B = MathUtils.Position(b, 0.5f).xz, C = b.d.xz });
                    }
                }
                finally { edges.Dispose(); }
            }
            float best = maxDist;
            Entity found = Entity.Null;
            foreach (RoadRef r in m_Roads)
            {
                if (r.Street == exclude) continue;
                float d = math.min(DistToSegment(p, r.A, r.B), DistToSegment(p, r.B, r.C));
                if (d >= best) continue;
                if (excludeName.Length > 0 && SafeName(r.Street) == excludeName) continue;
                best = d; found = r.Street;
            }
            if (found == Entity.Null) return string.Empty;
            street = found;
            return SafeName(found);
        }

        /// <summary>
        /// Aynı caddedeki birçok durak aynı adı alır ("Crescent Street" dört kez). Bu duraklar kesiştikleri caddenin adıyla ayrılır;
        /// oyuncunun verdiği adlara dokunulmaz.
        /// </summary>
        private void DistinguishNames(List<Station> stations, List<LineOut> lines)
        {
            var used = new HashSet<Station>();
            foreach (LineOut l in lines) foreach (Station s in l.Stops) used.Add(s);
            var groups = new Dictionary<string, List<Station>>();
            foreach (Station s in stations)
            {
                if (!used.Contains(s) || s.Custom || s.Outside || string.IsNullOrEmpty(s.Name)) continue;
                List<Station> g;
                if (!groups.TryGetValue(s.Name, out g)) groups[s.Name] = g = new List<Station>();
                g.Add(s);
            }
            var taken = new HashSet<string>();
            foreach (Station s in stations) if (used.Contains(s)) taken.Add(s.Name);
            foreach (KeyValuePair<string, List<Station>> kv in groups)
            {
                if (kv.Value.Count < 2) continue;
                foreach (Station s in kv.Value)
                {
                    Entity cross;
                    string other = NearestStreet(s.Pos.xz, s.Street, kv.Key, 140f, out cross);
                    if (other.Length == 0 || taken.Contains(other)) continue;
                    taken.Add(other);
                    s.Name = other;
                }
            }
        }

        // ---------------------------------------------------------------- istasyonlar

        private Station GetStation(Entity stop, Entity waypoint, List<Station> stations, Dictionary<Entity, Station> byEntity, float mergeDistance)
        {
            Entity key = TopBuilding(stop);
            Station found;
            if (byEntity.TryGetValue(key, out found)) return found;

            // Bina → durağın kendisi → hattın yol noktası. Sonuncusu her hatta vardır; böylece konumu okunamayan
            // bir durak (ör. başka bir modun eklediği istasyon) yüzünden hat haritadan düşmez.
            float3 pos;
            if (!TryGetPosition(key, out pos) && !TryGetPosition(stop, out pos) && !TryGetWaypointPosition(waypoint, out pos)) return null;
            bool outside = IsOutside(stop);

            // Yakındaki bir istasyonla birleştir (caddenin iki yanındaki duraklar, istasyon önündeki tramvay durağı)
            if (mergeDistance > 0f && !outside)
            {
                foreach (Station other in stations)
                {
                    if (!other.Outside && math.distance(other.Pos.xz, pos.xz) <= mergeDistance)
                    {
                        byEntity[key] = other;
                        return other;
                    }
                }
            }

            bool custom;
            Entity street;
            string name = StationName(key, stop, pos, out custom, out street);
            var st = new Station
            {
                Id = "s" + stations.Count.ToString(CultureInfo.InvariantCulture),
                Name = string.IsNullOrEmpty(name) ? "Stop " + (stations.Count + 1) : name,
                Pos = pos,
                Outside = outside,
                Custom = custom,
                Street = street,
                Building = key
            };
            stations.Add(st);
            byEntity[key] = st;
            return st;
        }

        /// <summary>Durağın içinde bulunduğu en üstteki binayı bulur. Yol kenarı duraklarında durağın kendisi döner.</summary>
        internal Entity TopBuilding(Entity stop)
        {
            Entity cur = stop, best = Entity.Null;
            for (int guard = 0; guard < 8 && m_EM.HasComponent<Owner>(cur); guard++)
            {
                cur = m_EM.GetComponentData<Owner>(cur).m_Owner;
                if (cur == Entity.Null) break;
                if (m_EM.HasComponent<Building>(cur)) best = cur;
            }
            return best != Entity.Null ? best : stop;
        }

        private bool TryGetPosition(Entity e, out float3 pos)
        {
            if (m_EM.HasComponent<Game.Objects.Transform>(e))
            {
                pos = m_EM.GetComponentData<Game.Objects.Transform>(e).m_Position;
                return true;
            }
            pos = default;
            return false;
        }

        private bool TryGetWaypointPosition(Entity waypoint, out float3 pos)
        {
            if (waypoint != Entity.Null && m_EM.HasComponent<Position>(waypoint))
            {
                pos = m_EM.GetComponentData<Position>(waypoint).m_Position;
                return true;
            }
            pos = default;
            return false;
        }

        /// <summary>Durak ya da sahiplerinden biri şehir dışı bağlantısı mı (harita kenarındaki tren, gemi, otobüs çıkışı).</summary>
        private bool IsOutside(Entity stop)
        {
            Entity cur = stop;
            for (int guard = 0; guard < 6 && cur != Entity.Null; guard++)
            {
                if (m_EM.HasComponent<Game.Objects.OutsideConnection>(cur) || m_EM.HasComponent<Game.Net.OutsideConnection>(cur)) return true;
                if (!m_EM.HasComponent<Owner>(cur)) break;
                cur = m_EM.GetComponentData<Owner>(cur).m_Owner;
            }
            return false;
        }

        // ---------------------------------------------------------------- gidiş-dönüş → tek yön

        /// <summary>
        /// Oyunda iki yönlü bir hat A B C D C B şeklinde tek döngüdür. Dönüş noktalarını (öncesi ve sonrası aynı istasyon)
        /// bulup A B C D'ye indirger. Gerçek ring hatlarda dönüş noktası yoktur; onlar loop olarak kalır.
        /// </summary>
        private static List<int> UnfoldIdx(List<Station> seq, out bool loop)
        {
            int n = seq.Count;
            var path = new List<int>();
            if (n == 2) { loop = false; path.Add(0); path.Add(1); return path; }

            var turns = new List<int>();
            for (int i = 0; i < n; i++)
                if (seq[(i - 1 + n) % n] == seq[(i + 1) % n]) turns.Add(i);

            if (turns.Count == 2)
            {
                for (int i = turns[0]; ; i = (i + 1) % n)
                {
                    path.Add(i);
                    if (i == turns[1]) break;
                }
                loop = false;
                return path;
            }

            loop = true;
            for (int i = 0; i < n; i++) path.Add(i);
            return path;
        }

        /// <summary>
        /// İki yol noktası arasındaki gerçek güzergâh: aradaki her RouteSegment'in (i'den i+1'e) oyunun hat çizgisi için tuttuğu eğriler.
        /// Okunamazsa iki uç arasında düz çizgi. Nokta sayısı sadeleştirilerek küçültülür.
        /// </summary>
        private List<float2> LegGeometry(Entity line, int from, int to, float2 a, float2 b)
        {
            var pts = new List<float2>();
            if (m_EM.HasBuffer<RouteSegment>(line))
            {
                DynamicBuffer<RouteSegment> segs = m_EM.GetBuffer<RouteSegment>(line, true);
                int n = segs.Length;
                if (n > 0 && from >= 0 && to >= 0 && from < n && to < n)
                {
                    for (int i = from, guard = 0; i != to && guard <= n; i = (i + 1) % n, guard++)
                    {
                        Entity seg = segs[i].m_Segment;
                        if (seg == Entity.Null || !m_EM.HasBuffer<CurveElement>(seg)) continue;
                        DynamicBuffer<CurveElement> curves = m_EM.GetBuffer<CurveElement>(seg, true);
                        for (int k = 0; k < curves.Length; k++) AddBezier(pts, curves[k].m_Curve, 6f);
                    }
                }
            }
            if (pts.Count < 2) { pts.Clear(); pts.Add(a); pts.Add(b); return pts; }
            return Simplify(pts, 2.5f);
        }

        private static List<float2> Simplify(List<float2> pts, float tol)
        {
            var keep = new bool[pts.Count];
            keep[0] = keep[pts.Count - 1] = true;
            var stack = new Stack<int2>();
            stack.Push(new int2(0, pts.Count - 1));
            while (stack.Count > 0)
            {
                int2 r = stack.Pop();
                float best = tol; int bi = -1;
                for (int i = r.x + 1; i < r.y; i++)
                {
                    float d = DistToSegment(pts[i], pts[r.x], pts[r.y]);
                    if (d > best) { best = d; bi = i; }
                }
                if (bi < 0) continue;
                keep[bi] = true;
                stack.Push(new int2(r.x, bi)); stack.Push(new int2(bi, r.y));
            }
            var outp = new List<float2>();
            for (int i = 0; i < pts.Count; i++) if (keep[i]) outp.Add(pts[i]);
            return outp;
        }

        // ---------------------------------------------------------------- aktarmalar

        private struct Transfer { public Station A, B; public float Meters; public bool User; public StationAccess.Walk Walk; }

        /// <summary>
        /// Oyuncunun elle eklediği (+) ya da kaldırdığı (-) aktarmalar. Biçim: "+x,z|x,z;-x,z|x,z". İstasyon 40 m içindeki en yakın istasyondur.
        /// </summary>
        private static void ApplyManualTransfers(List<Transfer> transfers, List<LineOut> lines, string manual)
        {
            if (string.IsNullOrEmpty(manual)) return;
            var all = new List<Station>();
            var seen = new HashSet<Station>();
            foreach (LineOut l in lines) foreach (Station s in l.Stops) if (seen.Add(s)) all.Add(s);
            foreach (string raw in manual.Split(';'))
            {
                if (raw.Length < 4) continue;
                char op = raw[0];
                string[] parts = raw.Substring(1).Split('|');
                if (parts.Length != 2) continue;
                Station a = Near(all, parts[0]), b = Near(all, parts[1]);
                if (a == null || b == null || a == b) continue;
                int at = transfers.FindIndex(t => (t.A == a && t.B == b) || (t.A == b && t.B == a));
                if (op == '-') { if (at >= 0) transfers.RemoveAt(at); }
                else if (op == '+' && at < 0) transfers.Add(new Transfer { A = a, B = b, Meters = math.distance(a.Pos.xz, b.Pos.xz), User = true });
            }
        }

        private static Station Near(List<Station> all, string key)
        {
            string[] xz = key.Split(',');
            if (xz.Length != 2) return null;
            float x, z;
            if (!float.TryParse(xz[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x) || !float.TryParse(xz[1], NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return null;
            Station best = null; float bd = 40f;
            foreach (Station s in all)
            {
                float d = math.distance(s.Pos.xz, new float2(x, z));
                if (d < bd) { bd = d; best = s; }
            }
            return best;
        }

        /// <summary>
        /// Ortak hattı olmayan, birbirine transferDistance'tan yakın istasyon çiftleri (ör. tren istasyonu + yanındaki metro).
        /// Her istasyon yalnızca en yakın birkaç komşusuna bağlanır.
        /// </summary>
        private static List<Transfer> FindTransfers(List<LineOut> lines, float mergeDistance, float transferDistance)
        {
            var result = new List<Transfer>();
            if (transferDistance <= mergeDistance) return result;
            var linesOf = new Dictionary<Station, HashSet<LineOut>>();
            foreach (LineOut l in lines)
                foreach (Station s in l.Stops)
                {
                    HashSet<LineOut> set;
                    if (!linesOf.TryGetValue(s, out set)) linesOf[s] = set = new HashSet<LineOut>();
                    set.Add(l);
                }
            var list = new List<Station>(linesOf.Keys);
            var count = new Dictionary<Station, int>();
            var pairs = new List<Transfer>();
            for (int i = 0; i < list.Count; i++)
                for (int j = i + 1; j < list.Count; j++)
                {
                    float d = math.distance(list[i].Pos.xz, list[j].Pos.xz);
                    if (d > transferDistance) continue;
                    if (linesOf[list[i]].Overlaps(linesOf[list[j]])) continue; // aynı hattın komşu durakları aktarma değildir
                    pairs.Add(new Transfer { A = list[i], B = list[j], Meters = d });
                }
            pairs.Sort((x, y) => x.Meters.CompareTo(y.Meters));
            foreach (Transfer t in pairs)
            {
                int ca, cb;
                count.TryGetValue(t.A, out ca); count.TryGetValue(t.B, out cb);
                if (ca >= 3 || cb >= 3) continue;
                count[t.A] = ca + 1; count[t.B] = cb + 1;
                result.Add(t);
            }
            return result;
        }

        // ---------------------------------------------------------------- su

        /// <summary>Hatların çevresindeki alanı örnekleyip kıyı çizgilerini çıkarır.</summary>
        private static List<WaterContours.Loop> BuildWater(List<LineOut> lines, Func<float3, float> waterDepth)
        {
            float2 mn = new float2(float.MaxValue), mx = new float2(float.MinValue);
            float y = 0f;
            int count = 0;
            foreach (LineOut l in lines)
                foreach (Station s in l.Stops)
                {
                    if (s.Outside) continue; // harita kenarındaki çıkışlar su alanını gereksiz büyütür
                    mn = math.min(mn, s.Pos.xz); mx = math.max(mx, s.Pos.xz);
                    y += s.Pos.y; count++;
                }
            if (count == 0) return new List<WaterContours.Loop>();
            y /= math.max(1, count);
            float span = math.cmax(mx - mn);
            float margin = math.max(1500f, span * 0.35f);
            mn -= margin; mx += margin;
            float cell = math.max(20f, math.cmax(mx - mn) / 180f);
            const float kMinDepth = 1f; // bundan sığ su (ıslak kıyı, su birikintisi) kara sayılır
            List<WaterContours.Loop> loops = WaterContours.Build(mn, mx, cell, p => waterDepth(new float3(p.x, y, p.y)) - kMinDepth);
            Mod.log.Info($"Water outline: {loops.Count} shapes, cell {cell:0} m");
            return loops;
        }

        // ---------------------------------------------------------------- rota sekmesi

        /// <summary>
        /// Rota sekmesinin verisi: her yolcu hattı için durakların tam sırası (gidiş ve dönüş ayrı ayrı), aracın izlediği
        /// güzergâh, uzunluk ve araç sayısı; arkasına çizilecek yol ağı ve su. Koordinatlar metre, tam sayı.
        /// </summary>
        public string ExportRoutes(EntityQuery lineQuery, EntityQuery roadQuery, string cityName, bool includeFerries, Func<float3, float> waterDepth)
        {
            var sb = new StringBuilder(1 << 16);
            var names = new Dictionary<Entity, string>();
            var diag = new Diag();
            float2 mn = new float2(float.MaxValue), mx = new float2(float.MinValue);
            float ySum = 0f;
            int yCount = 0, lineCount = 0;

            sb.Append("{\"city\":").Append(Str(cityName)).Append(",\"lines\":[");
            NativeArray<Entity> entities = lineQuery.ToEntityArray(Allocator.Temp);
            try
            {
                diag.Routes = entities.Length;
                foreach (Entity line in entities)
                {
                    string type;
                    if (!TryGetType(line, out type, diag)) continue;
                    if (type == "ship" && !includeFerries) { diag.FerryOff++; continue; }
                    List<StopRef> refs = StopsOf(line);
                    if (refs.Count < 2) { diag.FewStops++; continue; }
                    diag.Count(type);

                    if (lineCount++ > 0) sb.Append(',');
                    sb.Append("{\"id\":\"L").Append(line.Index).Append('"')
                      .Append(",\"code\":").Append(Str(LineCode(line, type)))
                      .Append(",\"type\":").Append(Str(type))
                      .Append(",\"name\":").Append(Str(CustomName(line)))
                      .Append(",\"color\":").Append(Str(LineColor(line)));
                    AppendLineStats(sb, line);

                    sb.Append(",\"stops\":[");
                    var stopPos = new List<float2>(refs.Count);
                    for (int i = 0; i < refs.Count; i++)
                    {
                        StopRef r = refs[i];
                        float3 pos;
                        if (!TryGetPosition(r.Stop, out pos) && !TryGetWaypointPosition(r.Waypoint, out pos))
                            TryGetPosition(TopBuilding(r.Stop), out pos);
                        string name;
                        if (!names.TryGetValue(r.Stop, out name))
                        {
                            name = StationName(TopBuilding(r.Stop), r.Stop);
                            names[r.Stop] = name;
                        }
                        int waiting = m_EM.HasComponent<WaitingPassengers>(r.Waypoint) ? m_EM.GetComponentData<WaitingPassengers>(r.Waypoint).m_Count : 0;
                        if (i > 0) sb.Append(',');
                        sb.Append("{\"n\":").Append(Str(string.IsNullOrEmpty(name) ? "Stop " + (i + 1) : name))
                          .Append(",\"x\":").Append(Int(pos.x)).Append(",\"y\":").Append(Int(pos.y)).Append(",\"z\":").Append(Int(pos.z))
                          .Append(",\"w\":").Append(waiting);
                        if (IsOutside(r.Stop)) sb.Append(",\"out\":true");
                        else
                        {
                            mn = math.min(mn, pos.xz); mx = math.max(mx, pos.xz);
                            ySum += pos.y; yCount++;
                        }
                        sb.Append('}');
                        stopPos.Add(pos.xz);
                    }
                    sb.Append(']');

                    // Güzergâh: oyunun hat çizgisi için tuttuğu eğriler. Yoksa duraklar düz çizgiyle bağlanır.
                    var path = new List<float2>();
                    try { CollectPath(line, path); }
                    catch (Exception e) { Mod.log.Warn(e, "Route curve could not be read, using straight segments"); path.Clear(); }
                    if (path.Count < 2)
                    {
                        path.Clear();
                        path.AddRange(stopPos);
                        path.Add(stopPos[0]);
                    }
                    sb.Append(",\"path\":[");
                    for (int i = 0; i < path.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(Int(path[i].x)).Append(',').Append(Int(path[i].y));
                    }
                    sb.Append("]}");
                }
            }
            finally
            {
                entities.Dispose();
            }
            sb.Append(']');

            bool clip = yCount > 0;
            if (clip)
            {
                float margin = math.max(600f, math.cmax(mx - mn) * 0.15f);
                mn -= margin; mx += margin;
            }
            try { AppendRoads(sb, roadQuery, clip, mn, mx); }
            catch (Exception e) { Mod.log.Warn(e, "Road network could not be read, routes are drawn without roads"); }

            if (waterDepth != null && clip)
            {
                try
                {
                    float y = ySum / yCount;
                    float cell = math.max(25f, math.cmax(mx - mn) / 170f);
                    List<WaterContours.Loop> loops = WaterContours.Build(mn, mx, cell, p => waterDepth(new float3(p.x, y, p.y)) - 1f);
                    AppendWater(sb, loops);
                }
                catch (Exception e) { Mod.log.Warn(e, "Water outline could not be built for the route map"); }
            }
            sb.Append(",\"diag\":").Append(diag.ToJson()).Append('}');
            Mod.log.Info("Route list: " + diag);
            return sb.ToString();
        }

        /// <summary>Uzunluk (m), araç sayısı, açık/kapalı, gündüz/gece. Hepsi oyunun hat panelindeki değerlerle aynı kaynaktan.</summary>
        private void AppendLineStats(StringBuilder sb, Entity line)
        {
            float length = 0f;
            if (m_EM.HasBuffer<RouteSegment>(line))
            {
                DynamicBuffer<RouteSegment> segs = m_EM.GetBuffer<RouteSegment>(line, true);
                for (int i = 0; i < segs.Length; i++)
                {
                    Entity seg = segs[i].m_Segment;
                    if (seg != Entity.Null && m_EM.HasComponent<Game.Pathfind.PathInformation>(seg))
                        length += m_EM.GetComponentData<Game.Pathfind.PathInformation>(seg).m_Distance;
                }
            }
            int vehicles = m_EM.HasBuffer<RouteVehicle>(line) ? m_EM.GetBuffer<RouteVehicle>(line, true).Length : 0;
            bool active = true;
            int schedule = 0; // 0 = gündüz ve gece, 1 = yalnızca gündüz, 2 = yalnızca gece
            if (m_EM.HasComponent<Game.Routes.Route>(line))
            {
                Game.Routes.Route route = m_EM.GetComponentData<Game.Routes.Route>(line);
                active = !RouteUtils.CheckOption(route, RouteOption.Inactive);
                if (RouteUtils.CheckOption(route, RouteOption.Day)) schedule = 1;
                else if (RouteUtils.CheckOption(route, RouteOption.Night)) schedule = 2;
            }
            sb.Append(",\"len\":").Append(Int(length)).Append(",\"veh\":").Append(vehicles)
              .Append(",\"active\":").Append(active ? "true" : "false").Append(",\"sched\":").Append(schedule);
        }

        private void CollectPath(Entity line, List<float2> pts)
        {
            if (!m_EM.HasBuffer<RouteSegment>(line)) return;
            DynamicBuffer<RouteSegment> segs = m_EM.GetBuffer<RouteSegment>(line, true);
            for (int i = 0; i < segs.Length; i++)
            {
                Entity seg = segs[i].m_Segment;
                if (seg == Entity.Null || !m_EM.HasBuffer<CurveElement>(seg)) continue;
                DynamicBuffer<CurveElement> curves = m_EM.GetBuffer<CurveElement>(seg, true);
                for (int k = 0; k < curves.Length; k++) AddBezier(pts, curves[k].m_Curve, 8f);
            }
        }

        /// <summary>Eğriyi birkaç noktayla örnekler. Düz parçalar iki uçla geçilir, öncekine minStep'ten yakın noktalar atlanır.</summary>
        private static void AddBezier(List<float2> pts, Bezier4x3 b, float minStep)
        {
            float2 a = b.a.xz, d = b.d.xz;
            float chord = math.distance(a, d);
            float bend = math.max(DistToSegment(b.b.xz, a, d), DistToSegment(b.c.xz, a, d));
            int steps = bend < 1.5f ? 1 : math.clamp((int)math.ceil(chord / 35f) + 1, 2, 6);
            for (int i = 0; i <= steps; i++)
            {
                float t = i / (float)steps, u = 1f - t;
                float3 p = b.a * (u * u * u) + b.b * (3f * u * u * t) + b.c * (3f * u * t * t) + b.d * (t * t * t);
                if (pts.Count > 0 && i < steps && math.distance(pts[pts.Count - 1], p.xz) < minStep) continue;
                if (pts.Count > 0 && math.distance(pts[pts.Count - 1], p.xz) < 0.5f) continue;
                pts.Add(p.xz);
            }
        }

        private static float DistToSegment(float2 p, float2 a, float2 b)
        {
            float2 ab = b - a;
            float len2 = math.lengthsq(ab);
            float t = len2 > 1e-6f ? math.saturate(math.dot(p - a, ab) / len2) : 0f;
            return math.distance(p, a + ab * t);
        }

        /// <summary>
        /// Yol ağı, üç sınıfa ayrılmış çoklu çizgiler olarak: 0 = otoyol, 1 = geniş cadde, 2 = sokak.
        /// Biçim: "roads":[[[x,z,x,z,...],...],[...],[...]].
        /// </summary>
        private void AppendRoads(StringBuilder sb, EntityQuery roadQuery, bool clip, float2 mn, float2 mx)
        {
            const int kMaxEdges = 40000;
            var parts = new[] { new StringBuilder(), new StringBuilder(4096), new StringBuilder(1 << 15) };
            var classOf = new Dictionary<Entity, int>();
            var pts = new List<float2>(8);
            int count = 0;

            NativeArray<Entity> edges = roadQuery.ToEntityArray(Allocator.Temp);
            int total = edges.Length;
            try
            {
                foreach (Entity edge in edges)
                {
                    Bezier4x3 b = m_EM.GetComponentData<Game.Net.Curve>(edge).m_Bezier;
                    if (clip)
                    {
                        float2 lo = math.min(math.min(b.a.xz, b.b.xz), math.min(b.c.xz, b.d.xz));
                        float2 hi = math.max(math.max(b.a.xz, b.b.xz), math.max(b.c.xz, b.d.xz));
                        if (hi.x < mn.x || lo.x > mx.x || hi.y < mn.y || lo.y > mx.y) continue;
                    }
                    Entity prefab = m_EM.GetComponentData<PrefabRef>(edge).m_Prefab;
                    int cls;
                    if (!classOf.TryGetValue(prefab, out cls))
                    {
                        cls = RoadClass(prefab);
                        classOf[prefab] = cls;
                    }
                    if (count >= kMaxEdges && cls == 2) continue; // çok büyük şehirlerde önce sokaklardan vazgeç

                    pts.Clear();
                    AddBezier(pts, b, 0f);
                    if (pts.Count < 2) continue;
                    StringBuilder part = parts[cls];
                    if (part.Length > 0) part.Append(',');
                    part.Append('[');
                    for (int i = 0; i < pts.Count; i++)
                    {
                        if (i > 0) part.Append(',');
                        part.Append(Int(pts[i].x)).Append(',').Append(Int(pts[i].y));
                    }
                    part.Append(']');
                    count++;
                }
            }
            finally
            {
                edges.Dispose();
            }
            sb.Append(",\"roads\":[[").Append(parts[0]).Append("],[").Append(parts[1]).Append("],[").Append(parts[2]).Append("]]");
            Mod.log.Info($"Road network: {count} segments of {total}");
        }

        private int RoadClass(Entity prefab)
        {
            if (m_EM.HasComponent<RoadData>(prefab)
                && (m_EM.GetComponentData<RoadData>(prefab).m_Flags & Game.Prefabs.RoadFlags.UseHighwayRules) != 0) return 0;
            float width = m_EM.HasComponent<NetGeometryData>(prefab) ? m_EM.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth : 8f;
            return width >= 22f ? 1 : 2;
        }

        // ---------------------------------------------------------------- JSON

        /// <summary>Metro ve tren istasyonlarının çıkışları, aktarmalarda yürüme yolu / tünel.</summary>
        private void AddAccess(List<Station> stations, List<LineOut> lines, List<Transfer> transfers)
        {
            Walks.Clear(); ExitPoints.Clear();
            var rail = new HashSet<Station>();
            var used = new HashSet<Station>();
            foreach (LineOut l in lines)
                foreach (Station st in l.Stops)
                {
                    used.Add(st);
                    if (l.Type == "subway" || l.Type == "train") rail.Add(st);
                }
            if (rail.Count == 0 && transfers.Count == 0) return;
            var buildings = new HashSet<Entity>();
            foreach (Station st in used) if (st.Building != Entity.Null && m_EM.HasComponent<Building>(st.Building)) buildings.Add(st.Building);
            var acc = new StationAccess(m_EM);
            acc.Build(buildings);

            var railList = new List<Station>(rail);
            foreach (Station st in railList)
            {
                if (st.Outside) continue;
                Station self = st;
                Func<float3, float> other = p =>
                {
                    float best = float.MaxValue;
                    foreach (Station o in railList) if (o != self) best = math.min(best, math.distance(o.Pos.xz, p.xz));
                    return best;
                };
                st.Exits = acc.Exits(st.Building, st.Pos, other);
                st.Depth = acc.Depth(st.Building, st.Pos);
                foreach (StationAccess.Exit ex in st.Exits)
                {
                    if (ex.Letter == "A") continue;
                    ExitPoints.Add(ex.Pos);
                    if (ex.Path != null) Walks.Add(new KeyValuePair<int, List<float3>>(0, ex.Path));
                }
            }
            for (int i = 0; i < transfers.Count; i++)
            {
                Transfer t = transfers[i];
                if (t.A.Outside || t.B.Outside) continue;
                t.Walk = acc.Between(t.A.Building, t.A.Pos, t.B.Building, t.B.Pos);
                transfers[i] = t;
                if (t.Walk != null) Walks.Add(new KeyValuePair<int, List<float3>>(t.Walk.Tunnel ? 1 : 2, t.Walk.Path));
            }
        }

        private static void AppendPath(StringBuilder sb, List<float3> pts)
        {
            sb.Append('[');
            float2 last = new float2(float.NaN);
            int n = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                float2 p = pts[i].xz;
                if (i > 0 && i < pts.Count - 1 && math.distance(p, last) < 4f) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append(Int(p.x)).Append(',').Append(Int(p.y));
                last = p;
            }
            sb.Append(']');
        }

        private static string ToJson(string city, List<Station> stations, List<LineOut> lines, List<WaterContours.Loop> water, List<Transfer> transfers, Diag diag)
        {
            var used = new HashSet<Station>();
            foreach (LineOut l in lines) foreach (Station s in l.Stops) used.Add(s);

            var sb = new StringBuilder(4096);
            sb.Append("{\"city\":").Append(Str(city)).Append(",\"stations\":[");
            bool first = true;
            foreach (Station s in stations)
            {
                if (!used.Contains(s)) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"id\":").Append(Str(s.Id))
                  .Append(",\"k\":").Append(Str(Int(s.Pos.x) + "," + Int(s.Pos.z)))
                  .Append(",\"name\":").Append(Str(s.Name))
                  .Append(",\"x\":").Append(Num(s.Pos.x))
                  .Append(",\"y\":").Append(Num(s.Pos.y))
                  .Append(",\"z\":").Append(Num(s.Pos.z));
                if (s.Outside) sb.Append(",\"out\":true");
                if (s.Exits != null && s.Exits.Count > 0)
                {
                    sb.Append(",\"ex\":[");
                    for (int e = 0; e < s.Exits.Count; e++)
                    {
                        StationAccess.Exit ex = s.Exits[e];
                        if (e > 0) sb.Append(',');
                        sb.Append("{\"n\":").Append(Str(ex.Letter)).Append(",\"x\":").Append(Int(ex.Pos.x)).Append(",\"z\":").Append(Int(ex.Pos.z))
                          .Append(",\"m\":").Append(Int(ex.Meters)).Append(",\"ok\":").Append(ex.Connected ? 1 : 0);
                        if (ex.Path != null && ex.Path.Count > 1) { sb.Append(",\"p\":"); AppendPath(sb, ex.Path); }
                        sb.Append('}');
                    }
                    sb.Append(']');
                    if (s.Depth < -1f) sb.Append(",\"dep\":").Append(Int(s.Depth));
                }
                sb.Append('}');
            }
            sb.Append("],\"lines\":[");
            for (int i = 0; i < lines.Count; i++)
            {
                LineOut l = lines[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Str(l.Id))
                  .Append(",\"type\":").Append(Str(l.Type))
                  .Append(",\"name\":").Append(Str(l.Name))
                  .Append(",\"color\":").Append(Str(l.Color))
                  .Append(",\"loop\":").Append(l.Loop ? "true" : "false")
                  .Append(",\"stops\":[");
                for (int k = 0; k < l.Stops.Count; k++)
                {
                    if (k > 0) sb.Append(',');
                    sb.Append(Str(l.Stops[k].Id));
                }
                sb.Append(']');
                if (l.Geo != null)
                {
                    sb.Append(",\"geo\":[");
                    for (int k = 0; k < l.Geo.Count; k++)
                    {
                        if (k > 0) sb.Append(',');
                        sb.Append('[');
                        List<float2> g = l.Geo[k];
                        for (int j = 0; j < g.Count; j++)
                        {
                            if (j > 0) sb.Append(',');
                            sb.Append(Int(g[j].x)).Append(',').Append(Int(g[j].y));
                        }
                        sb.Append(']');
                    }
                    sb.Append(']');
                }
                sb.Append('}');
            }
            sb.Append("]");
            if (transfers != null && transfers.Count > 0)
            {
                sb.Append(",\"transfers\":[");
                for (int i = 0; i < transfers.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"a\":").Append(Str(transfers[i].A.Id)).Append(",\"b\":").Append(Str(transfers[i].B.Id))
                      .Append(",\"m\":").Append(Num(transfers[i].Meters)).Append(transfers[i].User ? ",\"u\":1" : "");
                    StationAccess.Walk w = transfers[i].Walk;
                    if (w != null)
                    {
                        sb.Append(",\"wl\":").Append(Int(w.Meters)).Append(",\"t\":").Append(w.Tunnel ? 1 : 0).Append(",\"w\":");
                        AppendPath(sb, w.Path);
                    }
                    sb.Append('}');
                }
                sb.Append(']');
            }
            if (water != null && water.Count > 0)
            {
                sb.Append(",\"water\":[");
                for (int i = 0; i < water.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"d\":").Append(water[i].Depth).Append(",\"p\":[");
                    List<float2> pts = water[i].Points;
                    for (int k = 0; k < pts.Count; k++)
                    {
                        if (k > 0) sb.Append(',');
                        sb.Append('[').Append(Num(pts[k].x)).Append(',').Append(Num(pts[k].y)).Append(']');
                    }
                    sb.Append("]}");
                }
                sb.Append(']');
            }
            if (diag != null) sb.Append(",\"diag\":").Append(diag.ToJson());
            sb.Append('}');
            return sb.ToString();
        }

        private static void AppendWater(StringBuilder sb, List<WaterContours.Loop> water)
        {
            if (water == null || water.Count == 0) return;
            sb.Append(",\"water\":[");
            for (int i = 0; i < water.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"d\":").Append(water[i].Depth).Append(",\"p\":[");
                List<float2> pts = water[i].Points;
                for (int k = 0; k < pts.Count; k++)
                {
                    if (k > 0) sb.Append(',');
                    sb.Append('[').Append(Num(pts[k].x)).Append(',').Append(Num(pts[k].y)).Append(']');
                }
                sb.Append("]}");
            }
            sb.Append(']');
        }

        private static string Int(float v) => ((int)math.round(v)).ToString(CultureInfo.InvariantCulture);

        private static string Num(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);

        internal static string Str(string s)
        {
            if (s == null) return "\"\"";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }
}

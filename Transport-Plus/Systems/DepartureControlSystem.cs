using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Game;
using Game.Common;
using Game.Pathfind;
using Game.Prefabs;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TransportPlus.Systems
{
    /// <summary>
    /// Kalkış kontrolü (Advanced Transit Operations'tan esinlenir, yama yok).
    ///
    /// Oyunda bir araç durakta yolcu alırken ne zaman kalkacağı PublicTransport.m_DepartureFrame'de durur: araç o kareye kadar
    /// bekler (bkz. Transport*AISystem.StopBoarding). Biniş başladığında oyun bu kareyi bir kez hesaplar; bu sistem gerekirse
    /// ileri alır, böylece araç durakta biraz daha bekler. Hiçbir zaman öne çekmez.
    ///
    /// Kipler (hat başına):
    ///   1 Düzenli aralık: araçlar birbirine yetişip yığılmasın diye, aynı hattın önceki aracı bir zamanlama noktasından
    ///     (ilk durak ve hattın ortasındaki durak) aralığın %80'inden kısa süre önce kalktıysa araç beklenir.
    ///   2 Tarifeli kalkış: araçlar ilk duraktan yalnızca saat başından itibaren her N dakikada bir kalkar (ör. :00 :10 :20).
    ///     Geç gelen araç bir sonraki saati beklemez, hemen kalkar ve "geç" sayılır.
    /// Ayarlar hat türü + hat numarasıyla saklanır (varlık numaraları kayıt yüklenince değişir).
    /// </summary>
    public partial class DepartureControlSystem : GameSystemBase
    {
        public const int kFramesPerDay = 262144;
        public const float kFramesPerMinute = kFramesPerDay / 1440f;

        private SimulationSystem m_Simulation;
        private EntityQuery m_VehicleQuery;

        private struct Rule { public int Mode; public int Minutes; }
        private static readonly Dictionary<string, Rule> s_Rules = new Dictionary<string, Rule>();
        private static string s_Loaded;

        /// <summary>Bir aracın şu anki durak ziyareti.</summary>
        private class Visit
        {
            public Entity Line, Waypoint;
            public uint Arrived;
            public bool Timing, Origin, Held, Late, Counted;
            public uint Slot;
        }

        /// <summary>Hat başına bu oturumdaki kayıtlar.</summary>
        public class LineStats
        {
            public int Departures, OnTime, Late, Holds;
            public float HoldMinutes;
            public readonly List<float> Gaps = new List<float>();   // ilk duraktan art arda kalkışlar arası (dakika)
            public uint LastOriginDeparture;
        }

        private readonly Dictionary<Entity, Visit> m_Visits = new Dictionary<Entity, Visit>();
        private readonly Dictionary<long, uint> m_LastDeparture = new Dictionary<long, uint>();   // (hat, yol noktası) → son kalkış karesi
        private static readonly Dictionary<Entity, LineStats> s_Stats = new Dictionary<Entity, LineStats>();
        private readonly Dictionary<Entity, LineInfo> m_LineInfo = new Dictionary<Entity, LineInfo>();
        private bool m_LoggedOnce;

        private class LineInfo { public string Key; public int Origin = -1, Middle = -1; public float Headway; public uint Built; }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_VehicleQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadWrite<Game.Vehicles.PublicTransport>(), ComponentType.ReadOnly<CurrentRoute>(), ComponentType.ReadOnly<Target>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
            RequireForUpdate(m_VehicleQuery);
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_Visits.Clear();
            m_LastDeparture.Clear();
            m_LineInfo.Clear();
            s_Stats.Clear();
        }

        // ---------------------------------------------------------------- ayarlar

        /// <summary>Ayar dizgisi: "bus#12=1,0;tram#3=2,10" (tür#numara=kip,dakika).</summary>
        private static void LoadRules()
        {
            string raw = Mod.Settings?.LineDispatch ?? string.Empty;
            if (raw == s_Loaded) return;
            s_Loaded = raw;
            s_Rules.Clear();
            foreach (string part in raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string[] v = part.Substring(eq + 1).Split(',');
                if (v.Length < 2 || !int.TryParse(v[0], out int mode) || !int.TryParse(v[1], out int min)) continue;
                s_Rules[part.Substring(0, eq)] = new Rule { Mode = math.clamp(mode, 0, 2), Minutes = math.clamp(min, 0, 240) };
            }
        }

        private static void SaveRules()
        {
            var sb = new StringBuilder();
            foreach (KeyValuePair<string, Rule> kv in s_Rules)
            {
                if (kv.Value.Mode == 0) continue;
                if (sb.Length > 0) sb.Append(';');
                sb.Append(kv.Key).Append('=').Append(kv.Value.Mode).Append(',').Append(kv.Value.Minutes);
            }
            if (Mod.Settings == null) return;
            Mod.Settings.LineDispatch = sb.ToString();
            s_Loaded = Mod.Settings.LineDispatch;
            Mod.Settings.ApplyAndSave();
        }

        public static string KeyOf(EntityManager em, Entity line)
        {
            string type = LineTypes.Of(em, line) ?? "line";
            int n = em.HasComponent<RouteNumber>(line) ? em.GetComponentData<RouteNumber>(line).m_Number : line.Index;
            return type + "#" + n.ToString(CultureInfo.InvariantCulture);
        }

        public static void GetRule(EntityManager em, Entity line, out int mode, out int minutes)
        {
            LoadRules();
            if (s_Rules.TryGetValue(KeyOf(em, line), out Rule r)) { mode = r.Mode; minutes = r.Minutes; }
            else { mode = 0; minutes = 0; }
        }

        public static void SetRule(EntityManager em, Entity line, int mode, int minutes)
        {
            LoadRules();
            string key = KeyOf(em, line);
            s_Rules.TryGetValue(key, out Rule r);
            if (mode >= 0) r.Mode = math.clamp(mode, 0, 2);
            if (minutes >= 0) r.Minutes = math.clamp(minutes, 0, 240);
            s_Rules[key] = r;
            SaveRules();
            if (s_Stats.TryGetValue(line, out LineStats st)) { st.Gaps.Clear(); st.Departures = st.OnTime = st.Late = st.Holds = 0; st.HoldMinutes = 0f; }
        }

        public static LineStats StatsOf(Entity line) => s_Stats.TryGetValue(line, out LineStats st) ? st : null;

        /// <summary>Düzenlilik: ilk duraktan art arda kalkışlar arasındaki sürelerin ortalamaya ne kadar yakın olduğu (0–100).</summary>
        public static int Regularity(LineStats st)
        {
            if (st == null || st.Gaps.Count < 3) return -1;
            float mean = 0f;
            foreach (float g in st.Gaps) mean += g;
            mean /= st.Gaps.Count;
            if (mean <= 0.01f) return -1;
            float dev = 0f;
            foreach (float g in st.Gaps) dev += math.abs(g - mean);
            dev /= st.Gaps.Count;
            return (int)math.round(math.clamp(100f * (1f - dev / mean), 0f, 100f));
        }

        // ---------------------------------------------------------------- her 16 karede

        protected override void OnUpdate()
        {
            try
            {
                LoadRules();
                Tick();
            }
            catch (Exception e)
            {
                if (!m_LoggedOnce) { m_LoggedOnce = true; Mod.log.Error(e, "Departure control failed"); }
            }
        }

        private void Tick()
        {
            uint now = m_Simulation.frameIndex;
            var seen = new HashSet<Entity>();
            NativeArray<Entity> vehicles = m_VehicleQuery.ToEntityArray(Allocator.Temp);
            try
            {
                foreach (Entity v in vehicles)
                {
                    Entity line = EntityManager.GetComponentData<CurrentRoute>(v).m_Route;
                    if (line == Entity.Null || !EntityManager.HasComponent<TransportLine>(line)) continue;
                    Game.Vehicles.PublicTransport pt = EntityManager.GetComponentData<Game.Vehicles.PublicTransport>(v);
                    bool boarding = (pt.m_State & PublicTransportFlags.Boarding) != 0;
                    Entity wp = EntityManager.GetComponentData<Target>(v).m_Target;
                    seen.Add(v);

                    m_Visits.TryGetValue(v, out Visit visit);
                    if (visit != null && (!boarding || visit.Waypoint != wp || visit.Line != line))
                    {
                        Departed(visit, now);
                        m_Visits.Remove(v);
                        visit = null;
                    }
                    if (!boarding) continue;

                    if (visit == null)
                    {
                        visit = new Visit { Line = line, Waypoint = wp, Arrived = now };
                        LineInfo info = Info(line);
                        int idx = WaypointIndex(line, wp);
                        visit.Origin = idx >= 0 && idx == info.Origin;
                        visit.Timing = visit.Origin || (idx >= 0 && idx == info.Middle);
                        m_Visits[v] = visit;
                    }
                    if (!visit.Timing) continue;

                    GetRuleFast(line, out int mode, out int minutes);
                    if (mode == 0) continue;
                    uint want = Want(visit, mode, minutes, now);
                    if (want > pt.m_DepartureFrame && want > now)
                    {
                        // en fazla bir aralık beklenir: araç hiçbir zaman durakta takılı kalmaz
                        uint cap = now + (uint)math.max(math.max(600f, Info(line).Headway), minutes * kFramesPerMinute);
                        pt.m_DepartureFrame = math.min(want, cap);
                        EntityManager.SetComponentData(v, pt);
                        if (!visit.Held) { visit.Held = true; Stats(line).Holds++; }
                    }
                }
            }
            finally { vehicles.Dispose(); }

            // Kaybolan araçlar (depoya dönen, silinen)
            if (m_Visits.Count > seen.Count)
            {
                var gone = new List<Entity>();
                foreach (Entity v in m_Visits.Keys) if (!seen.Contains(v)) gone.Add(v);
                foreach (Entity v in gone) m_Visits.Remove(v);
            }
        }

        private void GetRuleFast(Entity line, out int mode, out int minutes)
        {
            LineInfo info = Info(line);
            if (s_Rules.TryGetValue(info.Key, out Rule r)) { mode = r.Mode; minutes = r.Minutes; }
            else { mode = 0; minutes = 0; }
        }

        /// <summary>Aracın en erken kalkabileceği kare.</summary>
        private uint Want(Visit visit, int mode, int minutes, uint now)
        {
            if (mode == 2 && visit.Origin && minutes > 0)
            {
                if (visit.Slot == 0)
                {
                    float step = minutes * kFramesPerMinute;
                    // Saat başından itibaren dilimler; araç bir dilimden en fazla %30 sonra geldiyse geç sayılır ve hemen kalkar
                    double k = Math.Floor(visit.Arrived / step);
                    double prev = k * step;
                    double after = visit.Arrived - prev;
                    if (after <= kFramesPerMinute) visit.Slot = visit.Arrived;                      // tam saatinde
                    else if (after <= step * 0.3) { visit.Late = true; visit.Slot = visit.Arrived; } // geç: beklemeden kalkar
                    else visit.Slot = (uint)Math.Min(uint.MaxValue - 1, (k + 1) * step);            // erken: sonraki saati bekler
                }
                return visit.Slot;
            }
            if (mode == 1)
            {
                float h = Info(visit.Line).Headway;
                if (h <= 0f) return 0u;
                if (!m_LastDeparture.TryGetValue(Pair(visit.Line, visit.Waypoint), out uint last)) return 0u;
                return last + (uint)(h * 0.8f);
            }
            return 0u;
        }

        private void Departed(Visit visit, uint now)
        {
            m_LastDeparture[Pair(visit.Line, visit.Waypoint)] = now;
            if (!visit.Timing) return;
            GetRuleFast(visit.Line, out int mode, out _);
            LineStats st = Stats(visit.Line);
            if (visit.Origin)
            {
                if (st.LastOriginDeparture != 0 && now > st.LastOriginDeparture)
                {
                    st.Gaps.Add((now - st.LastOriginDeparture) / kFramesPerMinute);
                    if (st.Gaps.Count > 24) st.Gaps.RemoveAt(0);
                }
                st.LastOriginDeparture = now;
                st.Departures++;
                if (mode == 2) { if (visit.Late) st.Late++; else st.OnTime++; }
            }
            if (visit.Held && now > visit.Arrived) st.HoldMinutes += (now - visit.Arrived) / kFramesPerMinute;
        }

        private static long Pair(Entity line, Entity wp) => ((long)line.Index << 32) | (uint)wp.Index;

        private static LineStats Stats(Entity line)
        {
            if (!s_Stats.TryGetValue(line, out LineStats st)) s_Stats[line] = st = new LineStats();
            return st;
        }

        /// <summary>Hattın anahtarı, zamanlama noktaları (ilk durak ve ortadaki durak) ve araç aralığı; birkaç saniyede bir yenilenir.</summary>
        private LineInfo Info(Entity line)
        {
            uint now = m_Simulation.frameIndex;
            if (m_LineInfo.TryGetValue(line, out LineInfo info) && now - info.Built < 600) return info;
            info = info ?? new LineInfo();
            info.Built = now;
            info.Key = KeyOf(EntityManager, line);
            info.Origin = info.Middle = -1;
            var stops = new List<int>();
            if (EntityManager.HasBuffer<RouteWaypoint>(line))
            {
                DynamicBuffer<RouteWaypoint> wps = EntityManager.GetBuffer<RouteWaypoint>(line, true);
                for (int i = 0; i < wps.Length; i++)
                    if (EntityManager.HasComponent<Connected>(wps[i].m_Waypoint)) stops.Add(i);
            }
            if (stops.Count > 0)
            {
                info.Origin = stops[0];
                if (stops.Count >= 4) info.Middle = stops[stops.Count / 2];
            }
            info.Headway = Headway(line);
            m_LineInfo[line] = info;
            return info;
        }

        private int WaypointIndex(Entity line, Entity wp)
        {
            if (!EntityManager.HasBuffer<RouteWaypoint>(line)) return -1;
            DynamicBuffer<RouteWaypoint> wps = EntityManager.GetBuffer<RouteWaypoint>(line, true);
            for (int i = 0; i < wps.Length; i++) if (wps[i].m_Waypoint == wp) return i;
            return -1;
        }

        /// <summary>Bir tur süresi / araç sayısı, kare olarak (oyunun kendi hesabıyla aynı kaynaklar).</summary>
        private float Headway(Entity line)
        {
            if (!EntityManager.HasComponent<PrefabRef>(line)) return 0f;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(line).m_Prefab;
            if (!EntityManager.HasComponent<TransportLineData>(prefab)) return 0f;
            TransportLineData data = EntityManager.GetComponentData<TransportLineData>(prefab);
            float d = 0f;
            DynamicBuffer<RouteWaypoint> wps = EntityManager.GetBuffer<RouteWaypoint>(line, true);
            for (int i = 0; i < wps.Length; i++)
                if (EntityManager.HasComponent<VehicleTiming>(wps[i].m_Waypoint)) d += data.m_StopDuration;
            if (EntityManager.HasBuffer<RouteSegment>(line))
            {
                DynamicBuffer<RouteSegment> segs = EntityManager.GetBuffer<RouteSegment>(line, true);
                for (int i = 0; i < segs.Length; i++)
                    if (EntityManager.HasComponent<PathInformation>(segs[i].m_Segment))
                        d += EntityManager.GetComponentData<PathInformation>(segs[i].m_Segment).m_Duration;
            }
            int n = EntityManager.HasBuffer<RouteVehicle>(line) ? EntityManager.GetBuffer<RouteVehicle>(line, true).Length : 0;
            return n > 0 ? d * 60f / n : 0f;
        }

        /// <summary>Ayrıntı paneli için JSON: kip, dakika, kayıtlar.</summary>
        public static string Json(EntityManager em, Entity line)
        {
            GetRule(em, line, out int mode, out int minutes);
            LineStats st = StatsOf(line);
            var sb = new StringBuilder(160);
            sb.Append("{\"mode\":").Append(mode).Append(",\"min\":").Append(minutes);
            if (st != null)
            {
                sb.Append(",\"dep\":").Append(st.Departures).Append(",\"onTime\":").Append(st.OnTime).Append(",\"late\":").Append(st.Late)
                  .Append(",\"holds\":").Append(st.Holds).Append(",\"holdMin\":").Append(((int)math.round(st.HoldMinutes)).ToString(CultureInfo.InvariantCulture))
                  .Append(",\"reg\":").Append(Regularity(st));
                if (st.Gaps.Count > 0)
                {
                    float mean = 0f; foreach (float g in st.Gaps) mean += g;
                    sb.Append(",\"gap\":").Append((mean / st.Gaps.Count).ToString("0.#", CultureInfo.InvariantCulture));
                }
            }
            return sb.Append('}').ToString();
        }
    }
}

using System;
using System.Collections.Generic;
using Game;
using Game.City;
using Game.Common;
using Game.Economy;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TransportPlus.Systems
{
    /// <summary>
    /// Aktarma indirimi (İstanbulkart gibi): bir hattan inip ayarlanan süre içinde başka bir hatta binen yolcuya
    /// ikinci biletinin yüzde X'i geri verilir.
    ///
    /// Oyunda bilet her binişte ödenir: ResidentAISystem yolcu araca bindiğinde hattın bilet ücretini (TransportLine.m_TicketPrice)
    /// hanenin parasından alıp şehrin kasasına ekler. Bu sistem o hesaba dokunmaz; 32 karede bir araçtaki yolcuları tarar,
    /// her yolcunun son indiği zamanı ve hattı tutar. Yeni binişte süre dolmamışsa ve hat farklıysa indirim tutarını haneye
    /// geri verir ve şehrin kasasından düşer. İndirim kapalıyken (0 %) hiçbir şey yapmaz. Harmony yok.
    /// </summary>
    public partial class TransferDiscountSystem : GameSystemBase
    {
        /// <summary>Oyun günü 262144 kare: bir oyun dakikası ≈ 182 kare.</summary>
        private const float kFramesPerMinute = 262144f / 1440f;

        private struct Rider
        {
            public Entity Vehicle, Line;
            public uint Exit;
            public bool In;
        }

        private readonly Dictionary<Entity, Rider> m_Riders = new Dictionary<Entity, Rider>();
        private readonly HashSet<Entity> m_Seen = new HashSet<Entity>();
        private readonly List<Entity> m_Keys = new List<Entity>();
        private EntityQuery m_Query;
        private SimulationSystem m_Sim;
        private CitySystem m_City;
        private bool m_Logged;

        // Arayüzde gösterilen sayaç (oyun açıldığından beri)
        private static int s_Count;
        private static long s_Amount;

        internal static string StatsJson() => "{\"n\":" + s_Count + ",\"amount\":" + s_Amount + "}";

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 32;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Sim = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_City = World.GetOrCreateSystemManaged<CitySystem>();
            m_Query = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Creatures.Resident>(), ComponentType.ReadOnly<Game.Creatures.CurrentVehicle>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            });
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_Riders.Clear();
            s_Count = 0;
            s_Amount = 0;
        }

        protected override void OnUpdate()
        {
            try
            {
                Setting s = Mod.Settings;
                int pct = s != null ? math.clamp(s.TransferDiscount, 0, 100) : 0;
                if (pct <= 0)
                {
                    if (m_Riders.Count > 0) m_Riders.Clear();
                    return;
                }
                uint now = m_Sim.frameIndex;
                uint window = (uint)(math.clamp(s.TransferWindow, 10, 240) * kFramesPerMinute);

                m_Seen.Clear();
                NativeArray<Entity> creatures = m_Query.ToEntityArray(Allocator.Temp);
                NativeArray<Game.Creatures.CurrentVehicle> cvs = m_Query.ToComponentDataArray<Game.Creatures.CurrentVehicle>(Allocator.Temp);
                try
                {
                    for (int i = 0; i < creatures.Length; i++)
                    {
                        Entity line, vehicle;
                        if (!LineOf(cvs[i].m_Vehicle, out vehicle, out line)) continue;
                        Entity creature = creatures[i];
                        m_Seen.Add(creature);
                        Rider r;
                        bool had = m_Riders.TryGetValue(creature, out r);
                        if (had && r.In && r.Vehicle == vehicle) continue; // hâlâ aynı araçta
                        if (had && !r.In && r.Line != line && now - r.Exit <= window) Refund(creature, line, pct);
                        m_Riders[creature] = new Rider { Vehicle = vehicle, Line = line, In = true };
                    }
                }
                finally
                {
                    creatures.Dispose();
                    cvs.Dispose();
                }

                // inenler ve süresi geçenler
                m_Keys.Clear();
                m_Keys.AddRange(m_Riders.Keys);
                foreach (Entity k in m_Keys)
                {
                    Rider r = m_Riders[k];
                    if (r.In)
                    {
                        if (m_Seen.Contains(k)) continue;
                        r.In = false;
                        r.Exit = now;
                        m_Riders[k] = r;
                    }
                    else if (now - r.Exit > window || !EntityManager.Exists(k)) m_Riders.Remove(k);
                }
            }
            catch (Exception e)
            {
                if (!m_Logged) { m_Logged = true; Mod.log.Error(e, "Transfer discount failed; it is skipped from now on until the next city"); }
                m_Riders.Clear();
            }
        }

        /// <summary>Yolcunun aracı bir toplu taşıma hattında mı. Vagonlu araçlarda hat bilgisi öndeki araçtadır (Controller).</summary>
        private bool LineOf(Entity v, out Entity vehicle, out Entity line)
        {
            vehicle = v;
            line = Entity.Null;
            if (v == Entity.Null || !EntityManager.Exists(v)) return false;
            if (EntityManager.HasComponent<Game.Vehicles.Controller>(v))
            {
                Entity c = EntityManager.GetComponentData<Game.Vehicles.Controller>(v).m_Controller;
                if (c != Entity.Null) vehicle = c;
            }
            if (!EntityManager.HasComponent<Game.Vehicles.PublicTransport>(vehicle) || !EntityManager.HasComponent<CurrentRoute>(vehicle)) return false;
            line = EntityManager.GetComponentData<CurrentRoute>(vehicle).m_Route;
            return line != Entity.Null && EntityManager.HasComponent<TransportLine>(line);
        }

        private void Refund(Entity creature, Entity line, int pct)
        {
            int ticket = EntityManager.GetComponentData<TransportLine>(line).m_TicketPrice;
            int amount = (int)math.round(ticket * pct / 100f);
            if (amount <= 0) return;
            Entity citizen = EntityManager.GetComponentData<Game.Creatures.Resident>(creature).m_Citizen;
            if (citizen == Entity.Null || !EntityManager.HasComponent<Game.Citizens.HouseholdMember>(citizen)) return;
            Entity household = EntityManager.GetComponentData<Game.Citizens.HouseholdMember>(citizen).m_Household;
            Entity city = m_City.City;
            if (household == Entity.Null || !EntityManager.HasBuffer<Game.Economy.Resources>(household) || city == Entity.Null || !EntityManager.HasComponent<PlayerMoney>(city)) return;
            DynamicBuffer<Game.Economy.Resources> res = EntityManager.GetBuffer<Game.Economy.Resources>(household);
            EconomyUtils.AddResources(Resource.Money, amount, res);
            PlayerMoney money = EntityManager.GetComponentData<PlayerMoney>(city);
            money.Subtract(amount);
            EntityManager.SetComponentData(city, money);
            s_Count++;
            s_Amount += amount;
        }
    }
}

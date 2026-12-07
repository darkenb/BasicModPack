using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace BasicModPack
{
    // Low power on the planet you are on: one warning with a sound when supply drops under 90% of demand, again only
    // after it has recovered to 95%, so a network hovering at the edge does not repeat it.
    public static class PowerAlert
    {
        public static ConfigEntry<bool> Enabled;
        public const double Low = 0.9, Recovered = 0.95;
        static bool warned;
        static int planet;
        static float nextTick;

        public static void Reset() { warned = false; planet = 0; nextTick = 0f; }

        // Next warned state for the lowest network ratio (null: no network draws power).
        public static bool Next(bool warned, double? ratio) => ratio == null ? false : warned ? ratio < Recovered : ratio < Low;

        public static void Tick()
        {
            if (!Enabled.Value || Time.unscaledTime < nextTick) return;
            nextTick = Time.unscaledTime + 1f;
            PlanetFactory factory = GameMain.localPlanet?.factory;
            var ps = factory?.powerSystem;
            if (ps?.netPool == null) { warned = false; return; }
            if (factory.planetId != planet) { planet = factory.planetId; warned = false; }
            double? lowest = null;
            int limit = Math.Min(ps.netCursor, ps.netPool.Length);
            for (int i = 1; i < limit; i++)
            {
                PowerNetwork net = ps.netPool[i];
                if (net == null || net.id != i || net.energyRequired <= 0) continue;
                if (lowest == null || net.consumerRatio < lowest) lowest = net.consumerRatio;
            }
            bool now = Next(warned, lowest);
            if (now && !warned && factory.planet != null)
                UIRealtimeTip.Popup(Lang.F("Low power on {0}: {1}% of demand met.", factory.planet.displayName, (int)(lowest.Value * 100)), "ui-error");
            warned = now;
        }
    }

    // Interstellar stations that run out of warpers (while they have ships) or of ships: one message per station when it
    // happens, with the station's name. Checked every five seconds over all planets.
    public static class StationAlert
    {
        public static ConfigEntry<bool> Enabled;
        static HashSet<long> short_ = new HashSet<long>(), scratch = new HashSet<long>();
        static readonly List<string> news = new List<string>();
        static GameData data;
        static float nextTick;

        public static void Reset() { data = null; short_.Clear(); scratch.Clear(); news.Clear(); nextTick = 0f; }

        public static void Tick()
        {
            if (!Enabled.Value || Time.unscaledTime < nextTick) return;
            nextTick = Time.unscaledTime + 5f;
            var cur = GameMain.data;
            if (cur?.factories == null || GameMain.history == null) { Reset(); return; }
            if (cur != data) { data = cur; short_.Clear(); }
            bool warp = GameMain.history.logisticShipWarpDrive;
            scratch.Clear();
            news.Clear();
            int fLimit = Math.Min(data.factoryCount, data.factories.Length);
            for (int f = 0; f < fLimit; f++)
            {
                PlanetFactory factory = data.factories[f];
                var pool = factory?.transport?.stationPool;
                if (pool == null) continue;
                int sLimit = Math.Min(factory.transport.stationCursor, pool.Length);
                for (int i = 1; i < sLimit; i++)
                {
                    StationComponent s = pool[i];
                    if (s == null || s.id != i || !s.isStellar || s.isCollector || s.isVeinCollector) continue;
                    int ships = s.idleShipCount + s.workShipCount;
                    int kind = ships == 0 ? 1 : (warp && s.warperCount == 0 ? 2 : 0);
                    if (kind == 0) continue;
                    long key = ((long)factory.planetId << 24) | ((long)(uint)i << 2) | (long)kind;
                    scratch.Add(key);
                    if (!short_.Contains(key)) news.Add(Name(factory, s) + " (" + Lang.T(kind == 1 ? "vessels" : "warpers") + ")");
                }
            }
            var tmp = short_;
            short_ = scratch;
            scratch = tmp;
            if (news.Count == 0) return;
            int shown = Math.Min(3, news.Count);
            string list = string.Join(", ", news.GetRange(0, shown).ToArray());
            if (news.Count > 3) list = Lang.F("{0} and {1} more", list, news.Count - 3);
            UIRealtimeTip.Popup(Lang.F("Out of stock: {0}.", list), "ui-error");
        }

        static string Name(PlanetFactory factory, StationComponent s)
        {
            string name = factory.ReadExtraInfoOnEntity(s.entityId);
            return string.IsNullOrEmpty(name) ? (factory.planet?.displayName ?? ("#" + factory.planetId)) + " #" + s.id : name;
        }
    }
}

using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;

namespace BasicModPack
{
    // Auto replenish and distributor item from depot; the switches are the pack's (Plugin.Awake), PanelCopy's too.
    public static class GameTweaks
    {
        internal static ConfigEntry<bool> AutoReplenish, DepotItem, PanelCopyPaste;
        internal static bool ApplyingTemplate;
        static Harmony harmony;

        internal static void Apply()
        {
            harmony = new Harmony(Plugin.Guid + ".Game");
            harmony.PatchAll(typeof(GameTweaks));
            harmony.PatchAll(typeof(PanelCopy));
            Plugin.Log.LogInfo("Game tweaks patched (auto replenish " + AutoReplenish.Value + ", distributor item from depot " + DepotItem.Value + ", control panel copy/paste " + PanelCopyPaste.Value + ")");
        }

        internal static void Unapply()
        {
            harmony?.UnpatchSelf();
            harmony = null;
        }

        public static void Reset() { tick = 0; cursor = 0; ApplyingTemplate = false; }

        static void TurnOn(PlanetTransport t, int stationId, int dispenserId)
        {
            if (t == null) return;
            if (stationId > 0 && t.stationPool != null && stationId < t.stationPool.Length)
            {
                var s = t.stationPool[stationId];
                if (s != null && s.id == stationId && !s.isCollector && !s.isVeinCollector)
                {
                    s.droneAutoReplenish = true;
                    s.shipAutoReplenish = true;
                }
            }
            if (dispenserId > 0 && t.dispenserPool != null && dispenserId < t.dispenserPool.Length)
            {
                var d = t.dispenserPool[dispenserId];
                if (d != null && d.id == dispenserId) d.courierAutoReplenish = true;
            }
        }

        // New buildings: Init clears the switches.
        [HarmonyPostfix, HarmonyPatch(typeof(PlanetTransport), nameof(PlanetTransport.NewStationComponent))]
        static void NewStation(PlanetTransport __instance, StationComponent __result)
        {
            if (AutoReplenish.Value && __result != null) TurnOn(__instance, __result.id, 0);
        }

        [HarmonyPostfix, HarmonyPatch(typeof(PlanetTransport), nameof(PlanetTransport.NewDispenserComponent))]
        static void NewDispenser(PlanetTransport __instance, int __result)
        {
            if (AutoReplenish.Value) TurnOn(__instance, 0, __result);
        }

        // Copied buildings and blueprints: the copied settings overwrite the switches; the game fills right after this.
        // Skipped during StationTemplates.Apply so a template's saved auto-replenish choice is preserved.
        [HarmonyPostfix, HarmonyPatch(typeof(BuildingParameters), nameof(BuildingParameters.ApplyPrebuildParametersToEntity))]
        static void Copied(int entityId, PlanetFactory factory)
        {
            if (!AutoReplenish.Value || ApplyingTemplate || factory?.entityPool == null || entityId <= 0 || entityId >= factory.entityPool.Length) return;
            TurnOn(factory.transport, factory.entityPool[entityId].stationId, factory.entityPool[entityId].dispenserId);
        }

        // Saved buildings.
        [HarmonyPostfix, HarmonyPatch(typeof(PlanetTransport), nameof(PlanetTransport.Import))]
        static void Loaded(PlanetTransport __instance)
        {
            if (!AutoReplenish.Value || __instance == null) return;
            for (int i = 1; i < __instance.stationCursor; i++) TurnOn(__instance, i, 0);
            for (int i = 1; i < __instance.dispenserCursor; i++) TurnOn(__instance, 0, i);
        }

        // The game fills from the inventory when a building is placed, pasted or its window opens. Windows of stations on
        // other planets (opened from a station list) would take from the inventory too: only the planet you are on fills.
        [HarmonyPrefix, HarmonyPatch(typeof(PlanetFactory), nameof(PlanetFactory.EntityAutoReplenishIfNeeded))]
        static bool EntityFill(PlanetFactory __instance) => !AutoReplenish.Value || IsLocal(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(PlanetFactory), nameof(PlanetFactory.StationAutoReplenishIfNeeded))]
        static bool StationFill(PlanetFactory __instance) => !AutoReplenish.Value || IsLocal(__instance);

        static bool IsLocal(PlanetFactory f) => f != null && f.planet != null && f.planet == GameMain.localPlanet;

        // Keeps topping up on the planet you are on, one building every few ticks (stations first, then distributors),
        // so drones lost later or bought later reach every building without opening it. Silent: no popup per building.
        public const int TicksPerBuilding = 6;
        static int tick, cursor;

        [HarmonyPostfix, HarmonyPatch(typeof(GameMain), "FixedUpdate")]
        static void Step()
        {
            if (!AutoReplenish.Value || !GameMain.isRunning || GameMain.isPaused || DSPGame.IsMenuDemo || ++tick < TicksPerBuilding) return;
            tick = 0;
            var data = GameMain.data;
            var player = data?.mainPlayer;
            var f = data?.localPlanet?.factory;
            var package = player?.package;
            if (f?.transport == null || package == null || !player.isAlive || data.guideRunning) return;
            var t = f.transport;
            if (t.stationCursor <= 1 && t.dispenserCursor <= 1) return;
            cursor = NextSlot(cursor, t.stationCursor, t.dispenserCursor);
            if (cursor <= 0) return;
            if (cursor < t.stationCursor)
            {
                if (t.stationPool == null || cursor >= t.stationPool.Length) return;
                var s = t.stationPool[cursor];
                if (s == null || s.id != cursor || s.isCollector || s.isVeinCollector) return;
                if (s.droneAutoReplenish && s.workDroneDatas != null)
                    s.idleDroneCount += Take(package, 5001, s.workDroneDatas.Length - s.idleDroneCount - s.workDroneCount);
                if (s.isStellar && s.shipAutoReplenish && s.workShipDatas != null)
                    s.idleShipCount += Take(package, 5002, Math.Min(64, s.workShipDatas.Length) - s.idleShipCount - s.workShipCount);
            }
            else
            {
                int id = cursor - t.stationCursor;
                if (t.dispenserPool == null || id <= 0 || id >= t.dispenserCursor || id >= t.dispenserPool.Length) return;
                var d = t.dispenserPool[id];
                if (d == null || d.id != id || !d.courierAutoReplenish || d.workCourierDatas == null) return;
                d.idleCourierCount += Take(package, 5003, d.workCourierDatas.Length - d.idleCourierCount - d.workCourierCount);
            }
        }

        // Slots 1..stations-1 are stations, stations+1..stations+dispensers-1 distributors (each pool starts at id 1).
        // Returns 0 when neither pool contains an entry.
        public static int NextSlot(int cursor, int stations, int dispensers)
        {
            if (stations <= 1 && dispensers <= 1) return 0;
            int total = stations + dispensers;
            if (cursor < 0 || cursor >= total) cursor = 0;
            cursor++;
            if (cursor >= total) cursor = 1;
            if (cursor == stations) cursor = cursor + 1 >= total ? 1 : cursor + 1;
            if (cursor == stations) return 0;
            return cursor;
        }

        static int Take(StorageComponent package, int item, int missing)
        {
            if (missing <= 0 || package.GetItemCount(item) <= 0) return 0;
            int id = item, count = missing;
            package.TakeTailItems(ref id, ref count, out _);
            return id == item && count > 0 ? count : 0;
        }

        // The game guesses a distributor's item from its depot only while the item is empty, but a copied distributor
        // already has the copied item by then. Clearing it lets the game's guess (and DeliveryItemChain's) run as for a new one.
        [HarmonyPrefix, HarmonyPatch(typeof(PlanetFactory), nameof(PlanetFactory.OnAddonBuilt))]
        static void AddonBuilt(PlanetFactory __instance, int entityId)
        {
            if (!DepotItem.Value || __instance?.entityPool == null || __instance.transport?.dispenserPool == null) return;
            if (entityId <= 0 || entityId >= __instance.entityPool.Length) return;
            int id = __instance.entityPool[entityId].dispenserId;
            var d = id > 0 && id < __instance.transport.dispenserPool.Length ? __instance.transport.dispenserPool[id] : null;
            if (d == null || d.id != id || d.storage == null) return;
            if (ShouldRepick(d.filter, DepotItems(d.storage))) d.filter = 0;
        }

        // Every item kind in the depot stack from the distributor's box down, as the game's GuessFilter walks it.
        static List<int> DepotItems(StorageComponent top)
        {
            var items = new List<int>();
            var bottom = top.bottomStorage;
            for (var s = top; s != null; s = s == bottom ? null : s.previousStorage)
                for (int i = 0; i < s.size && s.grids != null && i < s.grids.Length; i++)
                {
                    int item = s.grids[i].itemId;
                    if (item > 0 && s.grids[i].count > 0 && !items.Contains(item)) items.Add(item);
                }
            return items;
        }

        // Keep a copied item the depot already holds; an empty depot keeps the copied item too.
        public static bool ShouldRepick(int filter, List<int> depot) => filter > 0 && depot.Count > 0 && !depot.Contains(filter);
    }
}

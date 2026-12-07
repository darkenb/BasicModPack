using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Bootstrap;
using UnityEngine;

namespace BasicModPack
{
    // One-time actions on the buildings within the mecha's construction range. Each returns the line the panel shows.
    public static class RangeActions
    {
        public const string NotLanded = "Land on a planet first.";
        static readonly int[] AirlessThermalFuels = { 1801, 6217, 6216, 5206 };  // GenesisBook thermal fuels allowed without oxygen (gas 7019)
        static bool? hasGenesisBook;

        static bool HasGenesisBook() =>
            hasGenesisBook ?? (hasGenesisBook = Chainloader.PluginInfos != null && Chainloader.PluginInfos.ContainsKey("org.LoShin.GenesisBook")).Value;

        // Returns true if package can accept at least `need` units of `itemId` without dropping overflow onto the ground.
        public static bool HasRoomFor(StorageComponent pkg, int itemId, int need = 1, int stackSize = 0)
        {
            if (need <= 0) return true;
            if (pkg?.grids == null || itemId <= 0) return false;
            int limit = Math.Min(pkg.size, pkg.grids.Length);
            long room = 0;
            for (int i = 0; i < limit; i++)
            {
                var g = pkg.grids[i];
                if (g.itemId == itemId && g.count < g.stackSize)
                {
                    room += g.stackSize - g.count;
                    if (room >= need) return true;
                }
                else if (g.itemId == 0 && (g.filter == 0 || g.filter == itemId))
                {
                    int cap = g.stackSize > 0 ? g.stackSize : (stackSize > 0 ? stackSize : (stackSize = Math.Max(1, LDB.items?.Select(itemId)?.StackSize ?? 1)));
                    room += cap;
                    if (room >= need) return true;
                }
            }
            return false;
        }

        // Caps generator refuel amount so neither short fuelCount nor short fuelInc (up to 10 pts/item) can overflow,
        // and respects BUG_Reclamation's Incinerator (fuelMask == 32) 1000-point buffer cap.
        public static int SafeFuelTake(int stackSize, int fuelCount, int fuelInc, int fuelMask)
        {
            if (stackSize <= 0) return 0;
            int count = Math.Max(0, fuelCount);
            int inc = Math.Max(0, fuelInc);
            int cap = fuelMask == 32 ? Math.Min(stackSize, 1000) : stackSize;
            int byCount = Math.Min(cap, short.MaxValue) - count;
            int byInc = (short.MaxValue - inc) / 10;
            return Math.Max(0, Math.Min(byCount, byInc));
        }

        public static bool ThermalFuelAllowed(int fuelId, bool genesisBook, bool hasOxygen) =>
            !genesisBook || hasOxygen || Array.IndexOf(AirlessThermalFuels, fuelId) >= 0;

        // The player and the factory of the planet they stand on, with the range check; false when not on a planet.
        static bool Here(out Player player, out PlanetFactory factory, out Func<Vector3, bool> inRange)
        {
            player = GameMain.mainPlayer;
            factory = player?.factory;
            inRange = null;
            if (factory == null || GameMain.localPlanet?.factory != factory || player.package == null || player.mecha == null) return false;
            float range2 = player.mecha.buildArea * player.mecha.buildArea;
            Vector3 at = player.position;
            inRange = pos => (pos - at).sqrMagnitude <= range2;
            return true;
        }

        // Takes up to want of item from the inventory; returns how many came, with their proliferator points.
        static int Take(Player player, int item, int want, out int inc)
        {
            inc = 0;
            if (want <= 0) return 0;
            int id = item, count = want;
            player.package.TakeTailItems(ref id, ref count, out inc);
            return id == item ? count : 0;
        }

        // Drones, ships and warpers into the stations in range, up to each one's capacity (the game does this only when building).
        public static string FillStations()
        {
            if (!Here(out var player, out var factory, out var inRange)) return Lang.T(NotLanded);
            var pool = factory.transport?.stationPool;
            if (pool == null || factory.entityPool == null || GameMain.history == null) return Lang.T("Stations: nothing to fill (full, or none in your inventory).");
            bool warp = GameMain.history.logisticShipWarpDrive;
            int drones = 0, ships = 0, warpers = 0, stations = 0;
            int limit = Math.Min(factory.transport.stationCursor, pool.Length);
            for (int i = 1; i < limit; i++)
            {
                StationComponent s = pool[i];
                if (s == null || s.id != i || s.isCollector || s.isVeinCollector) continue;
                if (s.entityId <= 0 || s.entityId >= factory.entityPool.Length || !inRange(factory.entityPool[s.entityId].pos)) continue;
                int before = drones + ships + warpers;
                if (s.workDroneDatas != null)
                {
                    int n = Take(player, 5001, s.workDroneDatas.Length - s.workDroneCount - s.idleDroneCount, out _);
                    s.idleDroneCount += n;
                    drones += n;
                }
                if (s.isStellar)
                {
                    if (s.workShipDatas != null)
                    {
                        int shipCap = Math.Min(64, s.workShipDatas.Length);
                        int n = Take(player, 5002, shipCap - s.workShipCount - s.idleShipCount, out _);
                        s.idleShipCount += n;
                        ships += n;
                    }
                    if (warp)
                    {
                        int n = Take(player, 1210, s.warperMaxCount - s.warperCount, out _);
                        s.warperCount += n;
                        warpers += n;
                    }
                }
                if (drones + ships + warpers > before) stations++;
            }
            return stations == 0 ? Lang.T("Stations: nothing to fill (full, or none in your inventory).") : Lang.F("Stations: {0} filled with {1} drones, {2} vessels, {3} warpers.", stations, drones, ships, warpers);
        }

        // Fuel for the burning generators in range: tops up the fuel they hold, or gives an empty one the fuel you carry most of.
        public static string FuelGenerators()
        {
            if (!Here(out var player, out var factory, out var inRange)) return Lang.T(NotLanded);
            var pool = factory.powerSystem?.genPool;
            if (pool == null || factory.entityPool == null || ItemProto.fuelNeeds == null) return Lang.T("Generators: nothing to fuel (full, or no fitting fuel carried).");
            bool gb = HasGenesisBook();
            var gas = factory.planet?.gasItems;
            bool hasOxygen = gas != null && Array.IndexOf(gas, 7019) >= 0;
            int filled = 0, items = 0;
            int limit = Math.Min(factory.powerSystem.genCursor, pool.Length);
            for (int i = 1; i < limit; i++)
            {
                ref PowerGeneratorComponent g = ref pool[i];
                if (g.id != i || g.fuelMask <= 0 || g.fuelMask >= ItemProto.fuelNeeds.Length || g.gamma || g.wind || g.photovoltaic) continue;
                if (g.entityId <= 0 || g.entityId >= factory.entityPool.Length || !inRange(factory.entityPool[g.entityId].pos)) continue;
                bool empty = g.fuelCount <= 0 || g.fuelId == 0;
                int fuel = empty ? 0 : g.fuelId;
                short mask = g.fuelMask;
                if (fuel == 0)
                {
                    var fuels = ItemProto.fuelNeeds[mask];
                    if (fuels == null) continue;
                    fuel = Most(fuels, id => (mask == 1 && !ThermalFuelAllowed(id, gb, hasOxygen)) ? 0 : player.package.GetItemCount(id));
                    if (fuel == 0) continue;
                }
                else if (mask == 1 && !ThermalFuelAllowed(fuel, gb, hasOxygen)) continue;
                if (fuel <= 0 || fuel > short.MaxValue) continue;
                ItemProto proto = LDB.items.Select(fuel);
                int want = SafeFuelTake(proto?.StackSize ?? 0, g.fuelCount, g.fuelInc, g.fuelMask);
                int n = Take(player, fuel, want, out int inc);
                if (n == 0) continue;
                int safeInc = Math.Max(0, Math.Min(short.MaxValue, inc));
                if (empty) g.SetNewFuel(fuel, (short)Math.Min(short.MaxValue, n), (short)safeInc);
                else
                {
                    g.fuelCount = (short)Math.Min(short.MaxValue, Math.Max(0, (int)g.fuelCount) + n);
                    g.fuelInc = (short)Math.Min(short.MaxValue, Math.Max(0, (int)g.fuelInc) + safeInc);
                }
                filled++;
                items += n;
            }
            return filled == 0 ? Lang.T("Generators: nothing to fuel (full, or no fitting fuel carried).") : Lang.F("Generators: {0} fuelled with {1} items.", filled, items);
        }

        // The fuel among ids that count gives most of; 0 when none.
        public static int Most(int[] ids, Func<int, int> count)
        {
            int best = 0, most = 0;
            foreach (int id in ids)
            {
                int c = count(id);
                if (c > most) { most = c; best = id; }
            }
            return best;
        }

        // Builds removable Dark Fog base ruin IDs without vanilla GetRemovableDFGBaseRuinIds()'s early `break` bugs.
        static HashSet<int> RemovableBaseRuins(PlanetFactory factory)
        {
            var removable = new HashSet<int>();
            int rLimit = factory.ruinPool != null ? Math.Min(factory.ruinCursor, factory.ruinPool.Length) : 0;
            for (int i = 1; i < rLimit; i++)
                if (factory.ruinPool[i].id == i && factory.ruinPool[i].modelIndex == 406) removable.Add(i);
            if (removable.Count == 0) return removable;
            var bases = factory.enemySystem?.bases;
            if (bases?.buffer != null)
            {
                int bLimit = Math.Min(bases.cursor, bases.buffer.Length);
                for (int j = 1; j < bLimit; j++)
                {
                    var b = bases.buffer[j];
                    if (b != null && b.id == j && b.ruinId > 0 && factory.enemySystem.CheckBaseCanRemoved(j) > 0)
                        removable.Remove(b.ruinId);
                }
            }
            var genPool = factory.powerSystem?.genPool;
            if (genPool != null)
            {
                int gLimit = Math.Min(factory.powerSystem.genCursor, genPool.Length);
                for (int k = 1; k < gLimit; k++)
                {
                    ref PowerGeneratorComponent g = ref genPool[k];
                    if (g.id == k && g.geothermal && g.baseRuinId != 0) removable.Remove(g.baseRuinId);
                }
            }
            var pbPool = factory.prebuildPool;
            var descs = PlanetFactory.PrefabDescByModelIndex;
            if (pbPool != null && descs != null)
            {
                int pLimit = Math.Min(factory.prebuildCursor, pbPool.Length);
                for (int l = 1; l < pLimit; l++)
                {
                    ref PrebuildData pb = ref pbPool[l];
                    if (pb.id == l && pb.modelIndex > 0 && pb.modelIndex < descs.Length && descs[pb.modelIndex] != null
                        && descs[pb.modelIndex].geothermal && pb.parameters != null && pb.parameters.Length > 0 && pb.parameters[0] != 0)
                        removable.Remove(pb.parameters[0]);
                }
            }
            return removable;
        }

        // Rubble of destroyed buildings, and Dark Fog base remains the game allows to clear (as when a blueprint is placed on them).
        public static string ClearRuins()
        {
            if (!Here(out _, out var factory, out var inRange)) return Lang.T(NotLanded);
            if (factory.ruinPool == null) return Lang.T("Ruins: none in range.");
            var removableBases = RemovableBaseRuins(factory);
            HashSet<int> removed = null;
            int cleared = 0;
            int limit = Math.Min(factory.ruinCursor, factory.ruinPool.Length);
            for (int i = 1; i < limit; i++)
            {
                RuinData r = factory.ruinPool[i];
                if (r.id != i || !inRange(r.pos) || (r.modelIndex == 406 && !removableBases.Contains(i))) continue;
                factory.RemoveRuinWithComponet(i);
                (removed ?? (removed = new HashSet<int>())).Add(i);
                cleared++;
            }
            if (removed != null && factory.prebuildPool != null)
            {
                int pLimit = Math.Min(factory.prebuildCursor, factory.prebuildPool.Length);
                for (int p = 1; p < pLimit; p++)
                    if (factory.prebuildPool[p].id == p && factory.prebuildPool[p].ruinId > 0 && removed.Contains(factory.prebuildPool[p].ruinId))
                        factory.prebuildPool[p].ruinId = 0;
            }
            return cleared == 0 ? Lang.T("Ruins: none in range.") : Lang.F("Ruins: {0} cleared.", cleared);
        }

        // Every storage in range opens slots slots to sorters (the red bar); 0 lifts the limit.
        public static string StorageLimit(string value)
        {
            if (!Here(out _, out var factory, out var inRange)) return Lang.T(NotLanded);
            if (!int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int slots) || slots < 0)
                return Lang.T("Storage limit: type the number of open slots first (0 removes the limit).");
            var pool = factory.factoryStorage?.storagePool;
            if (pool == null || factory.entityPool == null) return Lang.T("Storage limit: no storage in range.");
            int set = 0;
            int limit = Math.Min(factory.factoryStorage.storageCursor, pool.Length);
            for (int i = 1; i < limit; i++)
            {
                StorageComponent s = pool[i];
                if (s == null || s.id != i || s.entityId <= 0 || s.entityId >= factory.entityPool.Length) continue;
                if (factory.entityPool[s.entityId].battleBaseId != 0 || !inRange(factory.entityPool[s.entityId].pos)) continue;
                s.SetBans(slots == 0 ? 0 : s.size - slots);
                s.NotifyStorageChange();
                set++;
            }
            return set == 0 ? Lang.T("Storage limit: no storage in range.") : slots == 0 ? Lang.F("Storage limit: removed on {0} storages.", set) : Lang.F("Storage limit: {0} storages open {1} slots each.", set, slots);
        }
    }
}

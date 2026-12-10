using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace BasicModPack
{
    // GenesisBook's large water pump (model 808) is a recoloured fractionator (model 119), which has three belt ports.
    // GenesisBook keeps only the first, so the two side ports are decoration. This gives them back and makes them real
    // outputs: a belt on a side port gets the pump's product by the same rule as the main port (same item, same stack
    // per tick). The pump's production is shared: more belts do not make it pump faster. Always on, nothing is saved:
    // the side connections are the game's own entity connections, read back on load.
    public static class PumpOutputs
    {
        const int PumpModel = 808, SourceModel = 119;

        // minerId -> belt entity per port (index = port; 0 unused, the main port is the miner's own insertTarget).
        // Inner arrays are replaced, never changed in place: factory threads read them while the main thread builds.
        // cursor: which output gets the next stack, per minerId; written only by the thread that updates that miner.
        sealed class Targets { public int[][] byMiner = new int[0][]; public int[] cursor = new int[0]; }
        static ConditionalWeakTable<PlanetFactory, Targets> targets = new ConditionalWeakTable<PlanetFactory, Targets>();

        static Harmony harmony;
        static bool portsRestored;

        public static void Apply()
        {
            harmony = new Harmony(Plugin.Guid + ".Pump");
            harmony.PatchAll(typeof(PumpOutputs));
        }

        public static void Unapply()
        {
            harmony?.UnpatchSelf();
            harmony = null;
        }

        // GenesisBook sets the pump's single port while loading protos; give the fractionator's ports back before play.
        static void RestorePorts()
        {
            if (portsRestored) return;
            var pump = LDB.models?.Select(PumpModel)?.prefabDesc;
            var source = LDB.models?.Select(SourceModel)?.prefabDesc;
            if (pump == null || source == null || pump.minerType != EMinerType.Water || source.portPoses == null || pump.portPoses == null) return;
            portsRestored = true;
            if (pump.portPoses.Length >= source.portPoses.Length || pump.portPoses.Length == 0) return;
            if ((pump.portPoses[0].position - source.portPoses[0].position).sqrMagnitude > 0.0001f)
            {
                Plugin.Log.LogWarning("Pump side outputs: the large pump's main port is not the fractionator's first port; left as it is.");
                return;
            }
            pump.portPoses = (Pose[])source.portPoses.Clone();
            Plugin.Log.LogInfo("Pump side outputs: large water pump has " + pump.portPoses.Length + " belt outputs");
        }

        static bool IsPump(PlanetFactory f, int entityId, out int minerId)
        {
            minerId = 0;
            if (f?.entityPool == null || entityId <= 0 || entityId >= f.entityCursor) return false;
            ref var e = ref f.entityPool[entityId];
            if (e.id != entityId || e.modelIndex != PumpModel || e.stationId != 0) return false;
            minerId = e.minerId;
            return minerId > 0;
        }

        static void Set(PlanetFactory f, int minerId, int port, int belt)
        {
            if (port < 1 || port >= 16) return;
            var t = targets.GetOrCreateValue(f);
            var all = t.byMiner;
            if (minerId >= all.Length)
            {
                if (belt == 0) return;
                var grown = new int[Math.Max(minerId + 1, all.Length * 2)][];
                Array.Copy(all, grown, all.Length);
                all = grown;
            }
            var old = all[minerId];
            var next = new int[Math.Max(port + 1, old?.Length ?? 0)];
            if (old != null) Array.Copy(old, next, old.Length);
            next[port] = belt;
            all[minerId] = Array.Exists(next, b => b != 0) ? next : null;
            if (t.cursor.Length < all.Length)
            {
                var c = new int[all.Length];
                Array.Copy(t.cursor, c, t.cursor.Length);
                t.cursor = c;
            }
            t.byMiner = all;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(GameMain), nameof(GameMain.Begin))]
        static void OnBegin()
        {
            try
            {
                RestorePorts();
                targets = new ConditionalWeakTable<PlanetFactory, Targets>();
                var data = GameMain.data;
                if (data?.factories == null) return;
                for (int i = 0; i < data.factoryCount; i++)
                {
                    var f = data.factories[i];
                    var miners = f?.factorySystem?.minerPool;
                    if (miners == null) continue;
                    for (int m = 1; m < f.factorySystem.minerCursor; m++)
                    {
                        if (miners[m].id != m || !IsPump(f, miners[m].entityId, out _)) continue;
                        bool side = false;
                        for (int port = 1; port < 3; port++)
                        {
                            f.ReadObjectConn(miners[m].entityId, port, out bool isOutput, out int other, out _);
                            if (!isOutput || other <= 0 || f.entityPool[other].beltId <= 0) continue;
                            Set(f, m, port, other);
                            side |= miners[m].insertTarget == other;
                        }
                        // Saves from 1.3.1 test builds: a side belt built later took over the main output. Give the main
                        // output back to the main port's belt (or none), so existing pumps need no rebuilding.
                        f.ReadObjectConn(miners[m].entityId, 0, out bool mainOut, out int main, out _);
                        if (!mainOut || main <= 0 || f.entityPool[main].beltId <= 0) main = 0;
                        if (miners[m].insertTarget != main && (main > 0 || side)) miners[m].insertTarget = main;
                    }
                }
            }
            catch (Exception e) { Plugin.Log.LogError("Pump side outputs: " + e); }
        }

        // A belt taking from a side port: remember it, and keep the game from making it the pump's main output.
        [HarmonyPrefix, HarmonyPatch(typeof(PlanetFactory), nameof(PlanetFactory.ApplyInsertTarget))]
        static bool OnInsertTarget(PlanetFactory __instance, int entityId, int insertTarget, int slotId)
        {
            if (slotId < 1 || !IsPump(__instance, entityId, out int minerId)) return true;
            Set(__instance, minerId, slotId, insertTarget > 0 ? insertTarget : 0);
            return false;
        }

        // A new belt at a side port is made the miner's output straight from the belt's setup, not through
        // ApplyInsertTarget: catch it here so it does not replace the main port's belt.
        [HarmonyPrefix, HarmonyPatch(typeof(FactorySystem), nameof(FactorySystem.SetMinerInsertTarget))]
        static bool OnMinerTarget(FactorySystem __instance, int minerId, int insertTarget)
        {
            var f = __instance.factory;
            if (insertTarget <= 0 || minerId <= 0 || minerId >= __instance.minerCursor) return true;
            int entityId = __instance.minerPool[minerId].entityId;
            if (!IsPump(f, entityId, out _)) return true;
            for (int port = 1; port < 3; port++)
            {
                f.ReadObjectConn(entityId, port, out _, out int other, out _);
                if (other != insertTarget) continue;
                Set(f, minerId, port, insertTarget);
                return false;
            }
            return true;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(PlanetFactory), nameof(PlanetFactory.ApplyEntityDisconnection))]
        static void OnDisconnect(PlanetFactory __instance, int otherEntityId, int removingEntityId, int otherSlotId)
        {
            if (otherSlotId < 1 || !IsPump(__instance, otherEntityId, out int minerId)) return;
            var t = targets.GetOrCreateValue(__instance).byMiner;
            var ports = minerId < t.Length ? t[minerId] : null;
            if (ports != null && otherSlotId < ports.Length && ports[otherSlotId] == removingEntityId) Set(__instance, minerId, otherSlotId, 0);
        }

        // A removed pump's id is reused by the next miner: forget its side belts.
        [HarmonyPrefix, HarmonyPatch(typeof(FactorySystem), nameof(FactorySystem.RemoveMinerComponent))]
        static void OnRemoveMiner(FactorySystem __instance, int id)
        {
            var f = __instance.factory;
            if (f == null || !targets.TryGetValue(f, out var t) || id <= 0 || id >= t.byMiner.Length || t.byMiner[id] == null) return;
            var all = (int[][])t.byMiner.Clone();
            all[id] = null;
            t.byMiner = all;
        }

        // A pump with side belts: the game's own output is held back (insertTarget 0 for the update) and the product goes
        // out here instead: every connected port gets up to the game's one stack per tick. A full belt is skipped,
        // so the whole production is split evenly over the belts that can take it.
        [HarmonyPrefix, HarmonyPatch(typeof(MinerComponent), nameof(MinerComponent.InternalUpdate))]
        static void BeforeUpdate(ref MinerComponent __instance, PlanetFactory factory, out int __state)
        {
            __state = -1;
            if (__instance.type != EMinerType.Water || factory == null || !targets.TryGetValue(factory, out var t)) return;
            var all = t.byMiner;
            if (__instance.id <= 0 || __instance.id >= all.Length || all[__instance.id] == null) return;
            __state = __instance.insertTarget;
            __instance.insertTarget = 0;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(MinerComponent), nameof(MinerComponent.InternalUpdate))]
        static void AfterUpdate(ref MinerComponent __instance, PlanetFactory factory, float miningSpeed, int __state)
        {
            if (__state < 0) return;
            __instance.insertTarget = __state;
            if (__instance.productCount <= 0 || __instance.productId <= 0 || __instance.period <= 0) return;
            if (!targets.TryGetValue(factory, out var t)) return;
            var all = t.byMiner;
            var cursor = t.cursor;
            int id = __instance.id;
            var sides = id < all.Length ? all[id] : null;
            if (sides == null || id >= cursor.Length) return;
            double perSecond = 36000000.0 / __instance.period * miningSpeed;
            int stack = Mathf.Clamp((int)(perSecond - 0.009999999776482582) / 1800 + 1, 1, 4);
            var pool = factory.entityPool;
            int n = sides.Length;  // port 0 is the main one, the rest are side ports
            // Every port gets up to one stack per tick (as the game gives its single port); the starting port turns each
            // tick so a short supply is shared evenly.
            int first = cursor[id] % n;
            for (int k = 0; k < n && __instance.productCount > 0; k++)
            {
                int port = (first + k) % n;
                int belt = port == 0 ? __state : sides[port];
                if (belt <= 0 || belt >= pool.Length || pool[belt].id != belt || pool[belt].beltId <= 0) continue;
                int count = Math.Min(__instance.productCount, stack);
                __instance.productCount -= factory.InsertInto(belt, 0, __instance.productId, (byte)count, (byte)0, out byte _);
            }
            cursor[id] = (first + 1) % n;
        }
    }
}

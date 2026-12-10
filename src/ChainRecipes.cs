using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace BasicModPack
{
    // The replicator makes a missing input along the way (chain production) with one fixed recipe per item, the item's
    // `handcraft`. With this switch on, an item's handcraft becomes, among every unlocked handcraftable recipe that makes it
    // (the game's and any mod's, read live from the recipe table), the one that can make the most from what you carry,
    // counting inputs the chain makes on the way (Obtainable).
    // A score depends on what you carry, on the items above it in the chain (never made from, or the planner loops) and on
    // the choices made earlier in the same pass, in a fixed order, so recipes that feed each other cannot flip back and
    // forth (a tie keeps the current one). The choice is made before the replicator plans a recipe and stays fixed while it
    // plans, so the check and the queued tasks always agree. Switched off, every item gets back the recipe it had.
    public static class ChainRecipes
    {
        public static ConfigEntry<bool> Enabled;
        public static ConfigEntry<bool> IncludeAllRecipes;
        public const int MaxSimulationRounds = 64;
        // Incremented whenever AddTask completes (or RestoreAll runs) so UI caches refresh on real queue edits without
        // thrashing on every active craft's count-- tick.
        public static int QueueChangeSeq;

        class Swap { public RecipeProto Original, Set; public int OriginalCount; }
        struct MakerEntry { public RecipeProto Recipe; public bool UsesDarkFog; }
        struct StockUndo { public int Id; public long Prev; public bool Had; }
        struct SimKey : IEquatable<SimKey>
        {
            public int RecipeId;
            public bool IgnoreQueue;
            public bool Equals(SimKey other) => RecipeId == other.RecipeId && IgnoreQueue == other.IgnoreQueue;
            public override bool Equals(object obj) => obj is SimKey other && Equals(other);
            public override int GetHashCode() => (RecipeId * 397) ^ (IgnoreQueue ? 1 : 0);
        }
        struct SimItemKey : IEquatable<SimItemKey>
        {
            public int RecipeId, ItemId;
            public bool Equals(SimItemKey other) => RecipeId == other.RecipeId && ItemId == other.ItemId;
            public override bool Equals(object obj) => obj is SimItemKey other && Equals(other);
            public override int GetHashCode() => (RecipeId * 397) ^ ItemId;
        }
        struct SimEntry { public int Cap, Value; }
        sealed class InputDisplayEntry { public int[] Counts; public bool[] Enough; }

        static readonly List<RecipeProto> EmptyRecipes = new List<RecipeProto>(0);
        static readonly Dictionary<int, Swap> swaps = new Dictionary<int, Swap>();
        static readonly Dictionary<int, int> chosenIn = new Dictionary<int, int>();  // item -> pass of its last choice
        static readonly Dictionary<int, long> have = new Dictionary<int, long>();   // what the replicator can draw on
        static readonly Dictionary<int, RecipeProto> refinedChoice = new Dictionary<int, RecipeProto>();
        static readonly Dictionary<int, List<RecipeProto>> candCache = new Dictionary<int, List<RecipeProto>>();
        static readonly Dictionary<int, List<RecipeProto>> singleCache = new Dictionary<int, List<RecipeProto>>();
        static readonly Dictionary<int, long> simBaseStock = new Dictionary<int, long>();
        static readonly Dictionary<int, long> simWorkStock = new Dictionary<int, long>();
        static readonly List<StockUndo> simUndo = new List<StockUndo>(128);
        static readonly List<ChainPlanner.StockUndo> planUndo = new List<ChainPlanner.StockUndo>(128);
        static readonly Dictionary<SimKey, SimEntry> simCache = new Dictionary<SimKey, SimEntry>();
        static readonly Dictionary<int, SimEntry> jointSingleCache = new Dictionary<int, SimEntry>();
        static readonly Dictionary<SimItemKey, SimEntry> simItemCache = new Dictionary<SimItemKey, SimEntry>();
        static readonly Dictionary<int, InputDisplayEntry> simInputCache = new Dictionary<int, InputDisplayEntry>();
        static long jointSingleHash = long.MinValue, jointSingleQStamp = long.MinValue;
        static int jointSingleCandGen = -1;
        static bool jointSingleAllRecipes = true;

        // Reusable scratch containers for Scores / ObtainableCore (single-threaded Unity main thread, non-reentrant).
        static readonly Dictionary<int, long> scoreMemo = new Dictionary<int, long>(256);
        static readonly Dictionary<int, long> scoreSoftMemo = new Dictionary<int, long>(128);
        static readonly Dictionary<int, int> scoreEvalCount = new Dictionary<int, int>(128);
        static readonly Dictionary<int, int> scorePathDepth = new Dictionary<int, int>(32);
        static readonly HashSet<int> scoreOnPath = new HashSet<int>();
        static bool scoreScratchInUse;

        static Dictionary<int, List<MakerEntry>> makers;
        static RecipeProto[] indexed;
        static int depth, pass, passFrame = int.MinValue, lastRecipeId, refinedRecipe;
        static int candCacheFrame = int.MinValue, candCacheUnlockCount = -1, candCacheHandcraftSig, candCacheGen, lastVisitedCandGen = -1;
        static int simStockFrame = int.MinValue, simNoQueueStockFrame = int.MinValue, simChangeSeq = -1, simCandGen = -1, simStateVersion = 1;
        static long stockHash, lastVisitedStockHash = long.MinValue, lastQueueStamp = long.MinValue;
        static long refinedStockHash = long.MinValue, refinedQueueStamp = long.MinValue;
        static long simQueueStamp = long.MinValue, simStockHash = long.MinValue, simNoQueueStockHash = long.MinValue;
        static bool lastAllRecipes = true, lastVisitedAllRecipes = true, candCacheAllRecipes = true;
        static bool simAllRecipes = true, simEnabled = true, simBaseIsNoQueue;
        static bool warned;
        static bool deliveryChecked, deliveryModLoaded;
        static ConfigEntry<bool> useLogisticSlots;
        const int RefineCap = 99998;
        const int StockRefreshIntervalFrames = 12;
        const int MaxCycleReevals = 2;

        static bool HasDeliverySlotsTweaks()
        {
            if (!deliveryChecked)
            {
                deliveryChecked = true;
                try
                {
                    deliveryModLoaded = Chainloader.PluginInfos != null && Chainloader.PluginInfos.ContainsKey("starfi5h.plugin.DeliverySlotsTweaks");
                    if (deliveryModLoaded)
                    {
                        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                        {
                            var t = asm.GetType("DeliverySlotsTweaks.Plugin", false);
                            if (t == null) continue;
                            useLogisticSlots = t.GetField("UseLogisticSlots", AccessTools.all)?.GetValue(null) as ConfigEntry<bool>;
                            break;
                        }
                    }
                }
                catch (Exception) { deliveryModLoaded = false; useLogisticSlots = null; }
            }
            return deliveryModLoaded && (useLogisticSlots == null || useLogisticSlots.Value);
        }

        static bool AllRecipesActive => IncludeAllRecipes == null || IncludeAllRecipes.Value;

        public static void Apply(Harmony harmony) => harmony.PatchAll(typeof(ChainRecipes));

        // Every way the replicator plans a recipe (the queue, its counts, the tree's red marks, other mods' buttons) starts here.
        // __state: 0 = skipped (re-entrant or disabled), 1 = read-only plan, 2 = AddTask or test package (invalidates caches on exit).
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.AddTask))]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.TryAddTask))]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.PredictTaskCount))]
        static void Enter(MechaForge __instance, int recipeId, MethodBase __originalMethod, out int __state) =>
            EnterCore(__instance, recipeId, __originalMethod.Name == nameof(MechaForge.AddTask), null, out __state);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.TryTaskWithTestPackage))]
        static void EnterTest(MechaForge __instance, int recipeId, StorageComponent test, out int __state) =>
            EnterCore(__instance, recipeId, true, test, out __state);

        static void EnterCore(MechaForge forge, int recipeId, bool now, StorageComponent test, out int entered)
        {
            if (depth > 0 || Enabled == null || !Enabled.Value) { entered = 0; return; }  // nested calls plan with the choices already made
            depth++;
            entered = now ? (test == null ? 2 : 3) : 1;
            try { Choose(forge, recipeId, now, test); }
            catch (Exception e)
            {
                if (!warned) Plugin.Log.LogError("Best chain recipe: " + e);
                warned = true;
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.TryAddTask))]
        static void AfterTryAddTask(MechaForge __instance, int recipeId, int count, bool predictBottleneckItems, int __state, ref bool __result)
        {
            if (__state <= 0 || __result || count <= 0 || GameMain.history == null) return;
            try
            {
                var recipe = LDB.recipes?.Select(recipeId);
                if (recipe == null || !GameMain.history.RecipeUnlocked(recipe.ID) || !HasPositiveInput(recipe)) return;
                int max = GetJointSingleTaskMax(__instance, recipe, count);
                if (max >= count)
                {
                    __result = true;
                    if (predictBottleneckItems && __instance.bottleneckItems != null) __instance.bottleneckItems.Clear();
                }
            }
            catch (Exception e) { WarnOnce(e); }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.TryTaskWithTestPackage))]
        static void AfterTryTest(MechaForge __instance, int recipeId, int count, StorageComponent test, int __state, ref bool __result)
        {
            if (__state != 3 || __result || count <= 0 || test?.grids == null || GameMain.history == null) return;
            try
            {
                var recipe = LDB.recipes?.Select(recipeId);
                if (recipe == null || !GameMain.history.RecipeUnlocked(recipe.ID) || !HasPositiveInput(recipe)) return;
                var testStock = new Dictionary<int, long>();
                ReadStock(__instance, test, HasDeliverySlotsTweaks(), true, testStock);
                if (ChainPlanner.CanPlan(recipe, count, testStock, id => GameMain.history.RecipeUnlocked(id), LiveCandidates, OriginalHandcraftOf))
                    __result = true;
            }
            catch (Exception e) { WarnOnce(e); }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.PredictTaskCount))]
        static void AfterPredict(MechaForge __instance, int recipeId, int maxShowing, bool predictBottleneckItems, int __state, ref int __result)
        {
            if (__state != 1 || maxShowing < 0 || __result > maxShowing || GameMain.history == null) return;
            try
            {
                var recipe = LDB.recipes?.Select(recipeId);
                if (recipe == null || !GameMain.history.RecipeUnlocked(recipe.ID) || !HasPositiveInput(recipe)) return;
                int cap = maxShowing >= 99998 ? 99999 : maxShowing + 1;
                int max = GetJointSingleTaskMax(__instance, recipe, cap);
                if (max > __result)
                {
                    if (__result == 0 && predictBottleneckItems && __instance.bottleneckItems != null)
                        __instance.bottleneckItems.Clear();
                    __result = Math.Min(max, cap);
                }
            }
            catch (Exception e) { WarnOnce(e); }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.AddTask))]
        static void AfterAddTask(MechaForge __instance, int recipeId, int count, int __state, ref ForgeTask __result)
        {
            if (__state != 2 || __result != null || count <= 0 || __instance?.tasks == null || __instance.player?.package == null || GameMain.history == null) return;
            try
            {
                var recipe = LDB.recipes?.Select(recipeId);
                if (recipe == null || !GameMain.history.RecipeUnlocked(recipe.ID) || !HasPositiveInput(recipe)) return;
                // Choose already refreshed `have` and `candCache` with live stock on AddTask entry.
                var plan = ChainPlanner.BuildPlan(recipe, count, have,
                    id => GameMain.history.RecipeUnlocked(id), LiveCandidates, OriginalHandcraftOf, ChainPlanner.DefaultCommitBudget);
                if (plan == null) return;
                var extraPool = new Dictionary<int, long>();
                if (__instance.extraItems?.items != null)
                    foreach (var kv in __instance.extraItems.items)
                        if (kv.Key > 0 && kv.Value > 0) extraPool[kv.Key] = kv.Value;
                var rootTask = ChainPlanner.EmitToQueue(
                    __instance.tasks,
                    extraPool,
                    plan,
                    (rid, cnt) => new ForgeTask(rid, cnt),
                    (id, amt) => TakeFromPlayer(__instance, id, amt),
                    (id, amt) => __instance.player.TryAddItemToPackage(id, amt, 0, true));
                if (rootTask != null)
                {
                    __instance.CalculateExtra();
                    __result = rootTask;
                }
            }
            catch (Exception e) { WarnOnce(e); }
        }

        static void WarnOnce(Exception e)
        {
            if (!warned) Plugin.Log.LogError("Best chain recipe: " + e);
            warned = true;
        }

        static int GetJointSingleTaskMax(MechaForge forge, RecipeProto recipe, int cap)
        {
            long qStamp = QueueStamp(forge);
            bool allRecipes = AllRecipesActive;
            if (stockHash != jointSingleHash || qStamp != jointSingleQStamp || candCacheGen != jointSingleCandGen || allRecipes != jointSingleAllRecipes)
            {
                jointSingleCache.Clear();
                jointSingleHash = stockHash;
                jointSingleQStamp = qStamp;
                jointSingleCandGen = candCacheGen;
                jointSingleAllRecipes = allRecipes;
            }
            if (jointSingleCache.TryGetValue(recipe.ID, out var entry) && (entry.Cap >= cap || entry.Value >= cap))
                return Math.Min(entry.Value, cap);

            CopyStock(have, simWorkStock);
            planUndo.Clear();
            int max = ChainPlanner.MaxBatchesInternal(recipe, cap, simWorkStock, planUndo,
                id => GameMain.history.RecipeUnlocked(id), LiveCandidates, OriginalHandcraftOf);
            jointSingleCache[recipe.ID] = new SimEntry { Cap = cap, Value = max };
            return max;
        }

        static int TakeFromPlayer(MechaForge forge, int itemId, int count)
        {
            if (count <= 0 || forge?.player?.package == null) return 0;
            int taken = forge.player.package.TakeItem(itemId, count, out _);
            int rem = count - taken;
            if (rem > 0 && HasDeliverySlotsTweaks())
            {
                var delivery = forge.player.deliveryPackage;
                var util = forge.player.packageUtility;
                if (delivery != null && delivery.unlocked && delivery.grids != null && util != null)
                {
                    for (int i = 0; i < delivery.grids.Length && rem > 0; i++)
                    {
                        if (!delivery.IsGridActive(i) || delivery.grids[i].itemId != itemId || delivery.grids[i].count <= 0)
                            continue;
                        int id = itemId;
                        int want = rem;
                        util.TakeItemFromAllPackages(i, ref id, ref want, out _, false);
                        if (want > 0) { taken += want; rem -= want; }
                    }
                }
            }
            return taken;
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.AddTask))]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.TryAddTask))]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.PredictTaskCount))]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.TryTaskWithTestPackage))]
        static void Leave(int __state)
        {
            if (__state > 0 && depth > 0) depth--;
            if (__state == 2)
            {
                QueueChangeSeq++;
                InvalidateCaches();
            }
            else if (__state == 3)
            {
                passFrame = int.MinValue;
                lastVisitedStockHash = long.MinValue;
                lastRecipeId = 0;
                jointSingleHash = long.MinValue;
                jointSingleCache.Clear();
            }
        }

        static void InvalidateCaches()
        {
            passFrame = int.MinValue;
            lastVisitedStockHash = long.MinValue;
            lastQueueStamp = long.MinValue;
            refinedStockHash = long.MinValue;
            refinedQueueStamp = long.MinValue;
            jointSingleHash = long.MinValue;
            jointSingleQStamp = long.MinValue;
            jointSingleCache.Clear();
            simStockFrame = int.MinValue;
            simNoQueueStockFrame = int.MinValue;
            simQueueStamp = long.MinValue;
            simCandGen = -1;
            simStockHash = long.MinValue;
            simNoQueueStockHash = long.MinValue;
            simCache.Clear();
            simItemCache.Clear();
            simInputCache.Clear();
            simStateVersion++;
        }

        // Switched off: every item gets its own recipe back.
        public static void Tick()
        {
            if (Enabled != null && !Enabled.Value && swaps.Count > 0) RestoreAll();
        }

        static int ComputeHandcraftSig(RecipeProto[] all)
        {
            unchecked
            {
                int h = all.Length;
                for (int i = 0; i < all.Length; i++)
                {
                    var r = all[i];
                    if (r != null && r.Handcraft) h = h * 31 + r.ID;
                }
                return h;
            }
        }

        static void EnsureCandCache(bool force)
        {
            var all = LDB.recipes?.dataArray;
            if (all == null) return;
            bool reindexed = makers == null || indexed != all;
            if (reindexed) Index(all);
            bool allRecipes = AllRecipesActive;
            int unlockCount = GameMain.history?.recipeUnlocked != null ? GameMain.history.recipeUnlocked.Count : -1;
            int frame = Time.frameCount;
            bool checkHandcraft = force || reindexed || candCacheFrame == int.MinValue || unchecked(frame - candCacheFrame) >= StockRefreshIntervalFrames;
            int hcSig = checkHandcraft ? ComputeHandcraftSig(all) : candCacheHandcraftSig;
            bool changed = force || reindexed || candCacheFrame == int.MinValue || allRecipes != candCacheAllRecipes
                || unlockCount != candCacheUnlockCount || hcSig != candCacheHandcraftSig;
            if (changed)
            {
                candCache.Clear();
                candCacheFrame = frame;
                candCacheAllRecipes = allRecipes;
                candCacheUnlockCount = unlockCount;
                candCacheHandcraftSig = hcSig;
                candCacheGen++;
            }
            else if (checkHandcraft)
            {
                candCacheFrame = frame;
            }
        }

        static List<RecipeProto> SingleList(int id, RecipeProto recipe)
        {
            if (recipe == null) return EmptyRecipes;
            if (!singleCache.TryGetValue(id, out var list))
                singleCache[id] = list = new List<RecipeProto>(1) { recipe };
            else
                list[0] = recipe;
            return list;
        }

        // Every AddTask / test package refreshes live stock immediately. Read-only UI predictions refresh at most every
        // StockRefreshIntervalFrames (immediately on recipe change, AddTask, or queue structure change), and skip walking
        // the recipe tree completely when stockHash, recipeId, and candidate table generation are unchanged.
        static void Choose(MechaForge forge, int recipeId, bool now, StorageComponent test)
        {
            var recipe = LDB.recipes?.Select(recipeId);
            var pkg = test ?? forge?.player?.package;
            if (pkg?.grids == null || recipe?.Items == null || GameMain.history == null) return;
            int frame = Time.frameCount;
            long qStamp = test == null ? QueueStamp(forge) : 0;
            bool allRecipes = AllRecipesActive;
            bool refreshStock = test != null || now || passFrame == int.MinValue || recipeId != lastRecipeId
                || qStamp != lastQueueStamp || allRecipes != lastAllRecipes
                || unchecked(frame - passFrame) >= StockRefreshIntervalFrames;
            if (refreshStock)
            {
                EnsureCandCache(now);
                Carried(forge, pkg, test == null);
                passFrame = test == null ? frame : int.MinValue;  // test packages must not poison the live cache
                lastQueueStamp = test == null ? qStamp : long.MinValue;
                lastAllRecipes = allRecipes;
            }
            bool needVisit = test != null || now || recipeId != lastRecipeId || stockHash != lastVisitedStockHash
                || allRecipes != lastVisitedAllRecipes || candCacheGen != lastVisitedCandGen;
            if (!needVisit) return;

            pass++;
            lastRecipeId = test == null ? recipeId : 0;
            lastVisitedStockHash = test == null ? stockHash : long.MinValue;
            lastVisitedAllRecipes = allRecipes;
            lastVisitedCandGen = candCacheGen;

            var seen = new HashSet<int>();
            var above = new List<int>();
            if (recipe.Results != null)
                foreach (int res in recipe.Results)
                    if (res > 0 && !above.Contains(res)) above.Add(res);
            foreach (int item in recipe.Items) Visit(item, seen, above);
            if (test == null && recipe.ItemCounts != null)
            {
                if (now || recipeId != refinedRecipe || stockHash != refinedStockHash || qStamp != refinedQueueStamp)
                {
                    RefineDirectInputs(recipe, above);
                    refinedRecipe = recipeId;
                    refinedStockHash = stockHash;
                    refinedQueueStamp = qStamp;
                }
                else
                {
                    foreach (var kv in refinedChoice)
                    {
                        var proto = LDB.items.Select(kv.Key);
                        if (proto != null && kv.Value != null) Set(kv.Key, proto, kv.Value);
                    }
                }
            }
        }

        // Structural queue stamp: ignores active tasks[0].count tick-downs during ongoing crafting so UI caches don't
        // thrash every time a single item finishes. Explicit queue additions bump QueueChangeSeq in Leave(2).
        static long QueueStamp(MechaForge forge)
        {
            if (forge?.tasks == null) return QueueChangeSeq;
            int n = forge.tasks.Count;
            long h = ((long)QueueChangeSeq * 397L) ^ n;
            if (n > 0)
            {
                var first = forge.tasks[0];
                var last = forge.tasks[n - 1];
                if (first != null) h = h * 397L ^ first.recipeId;
                if (last != null) h = h * 397L ^ last.recipeId;
            }
            if (forge.extraItems?.items != null) h = h * 397L ^ forge.extraItems.items.Count;
            return h;
        }

        // Heuristic Obtainable() counts shared inputs on each branch and cannot see MechaForge's iterLevel > 20 limit.
        // Verify competing direct-input candidates using our fast undo-log TryConsume against `have` (zero StorageComponent
        // cloning and zero bottleneckItems mutation).
        static void RefineDirectInputs(RecipeProto recipe, List<int> above)
        {
            refinedChoice.Clear();
            if (recipe?.Items == null || recipe.ItemCounts == null || !HasPositiveInput(recipe)) return;
            int len = Math.Min(recipe.Items.Length, recipe.ItemCounts.Length);
            bool anyMulti = false;
            for (int idx = 0; idx < len; idx++)
            {
                if (recipe.ItemCounts[idx] <= 0) continue;
                var p = LDB.items.Select(recipe.Items[idx]);
                if (p != null && Candidates(recipe.Items[idx], p).Count >= 2) { anyMulti = true; break; }
            }
            if (!anyMulti) return;

            var chosen = new Dictionary<int, RecipeProto>();
            var currentMap = new Dictionary<int, RecipeProto>();
            CollectCurrentChosen(recipe.Items, chosen, new HashSet<int>(), 0);
            Func<int, bool> unlocked = id => GameMain.history.RecipeUnlocked(id);
            Func<int, RecipeProto> fallback = CurrentHandcraftOf;
            Func<int, List<RecipeProto>> candsOf = id =>
            {
                var p = LDB.items.Select(id);
                return p != null ? Candidates(id, p) : EmptyRecipes;
            };

            int bestCount = -1;
            for (int idx = 0; idx < len; idx++)
            {
                int item = recipe.Items[idx];
                int needPerBatch = recipe.ItemCounts[idx];
                if (needPerBatch <= 0) continue;
                var proto = LDB.items.Select(item);
                if (proto == null) continue;
                var candidates = Candidates(item, proto);
                if (candidates.Count < 2) continue;
                var scores = Scores(candidates, item, above, Have, MakersOf);
                int positive = 0;
                for (int i = 0; i < scores.Length; i++) if (scores[i] > 0) positive++;
                if (positive < 2) continue;

                if (bestCount < 0)
                    bestCount = MaxBatchesForChosen(recipe, RefineCap, have, simUndo, chosen, unlocked, fallback, 1);
                if (bestCount >= RefineCap) break;

                chosen.TryGetValue(item, out var winner);
                if (winner == null) winner = proto.handcraft;
                long carriedOwn = Have(item);
                for (int i = 0; i < candidates.Count && bestCount < RefineCap; i++)
                {
                    var cand = candidates[i];
                    if (cand == winner || scores[i] <= 0) continue;
                    if ((carriedOwn + scores[i]) / needPerBatch <= bestCount) continue;
                    var trialChosen = new Dictionary<int, RecipeProto>(chosen) { [item] = cand };
                    if (cand.Items != null)
                    {
                        var subSeen = new HashSet<int> { item };
                        above.Add(item);
                        for (int s = 0; s < cand.Items.Length; s++)
                            SimVisit(cand.Items[s], subSeen, above, have, trialChosen, currentMap, candsOf, OriginalHandcraftOf);
                        above.RemoveAt(above.Count - 1);
                    }
                    if (TryConsumeTrial(recipe, bestCount + 1, have, simUndo, trialChosen, unlocked, fallback, 1))
                    {
                        int real = MaxBatchesForChosen(recipe, RefineCap, have, simUndo, trialChosen, unlocked, fallback, 1);
                        if (real > bestCount)
                        {
                            bestCount = real;
                            winner = cand;
                            chosen = trialChosen;
                        }
                    }
                }
            }

            foreach (var kv in chosen)
            {
                var p = LDB.items.Select(kv.Key);
                if (p != null && kv.Value != null && p.handcraft != kv.Value)
                {
                    Set(kv.Key, p, kv.Value);
                    refinedChoice[kv.Key] = kv.Value;
                }
            }
        }

        static void CollectCurrentChosen(int[] items, Dictionary<int, RecipeProto> chosen, HashSet<int> seen, int level)
        {
            if (items == null || level > 20) return;
            for (int i = 0; i < items.Length; i++)
            {
                int id = items[i];
                if (!seen.Add(id)) continue;
                var p = LDB.items.Select(id);
                var hc = p?.handcraft;
                if (hc != null)
                {
                    chosen[id] = hc;
                    CollectCurrentChosen(hc.Items, chosen, seen, level + 1);
                }
            }
        }

        static RecipeProto CurrentHandcraftOf(int itemId) => LDB.items?.Select(itemId)?.handcraft;

        // The item's recipe first, then the inputs of that recipe: only the recipes the chain will use are walked.
        // above: the items whose chosen recipes lead down to this one.
        static void Visit(int item, HashSet<int> seen, List<int> above)
        {
            if (above.Count > 20 || !seen.Add(item)) return;
            var proto = LDB.items.Select(item);
            if (proto == null) return;
            if (!chosenIn.TryGetValue(item, out int p) || p != pass)
            {
                chosenIn[item] = pass;
                var candidates = Candidates(item, proto);
                if (candidates.Count == 0) Restore(item, proto);
                else
                {
                    var original = swaps.TryGetValue(item, out var s) && proto.handcraft == s.Set ? s.Original : proto.handcraft;
                    var scores = Scores(candidates, item, above, Have, MakersOf);
                    int current = -1, own = -1;
                    long most = 0;
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        if (scores[i] > most) most = scores[i];
                        if (candidates[i] == proto.handcraft) current = i;
                        if (candidates[i] == original) own = i;
                    }
                    int best = Best(scores, most == 0 && own >= 0 ? own : current);  // nothing carried for any: the game's own recipe
                    Set(item, proto, candidates[best]);
                }
            }
            var chosen = proto.handcraft;
            above.Add(item);
            if (chosen?.Items != null) foreach (int input in chosen.Items) Visit(input, seen, above);
            above.RemoveAt(above.Count - 1);
        }

        // Each candidate's score. Items in `above` plus `item` are fixed ancestors for this entire Scores call (depth 0),
        // so back-edges hitting them are invariant within the call and safe to memoize; internal cycles below them close
        // at their own cycle root (Tarjan shallowest back-edge depth) and re-evaluate at most MaxCycleReevals times,
        // guaranteeing strict O(V + E) time even on dense cyclic modded recipe graphs (750+ recipes).
        public static long[] Scores(List<RecipeProto> candidates, int item, IEnumerable<int> above, Func<int, long> carried, Func<int, List<RecipeProto>> recipes)
        {
            var scores = new long[candidates.Count];
            if (candidates.Count == 0) return scores;
            bool ownScratch = !scoreScratchInUse;
            Dictionary<int, long> memo, softMemo;
            Dictionary<int, int> evalCount, pathDepth;
            HashSet<int> onPath;
            if (ownScratch)
            {
                scoreScratchInUse = true;
                memo = scoreMemo; memo.Clear();
                softMemo = scoreSoftMemo; softMemo.Clear();
                evalCount = scoreEvalCount; evalCount.Clear();
                pathDepth = scorePathDepth; pathDepth.Clear();
                onPath = scoreOnPath; onPath.Clear();
            }
            else
            {
                memo = new Dictionary<int, long>();
                softMemo = new Dictionary<int, long>();
                evalCount = new Dictionary<int, int>();
                pathDepth = new Dictionary<int, int>();
                onPath = new HashSet<int>();
            }
            try
            {
                if (above != null)
                {
                    foreach (int a in above)
                    {
                        onPath.Add(a);
                        pathDepth[a] = 0;
                    }
                }
                onPath.Add(item);
                pathDepth[item] = 0;

                for (int i = 0; i < candidates.Count; i++)
                {
                    var c = candidates[i];
                    if (c?.Items == null || c.ItemCounts == null) { scores[i] = 0; continue; }
                    int len = Math.Min(c.Items.Length, c.ItemCounts.Length);
                    bool loops = false;
                    for (int k = 0; k < len; k++)
                        if (onPath.Contains(c.Items[k])) { loops = true; break; }
                    if (loops) { scores[i] = 0; continue; }

                    int made = Made(c, item);
                    if (made <= 0) { scores[i] = 0; continue; }
                    long batches = long.MaxValue;
                    for (int k = 0; k < len; k++)
                    {
                        int per = c.ItemCounts[k];
                        if (per <= 0) continue;
                        long avail = ObtainableCore(c.Items[k], carried, recipes, memo, softMemo, evalCount, onPath, pathDepth, 1, 1, out _);
                        long b = avail / per;
                        if (b < batches) batches = b;
                        if (batches == 0) break;
                    }
                    scores[i] = batches == long.MaxValue || batches <= 0 ? 0 : Math.Min(batches * made, Cap);
                }
                return scores;
            }
            finally
            {
                if (ownScratch) scoreScratchInUse = false;
            }
        }

        static long Have(int id) => have.TryGetValue(id, out long n) ? n : 0;

        // An item already chosen this pass is made by that recipe only: it is the one the game's planner will use.
        static List<RecipeProto> MakersOf(int id)
        {
            var proto = LDB.items.Select(id);
            if (proto == null) return EmptyRecipes;
            if (chosenIn.TryGetValue(id, out int p) && p == pass) return SingleList(id, proto.handcraft);
            return Candidates(id, proto);
        }

        // Items one recipe makes from what its inputs can be had in (whole batches x made per batch).
        public static long Score(RecipeProto r, int item, Func<int, long> obtainable) => Math.Min(Batches(r, obtainable) * Made(r, item), Cap);
        const long Cap = 1L << 40;

        // How many of an item the replicator can get: what is carried plus what its best recipe makes from its own inputs,
        // made along the way too (enriched bricks from stone dust that is crushed from carried stone). Inputs two recipes
        // share count for each, so it overstates; it only ranks recipes. Results that depend on an ancestor still open
        // above this node are not placed in `memo` (avoiding stale cycle truncation across callers), while closed internal
        // cycles cache immediately and any single node is expanded at most MaxCycleReevals times (strict O(V + E)).
        public static long Obtainable(int item, Func<int, long> carried, Func<int, List<RecipeProto>> recipes, Dictionary<int, long> memo, HashSet<int> path, int level)
        {
            var softMemo = new Dictionary<int, long>();
            var evalCount = new Dictionary<int, int>();
            var pathDepth = new Dictionary<int, int>();
            if (path != null) foreach (int a in path) pathDepth[a] = 0;
            return ObtainableCore(item, carried, recipes, memo, softMemo, evalCount, path, pathDepth, level, 0, out _);
        }

        static long ObtainableCore(
            int item,
            Func<int, long> carried,
            Func<int, List<RecipeProto>> recipes,
            Dictionary<int, long> memo,
            Dictionary<int, long> softMemo,
            Dictionary<int, int> evalCount,
            HashSet<int> path,
            Dictionary<int, int> pathDepth,
            int level,
            int baseDepth,
            out int minBackDepth)
        {
            minBackDepth = int.MaxValue;
            if (memo.TryGetValue(item, out long known)) return known;
            long own = carried(item);
            if (level > 20) return own;
            if (!path.Add(item))
            {
                minBackDepth = pathDepth.TryGetValue(item, out int d) ? d : 0;
                return own;
            }
            if (evalCount.TryGetValue(item, out int evals) && evals >= MaxCycleReevals && softMemo.TryGetValue(item, out long soft))
            {
                path.Remove(item);
                minBackDepth = baseDepth;  // bounded fallback: do not promote caller prematurely to global memo
                return soft;
            }
            pathDepth[item] = level;
            long most = 0;
            int shallowest = int.MaxValue;
            var list = recipes(item);
            if (list != null)
            {
                for (int ri = 0; ri < list.Count; ri++)
                {
                    var r = list[ri];
                    if (r?.Items == null || r.ItemCounts == null) continue;
                    int made = Made(r, item);
                    if (made <= 0) continue;
                    int len = Math.Min(r.Items.Length, r.ItemCounts.Length);
                    long batches = long.MaxValue;
                    for (int k = 0; k < len; k++)
                    {
                        int per = r.ItemCounts[k];
                        if (per <= 0) continue;
                        long avail = ObtainableCore(r.Items[k], carried, recipes, memo, softMemo, evalCount, path, pathDepth, level + 1, baseDepth, out int bd);
                        if (bd < shallowest) shallowest = bd;
                        long b = avail / per;
                        if (b < batches) batches = b;
                        if (batches == 0) break;
                    }
                    if (batches != long.MaxValue && batches > 0)
                    {
                        long s = Math.Min(batches * made, Cap);
                        if (s > most) most = s;
                    }
                }
            }
            path.Remove(item);
            pathDepth.Remove(item);
            long total = Math.Min(own + most, Cap);
            if (shallowest >= level)
            {
                // Every back-edge in this subtree closed at or below `item` itself -> exact & caller-independent.
                memo[item] = total;
                minBackDepth = int.MaxValue;
            }
            else if (shallowest < baseDepth)
            {
                // Only hit fixed root ancestors (`above` + `item` in Scores) -> exact for the entire Scores call.
                memo[item] = total;
                minBackDepth = shallowest;
            }
            else
            {
                // Depends on an open internal ancestor: keep out of `memo` so an acyclic branch can re-evaluate it once,
                // while `softMemo` + `MaxCycleReevals` caps repeated expansions to strictly linear O(V + E) time.
                minBackDepth = shallowest;
                evalCount[item] = evals + 1;
                if (!softMemo.TryGetValue(item, out long prev) || total > prev) softMemo[item] = total;
            }
            return total;
        }

        // Items the recipe makes from what is carried: whole batches (0 when an input is missing).
        public static long Batches(RecipeProto r, Func<int, long> carried)
        {
            if (r?.Items == null || r.ItemCounts == null) return 0;
            long batches = long.MaxValue;
            for (int i = 0; i < r.Items.Length && i < r.ItemCounts.Length; i++)
            {
                int per = r.ItemCounts[i];
                if (per <= 0) continue;
                long b = carried(r.Items[i]) / per;
                if (b < batches) batches = b;
                if (batches == 0) return 0;
            }
            return batches == long.MaxValue ? 0 : batches;
        }

        // What the replicator can draw on, as the game plans: the inventory, the queue's leftovers and (only when
        // DeliverySlotsTweaks is loaded and UseLogisticSlots is enabled) unlocked active delivery slots.
        static void Carried(MechaForge forge, StorageComponent package, bool includeDelivery) =>
            stockHash = ReadStock(forge, package, includeDelivery, true, have);

        static long ReadStock(MechaForge forge, StorageComponent package, bool includeDelivery, bool includeExtra, Dictionary<int, long> target)
        {
            target.Clear();
            void Add(int id, long n) { if (id > 0 && n > 0) target[id] = (target.TryGetValue(id, out long c) ? c : 0) + n; }
            int limit = Math.Min(package.size, package.grids.Length);
            for (int i = 0; i < limit; i++) Add(package.grids[i].itemId, package.grids[i].count);
            if (includeDelivery && HasDeliverySlotsTweaks())
            {
                var delivery = forge.player?.deliveryPackage;
                if (delivery != null && delivery.unlocked && delivery.grids != null)
                    for (int i = 0; i < delivery.grids.Length; i++)
                        if (delivery.IsGridActive(i)) Add(delivery.grids[i].itemId, delivery.grids[i].count);
            }
            if (includeExtra && forge.extraItems?.items != null) foreach (var kv in forge.extraItems.items) Add(kv.Key, kv.Value);
            long h = target.Count;
            foreach (var kv in target) h ^= ((long)kv.Key * 1000003L) ^ (kv.Value * 1000033L);
            return h;
        }

        // Pure, non-mutating multi-round chain simulation mirroring MechaForge.TryAddTaskIterate across sequential
        // AddTask rounds (consuming alternate recipes and sub-recipe leftover/byproduct stock until nothing more fits).
        public static bool HasPositiveInput(RecipeProto r)
        {
            if (r?.Items == null || r.ItemCounts == null) return false;
            int len = Math.Min(r.Items.Length, r.ItemCounts.Length);
            for (int i = 0; i < len; i++) if (r.ItemCounts[i] > 0) return true;
            return false;
        }

        static long StockOf(Dictionary<int, long> stock, int id) => stock.TryGetValue(id, out long v) ? v : 0;

        static void CopyStock(Dictionary<int, long> src, Dictionary<int, long> dst)
        {
            dst.Clear();
            foreach (var kv in src) dst[kv.Key] = kv.Value;
        }

        static void SetStock(Dictionary<int, long> stock, int id, long value, List<StockUndo> undo)
        {
            if (undo != null)
            {
                bool had = stock.TryGetValue(id, out long prev);
                if (had && prev == value) return;
                undo.Add(new StockUndo { Id = id, Prev = prev, Had = had });
            }
            stock[id] = value;
        }

        static void Rollback(Dictionary<int, long> stock, List<StockUndo> undo, int mark)
        {
            for (int i = undo.Count - 1; i >= mark; i--)
            {
                var u = undo[i];
                if (u.Had) stock[u.Id] = u.Prev;
                else stock.Remove(u.Id);
            }
            undo.RemoveRange(mark, undo.Count - mark);
        }

        static bool TryConsumeTrial(
            RecipeProto recipe,
            int count,
            Dictionary<int, long> stock,
            List<StockUndo> undo,
            Dictionary<int, RecipeProto> chosen,
            Func<int, bool> recipeUnlocked,
            Func<int, RecipeProto> fallbackHandcraft,
            int iterLevel)
        {
            int mark = undo.Count;
            bool ok = TryConsume(recipe, count, stock, undo, chosen, recipeUnlocked, fallbackHandcraft, iterLevel);
            Rollback(stock, undo, mark);
            return ok;
        }

        static bool TryConsume(
            RecipeProto recipe,
            int count,
            Dictionary<int, long> stock,
            List<StockUndo> undo,
            Dictionary<int, RecipeProto> chosen,
            Func<int, bool> recipeUnlocked,
            Func<int, RecipeProto> fallbackHandcraft,
            int iterLevel)
        {
            if (recipe == null || count <= 0 || iterLevel > 20) return false;
            if (recipe.Items == null || recipe.ItemCounts == null) return false;
            int len = Math.Min(recipe.Items.Length, recipe.ItemCounts.Length);
            for (int i = 0; i < len; i++)
            {
                int item = recipe.Items[i];
                int per = recipe.ItemCounts[i];
                if (per <= 0) continue;
                long need = (long)count * per;
                if (need > int.MaxValue) return false;  // matches vanilla int multiplication without wrapping negative
                long avail = StockOf(stock, item);
                if (avail >= need)
                {
                    SetStock(stock, item, avail - need, undo);
                    continue;
                }
                long shortage = need - avail;
                if (avail != 0) SetStock(stock, item, 0, undo);
                if (!chosen.TryGetValue(item, out var sub) || sub == null)
                    sub = fallbackHandcraft != null ? fallbackHandcraft(item) : null;
                int made = Made(sub, item);
                if (sub == null || made <= 0 || !recipeUnlocked(sub.ID)) return false;
                long subBatchesLong = (shortage + made - 1) / made;
                if (subBatchesLong > int.MaxValue) return false;
                int subBatches = (int)subBatchesLong;
                if (!TryConsume(sub, subBatches, stock, undo, chosen, recipeUnlocked, fallbackHandcraft, iterLevel + 1)) return false;
                if (sub.Results != null && sub.ResultCounts != null)
                {
                    int rLen = Math.Min(sub.Results.Length, sub.ResultCounts.Length);
                    for (int k = 0; k < rLen; k++)
                    {
                        int outId = sub.Results[k];
                        int outPer = sub.ResultCounts[k];
                        if (outId <= 0 || outPer <= 0) continue;
                        long outQty = (long)subBatches * outPer;
                        if (outQty > int.MaxValue) return false;
                        SetStock(stock, outId, StockOf(stock, outId) + outQty, undo);
                    }
                }
                long after = StockOf(stock, item) - shortage;
                SetStock(stock, item, after > 0 ? after : 0, undo);
            }
            return true;
        }

        static void SimVisit(
            int item,
            HashSet<int> seen,
            List<int> above,
            Dictionary<int, long> stock,
            Dictionary<int, RecipeProto> chosen,
            Dictionary<int, RecipeProto> currentHandcraft,
            Func<int, List<RecipeProto>> candidatesOf,
            Func<int, RecipeProto> originalHandcraft)
        {
            if (above.Count > 20 || !seen.Add(item)) return;
            if (!chosen.ContainsKey(item))
            {
                var candidates = candidatesOf(item);
                if (candidates == null || candidates.Count == 0)
                {
                    var orig = originalHandcraft != null ? originalHandcraft(item) : null;
                    if (orig != null) chosen[item] = orig;
                }
                else if (candidates.Count == 1)
                {
                    chosen[item] = candidates[0];
                }
                else
                {
                    var orig = originalHandcraft != null ? originalHandcraft(item) : null;
                    var cur = currentHandcraft.TryGetValue(item, out var ch) ? ch : orig;
                    var scores = Scores(candidates, item, above, id => StockOf(stock, id), id =>
                    {
                        if (chosen.TryGetValue(id, out var picked))
                            return SingleList(id, picked);
                        return candidatesOf(id) ?? EmptyRecipes;
                    });
                    int current = -1, own = -1;
                    long most = 0;
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        if (scores[i] > most) most = scores[i];
                        if (candidates[i] == cur) current = i;
                        if (candidates[i] == orig) own = i;
                    }
                    int best = Best(scores, most == 0 && own >= 0 ? own : current);
                    chosen[item] = candidates[best];
                }
            }
            if (chosen.TryGetValue(item, out var pick) && pick?.Items != null)
            {
                above.Add(item);
                for (int i = 0; i < pick.Items.Length; i++)
                    SimVisit(pick.Items[i], seen, above, stock, chosen, currentHandcraft, candidatesOf, originalHandcraft);
                above.RemoveAt(above.Count - 1);
            }
        }

        static int MaxBatchesForChosen(
            RecipeProto recipe,
            int limit,
            Dictionary<int, long> stock,
            List<StockUndo> undo,
            Dictionary<int, RecipeProto> chosen,
            Func<int, bool> recipeUnlocked,
            Func<int, RecipeProto> fallbackHandcraft,
            int startIterLevel)
        {
            if (limit <= 0) return 0;
            if (!TryConsumeTrial(recipe, 1, stock, undo, chosen, recipeUnlocked, fallbackHandcraft, startIterLevel)) return 0;
            if (limit == 1) return 1;
            int lo = 1;
            int hi = 2;
            while (hi < limit)
            {
                if (!TryConsumeTrial(recipe, hi, stock, undo, chosen, recipeUnlocked, fallbackHandcraft, startIterLevel)) break;
                lo = hi;
                hi = hi > limit / 2 ? limit : hi * 2;
            }
            if (hi == limit && TryConsumeTrial(recipe, limit, stock, undo, chosen, recipeUnlocked, fallbackHandcraft, startIterLevel))
                return limit;
            while (lo + 1 < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (TryConsumeTrial(recipe, mid, stock, undo, chosen, recipeUnlocked, fallbackHandcraft, startIterLevel)) lo = mid;
                else hi = mid;
            }
            return lo;
        }

        public static int SimulateMultiRound(
            RecipeProto topRecipe,
            int cap,
            Dictionary<int, long> initialStock,
            Func<int, bool> recipeUnlocked,
            Func<int, List<RecipeProto>> candidatesOf,
            Func<int, RecipeProto> originalHandcraft,
            int maxRounds = MaxSimulationRounds)
        {
            if (topRecipe == null || cap <= 0 || initialStock == null || !HasPositiveInput(topRecipe)) return 0;
            if (recipeUnlocked == null || !recipeUnlocked(topRecipe.ID)) return 0;
            var stock = new Dictionary<int, long>(initialStock);
            var undo = new List<StockUndo>(64);
            var currentHandcraft = new Dictionary<int, RecipeProto>();
            var above = new List<int>();
            if (topRecipe.Results != null)
                foreach (int res in topRecipe.Results)
                    if (res > 0 && !above.Contains(res)) above.Add(res);
            return SimulateMultiRoundCore(topRecipe, cap, stock, undo, currentHandcraft, above, recipeUnlocked, candidatesOf, originalHandcraft, maxRounds);
        }

        static int SimulateMultiRoundCore(
            RecipeProto topRecipe,
            int cap,
            Dictionary<int, long> stock,
            List<StockUndo> undo,
            Dictionary<int, RecipeProto> currentHandcraft,
            List<int> above,
            Func<int, bool> recipeUnlocked,
            Func<int, List<RecipeProto>> candidatesOf,
            Func<int, RecipeProto> originalHandcraft,
            int maxRounds)
        {
            int total = 0;
            int inLen = Math.Min(topRecipe.Items.Length, topRecipe.ItemCounts.Length);
            Func<int, long> stockFn = id => StockOf(stock, id);
            var seen = new HashSet<int>();
            for (int round = 0; round < maxRounds && total < cap; round++)
            {
                int remaining = cap - total;
                var chosen = new Dictionary<int, RecipeProto>();
                seen.Clear();
                for (int i = 0; i < inLen; i++)
                    SimVisit(topRecipe.Items[i], seen, above, stock, chosen, currentHandcraft, candidatesOf, originalHandcraft);
                int bestN = MaxBatchesForChosen(topRecipe, remaining, stock, undo, chosen, recipeUnlocked, originalHandcraft, 1);

                // Direct-input refinement: verify other positive candidates whose optimistic upper bound exceeds bestN.
                if (bestN < remaining)
                {
                    Func<int, List<RecipeProto>> chosenOrCands = id =>
                    {
                        if (chosen.TryGetValue(id, out var picked)) return SingleList(id, picked);
                        return candidatesOf(id) ?? EmptyRecipes;
                    };
                    for (int idx = 0; idx < inLen && bestN < remaining; idx++)
                    {
                        int item = topRecipe.Items[idx];
                        int needPerBatch = topRecipe.ItemCounts[idx];
                        if (needPerBatch <= 0) continue;
                        var candidates = candidatesOf(item);
                        if (candidates == null || candidates.Count < 2) continue;
                        var scores = Scores(candidates, item, above, stockFn, chosenOrCands);
                        int positive = 0;
                        for (int i = 0; i < scores.Length; i++) if (scores[i] > 0) positive++;
                        if (positive < 2) continue;

                        chosen.TryGetValue(item, out var winner);
                        long own = StockOf(stock, item);
                        for (int i = 0; i < candidates.Count && bestN < remaining; i++)
                        {
                            var cand = candidates[i];
                            if (cand == winner || scores[i] <= 0) continue;
                            if ((own + scores[i]) / needPerBatch <= bestN) continue;
                            var trialChosen = new Dictionary<int, RecipeProto>(chosen) { [item] = cand };
                            if (cand.Items != null)
                            {
                                var subSeen = new HashSet<int> { item };
                                above.Add(item);
                                for (int s = 0; s < cand.Items.Length; s++)
                                    SimVisit(cand.Items[s], subSeen, above, stock, trialChosen, currentHandcraft, candidatesOf, originalHandcraft);
                                above.RemoveAt(above.Count - 1);
                            }
                            if (TryConsumeTrial(topRecipe, bestN + 1, stock, undo, trialChosen, recipeUnlocked, originalHandcraft, 1))
                            {
                                int real = MaxBatchesForChosen(topRecipe, remaining, stock, undo, trialChosen, recipeUnlocked, originalHandcraft, 1);
                                if (real > bestN)
                                {
                                    bestN = real;
                                    winner = cand;
                                    chosen = trialChosen;
                                }
                            }
                        }
                    }
                }

                if (bestN <= 0) break;
                int mark = undo.Count;
                if (!TryConsume(topRecipe, bestN, stock, undo, chosen, recipeUnlocked, originalHandcraft, 1))
                {
                    Rollback(stock, undo, mark);
                    break;
                }
                undo.RemoveRange(mark, undo.Count - mark);
                foreach (var kv in chosen) currentHandcraft[kv.Key] = kv.Value;
                total += bestN;
            }
            return total;
        }

        public static int SimulateMultiRoundItem(
            int itemId,
            IEnumerable<int> aboveItems,
            int cap,
            Dictionary<int, long> initialStock,
            Func<int, bool> recipeUnlocked,
            Func<int, List<RecipeProto>> candidatesOf,
            Func<int, RecipeProto> originalHandcraft,
            int maxRounds = MaxSimulationRounds)
        {
            if (itemId <= 0 || cap <= 0 || initialStock == null) return 0;
            var stock = new Dictionary<int, long>(initialStock);
            var undo = new List<StockUndo>(64);
            return SimulateMultiRoundItemCore(itemId, aboveItems, cap, stock, undo, recipeUnlocked, candidatesOf, originalHandcraft, maxRounds);
        }

        static int SimulateMultiRoundItemCore(
            int itemId,
            IEnumerable<int> aboveItems,
            int cap,
            Dictionary<int, long> stock,
            List<StockUndo> undo,
            Func<int, bool> recipeUnlocked,
            Func<int, List<RecipeProto>> candidatesOf,
            Func<int, RecipeProto> originalHandcraft,
            int maxRounds)
        {
            long total = StockOf(stock, itemId);
            if (total >= cap || recipeUnlocked == null) return (int)Math.Min(total, int.MaxValue);
            var cands = candidatesOf(itemId);
            if (cands == null || cands.Count == 0)
            {
                var orig = originalHandcraft != null ? originalHandcraft(itemId) : null;
                if (orig != null && recipeUnlocked(orig.ID) && Made(orig, itemId) > 0 && HasPositiveInput(orig))
                    cands = new List<RecipeProto>(1) { orig };
                else return (int)Math.Min(total, int.MaxValue);
            }
            stock[itemId] = 0;
            var above = new List<int>();
            if (aboveItems != null)
                foreach (int a in aboveItems)
                    if (a > 0 && !above.Contains(a)) above.Add(a);
            var onPath = new HashSet<int>(above) { itemId };
            var currentHandcraft = new Dictionary<int, RecipeProto>();
            var order = new List<int>(cands.Count);
            Func<int, long> stockFn = id => StockOf(stock, id);
            Func<int, List<RecipeProto>> candsSafe = id => candidatesOf(id) ?? EmptyRecipes;

            for (int round = 0; round < maxRounds && total < cap; round++)
            {
                var scores = Scores(cands, itemId, above, stockFn, candsSafe);
                order.Clear();
                for (int i = 0; i < cands.Count; i++)
                    if (scores[i] > 0 && HasPositiveInput(cands[i]) && recipeUnlocked(cands[i].ID)) order.Add(i);
                if (order.Count == 0) break;
                order.Sort((a, b) => scores[b].CompareTo(scores[a]));

                RecipeProto bestCand = null;
                Dictionary<int, RecipeProto> bestChosen = null;
                int bestBatches = 0;
                long bestYield = 0;
                long wantItems = cap - total;
                for (int oi = 0; oi < order.Count; oi++)
                {
                    int idx = order[oi];
                    if (scores[idx] <= bestYield) break;
                    var cand = cands[idx];
                    int made = Made(cand, itemId);
                    if (made <= 0) continue;
                    bool loops = false;
                    if (cand.Items != null)
                        for (int k = 0; k < cand.Items.Length; k++)
                            if (onPath.Contains(cand.Items[k])) { loops = true; break; }
                    if (loops) continue;

                    var chosen = new Dictionary<int, RecipeProto> { [itemId] = cand };
                    var seen = new HashSet<int> { itemId };
                    above.Add(itemId);
                    if (cand.Items != null)
                        for (int k = 0; k < cand.Items.Length; k++)
                            SimVisit(cand.Items[k], seen, above, stock, chosen, currentHandcraft, candidatesOf, originalHandcraft);
                    above.RemoveAt(above.Count - 1);

                    int batchLimit = (int)Math.Min((wantItems + made - 1) / made, 99999L);
                    int b = MaxBatchesForChosen(cand, batchLimit, stock, undo, chosen, recipeUnlocked, originalHandcraft, 2);
                    long yield = (long)b * made;
                    if (yield > bestYield)
                    {
                        bestYield = yield;
                        bestBatches = b;
                        bestCand = cand;
                        bestChosen = chosen;
                    }
                }
                if (bestCand == null || bestBatches <= 0) break;
                int mark = undo.Count;
                if (!TryConsume(bestCand, bestBatches, stock, undo, bestChosen, recipeUnlocked, originalHandcraft, 2))
                {
                    Rollback(stock, undo, mark);
                    break;
                }
                undo.RemoveRange(mark, undo.Count - mark);
                if (bestCand.Results != null && bestCand.ResultCounts != null)
                {
                    int rLen = Math.Min(bestCand.Results.Length, bestCand.ResultCounts.Length);
                    for (int k = 0; k < rLen; k++)
                    {
                        int outId = bestCand.Results[k];
                        int outPer = bestCand.ResultCounts[k];
                        if (outId <= 0 || outPer <= 0) continue;
                        long outQty = (long)bestBatches * outPer;
                        if (outQty <= int.MaxValue) stock[outId] = StockOf(stock, outId) + outQty;
                    }
                }
                long gained = StockOf(stock, itemId);
                stock[itemId] = 0;
                if (gained <= 0) break;
                total += gained;
                foreach (var kv in bestChosen) currentHandcraft[kv.Key] = kv.Value;
            }
            return (int)Math.Min(total, int.MaxValue);
        }

        static RecipeProto OriginalHandcraftOf(int itemId)
        {
            var proto = LDB.items?.Select(itemId);
            if (proto == null) return null;
            return swaps.TryGetValue(itemId, out var s) && proto.handcraft == s.Set ? s.Original : proto.handcraft;
        }

        static void RefreshSimCacheIfNeeded(MechaForge forge, bool ignoreQueue)
        {
            EnsureCandCache(false);
            int frame = Time.frameCount;
            long qStamp = QueueStamp(forge);
            int seq = QueueChangeSeq;
            bool allRecipes = AllRecipesActive;
            bool enabled = Enabled == null || Enabled.Value;
            int cGen = candCacheGen;
            bool sameMode = qStamp == simQueueStamp && seq == simChangeSeq && allRecipes == simAllRecipes && enabled == simEnabled && cGen == simCandGen;
            int lastFrame = ignoreQueue ? simNoQueueStockFrame : simStockFrame;
            if (sameMode && frame == lastFrame && simBaseIsNoQueue == ignoreQueue) return;  // reuse same-frame scan across Most, Stock, and ReplicatorPlusFix

            long hash = ReadStock(forge, forge.player.package, true, !ignoreQueue, simBaseStock);
            simBaseIsNoQueue = ignoreQueue;
            if (ignoreQueue) simNoQueueStockFrame = frame;
            else simStockFrame = frame;
            bool hashChanged = ignoreQueue ? hash != simNoQueueStockHash : hash != simStockHash;
            if (!sameMode || hashChanged)
            {
                if (!sameMode)
                {
                    simCache.Clear();
                    simItemCache.Clear();
                    simInputCache.Clear();
                    simStockHash = long.MinValue;
                    simNoQueueStockHash = long.MinValue;
                    if (ignoreQueue) simStockFrame = int.MinValue;
                    else simNoQueueStockFrame = int.MinValue;
                }
                else
                {
                    var drop = new List<SimKey>();
                    foreach (var kv in simCache) if (kv.Key.IgnoreQueue == ignoreQueue) drop.Add(kv.Key);
                    for (int i = 0; i < drop.Count; i++) simCache.Remove(drop[i]);
                    if (!ignoreQueue)
                    {
                        simItemCache.Clear();
                        simInputCache.Clear();
                    }
                }
                if (!sameMode || !ignoreQueue) simStateVersion++;
                simQueueStamp = qStamp;
                simChangeSeq = seq;
                simCandGen = cGen;
                simAllRecipes = allRecipes;
                simEnabled = enabled;
                if (ignoreQueue) simNoQueueStockHash = hash;
                else simStockHash = hash;
            }
        }

        static List<RecipeProto> LiveCandidates(int id)
        {
            var p = LDB.items.Select(id);
            return p != null ? Candidates(id, p) : EmptyRecipes;
        }

        static List<RecipeProto> NoCandidates(int id) => EmptyRecipes;

        internal static int SimStateVersion(MechaForge forge)
        {
            if (forge?.player?.package?.grids == null || GameMain.history == null) return 0;
            RefreshSimCacheIfNeeded(forge, false);
            return simStateVersion;
        }

        // Cross-mod API (bound via Delegate.CreateDelegate by BUG_UIFix): returns total craftable batches across
        // sequential AddTask rounds using alternate chain recipes and leftover sub-recipe byproducts.
        public static int PredictTotalBatches(MechaForge forge, int recipeId, int cap, bool ignoreQueue)
        {
            if (forge?.player?.package?.grids == null || GameMain.history == null || cap <= 0) return -1;
            var recipe = LDB.recipes?.Select(recipeId);
            if (recipe == null || !GameMain.history.RecipeUnlocked(recipe.ID) || !HasPositiveInput(recipe)) return -1;
            RefreshSimCacheIfNeeded(forge, ignoreQueue);
            var key = new SimKey { RecipeId = recipeId, IgnoreQueue = ignoreQueue };
            if (simCache.TryGetValue(key, out var cached) && (cached.Cap >= cap || cached.Value >= cap))
                return Math.Min(cached.Value, cap);

            CopyStock(simBaseStock, simWorkStock);
            planUndo.Clear();
            bool chainOn = Enabled == null || Enabled.Value;
            int total = ChainPlanner.SimulateJointMultiRound(
                recipe, cap, simWorkStock, planUndo,
                id => GameMain.history.RecipeUnlocked(id),
                chainOn ? (Func<int, List<RecipeProto>>)LiveCandidates : NoCandidates,
                OriginalHandcraftOf, MaxSimulationRounds);
            simCache[key] = new SimEntry { Cap = cap, Value = total };
            return total;
        }

        // Cross-mod API (bound via Delegate.CreateDelegate by BUG_UIFix): computes shared-stock-consistent counts and
        // enough flags for every input of `recipeId`, eliminating "all inputs grey while Craft is disabled".
        public static bool PredictInputDisplay(MechaForge forge, int recipeId, int[] outCounts, bool[] outEnough)
        {
            if (forge?.player?.package?.grids == null || GameMain.history == null || outCounts == null || outEnough == null)
                return false;
            var recipe = LDB.recipes?.Select(recipeId);
            if (recipe?.Items == null || recipe.ItemCounts == null) return false;
            int len = Math.Min(recipe.Items.Length, recipe.ItemCounts.Length);
            if (outCounts.Length < len || outEnough.Length < len) return false;
            RefreshSimCacheIfNeeded(forge, false);
            if (!simInputCache.TryGetValue(recipeId, out var entry) || entry.Counts.Length != len)
            {
                var counts = new int[len];
                var enough = new bool[len];
                bool chainOn = Enabled == null || Enabled.Value;
                bool craftable;
                if (!ChainPlanner.ComputeInputDisplay(recipe, simBaseStock,
                    id => GameMain.history.RecipeUnlocked(id),
                    chainOn ? (Func<int, List<RecipeProto>>)LiveCandidates : NoCandidates,
                    OriginalHandcraftOf, counts, enough, out craftable))
                    return false;
                // If ChainPlanner fell short (e.g. deep/cyclic self-input recipe, budget cap, or a 3rd-party MechaForge hook)
                // while native MechaForge can genuinely craft 1 batch, never display a bogus red shortage under an enabled Craft button.
                if (!craftable && depth == 0 && NativeCanCraftOne(forge, recipeId))
                {
                    for (int i = 0; i < len; i++)
                    {
                        int need = recipe.ItemCounts[i];
                        if (need > 0 && counts[i] < need) counts[i] = need;
                        enough[i] = true;
                    }
                }
                entry = new InputDisplayEntry { Counts = counts, Enough = enough };
                simInputCache[recipeId] = entry;
            }
            Array.Copy(entry.Counts, outCounts, len);
            Array.Copy(entry.Enough, outEnough, len);
            return true;
        }

        static bool NativeCanCraftOne(MechaForge forge, int recipeId)
        {
            if (forge == null) return false;
            var marks = forge.bottleneckItems != null ? new HashSet<int>(forge.bottleneckItems) : null;
            passFrame = int.MinValue;  // ensure Choose reads live stock matching simBaseStock
            try { return forge.TryAddTask(recipeId, 1, false); }
            catch (Exception) { return false; }
            finally
            {
                if (marks != null)
                {
                    forge.bottleneckItems.Clear();
                    forge.bottleneckItems.UnionWith(marks);
                }
            }
        }

        // Cross-mod API (bound via Delegate.CreateDelegate by BUG_UIFix): returns total obtainable count of an input
        // item (bag + active delivery slots + positive queue leftovers + all sequential alternate chain recipes).
        public static int PredictTotalItem(MechaForge forge, int recipeId, int itemId, int cap)
        {
            if (forge?.player?.package?.grids == null || GameMain.history == null || itemId <= 0 || cap <= 0) return -1;
            RefreshSimCacheIfNeeded(forge, false);
            var key = new SimItemKey { RecipeId = recipeId, ItemId = itemId };
            if (simItemCache.TryGetValue(key, out var cached) && (cached.Cap >= cap || cached.Value >= cap))
                return Math.Min(cached.Value, cap);

            bool chainOn = Enabled == null || Enabled.Value;
            long direct = StockOf(simBaseStock, itemId);
            if (direct >= cap)
            {
                int val = (int)Math.Min(direct, int.MaxValue);
                simItemCache[key] = new SimEntry { Cap = cap, Value = val };
                return val;
            }
            // Fast path for raw ores / uncraftable items: skip copying inventory dictionary entirely.
            var cands = chainOn ? LiveCandidates(itemId) : EmptyRecipes;
            if (cands.Count == 0)
            {
                var orig = OriginalHandcraftOf(itemId);
                if (orig == null || !GameMain.history.RecipeUnlocked(orig.ID) || Made(orig, itemId) <= 0 || !HasPositiveInput(orig))
                {
                    int val = (int)Math.Min(direct, int.MaxValue);
                    simItemCache[key] = new SimEntry { Cap = cap, Value = val };
                    return val;
                }
            }

            CopyStock(simBaseStock, simWorkStock);
            simUndo.Clear();
            var parent = recipeId > 0 ? LDB.recipes?.Select(recipeId) : null;
            int total = SimulateMultiRoundItemCore(
                itemId, parent?.Results, cap, simWorkStock, simUndo,
                id => GameMain.history.RecipeUnlocked(id),
                chainOn ? (Func<int, List<RecipeProto>>)LiveCandidates : NoCandidates,
                OriginalHandcraftOf, MaxSimulationRounds);
            simItemCache[key] = new SimEntry { Cap = cap, Value = total };
            return total;
        }

        // The highest score; a tie keeps the given one (keep), else the first in the game's recipe order.
        public static int Best(long[] scores, int keep)
        {
            int best = 0;
            for (int i = 1; i < scores.Length; i++) if (scores[i] > scores[best]) best = i;
            return keep >= 0 && keep < scores.Length && scores[keep] == scores[best] ? keep : best;
        }

        // Cached unlocked handcraftable recipes that make the item, consume at least one positive input, and do not use the
        // item themselves. With IncludeAllRecipes on (default), every such recipe is eligible — including mod, recycling and
        // Dark Fog drop recipes for finished products too. Converter-only non-handcraft recipes (such as BUG_Reclamation's
        // Trash Converter) remain excluded via r.Handcraft. Cache refreshes on unlocks, toggle changes, AddTask, or every 60 frames.
        static List<RecipeProto> Candidates(int item, ItemProto proto)
        {
            if (candCache.TryGetValue(item, out var cached)) return cached;
            var all = LDB.recipes.dataArray;
            if (makers == null || indexed != all) Index(all);
            if (!makers.TryGetValue(item, out var mine))
            {
                candCache[item] = EmptyRecipes;
                return EmptyRecipes;
            }
            bool allowDarkFog = AllRecipesActive || Basic(item, proto.Type);
            List<RecipeProto> list = null;
            for (int i = 0; i < mine.Count; i++)
            {
                var e = mine[i];
                var r = e.Recipe;
                if (r.Handcraft && GameMain.history.RecipeUnlocked(r.ID) && (allowDarkFog || !e.UsesDarkFog))
                {
                    if (list == null) list = new List<RecipeProto>(mine.Count);
                    list.Add(r);
                }
            }
            var result = list ?? EmptyRecipes;
            candCache[item] = result;
            return result;
        }

        // Raw resources and materials (ingots, plates, liquids, graphite ...), as the game types its items. Dyson sphere
        // parts are finished products whatever their type (GenesisBook types frame material as a material).
        public static bool Basic(int id, EItemType type) => (type == EItemType.Resource || type == EItemType.Material) && Array.IndexOf(DysonParts, id) < 0;
        public static readonly int[] DysonParts = { 1501, 1125, 1502, 1503 };  // solar sail, frame material, sphere component, small carrier rocket

        // Dark Fog drops: the game's six (Dark Fog Matrix 5201 ... Energy Shard 5206) and any item typed Dark Fog.
        public static bool DarkFogDrop(int id, EItemType type) => id >= 5201 && id <= 5206 || type == EItemType.DarkFog;

        static bool UsesDarkFog(RecipeProto r)
        {
            if (r?.Items == null) return false;
            for (int i = 0; i < r.Items.Length; i++)
            {
                int input = r.Items[i];
                var p = LDB.items.Select(input);
                if (DarkFogDrop(input, p != null ? p.Type : EItemType.Unknown)) return true;
            }
            return false;
        }

        static void Index(RecipeProto[] all)
        {
            makers = new Dictionary<int, List<MakerEntry>>();
            for (int ri = 0; ri < all.Length; ri++)
            {
                var r = all[ri];
                if (r?.Results == null || !HasPositiveInput(r)) continue;
                bool darkFog = UsesDarkFog(r);
                for (int k = 0; k < r.Results.Length; k++)
                {
                    int item = r.Results[k];
                    if (item <= 0 || Made(r, item) <= 0 || Array.IndexOf(r.Items, item) >= 0) continue;
                    if (!makers.TryGetValue(item, out var list)) makers[item] = list = new List<MakerEntry>();
                    bool dup = false;
                    for (int j = 0; j < list.Count; j++) if (list[j].Recipe == r) { dup = true; break; }
                    if (!dup) list.Add(new MakerEntry { Recipe = r, UsesDarkFog = darkFog });
                }
            }
            indexed = all;
            candCache.Clear();
        }

        // How many of the item one batch of the recipe makes.
        public static int Made(RecipeProto r, int item)
        {
            if (r?.Results == null || r.ResultCounts == null) return 0;
            int made = 0;
            for (int i = 0; i < r.Results.Length && i < r.ResultCounts.Length; i++) if (r.Results[i] == item) made += r.ResultCounts[i];
            return made;
        }

        static void Set(int item, ItemProto proto, RecipeProto recipe)
        {
            int made = Made(recipe, item);
            if (made <= 0) return;
            if (!swaps.TryGetValue(item, out var s)) swaps[item] = s = new Swap { Original = proto.handcraft, OriginalCount = proto.handcraftProductCount };
            else if (proto.handcraft != s.Set) { s.Original = proto.handcraft; s.OriginalCount = proto.handcraftProductCount; }  // another mod set it since
            proto.handcraft = recipe;
            proto.handcraftProductCount = made;
            s.Set = recipe;
        }

        static void Restore(int item, ItemProto proto)
        {
            if (!swaps.TryGetValue(item, out var s)) return;
            if (proto.handcraft == s.Set) { proto.handcraft = s.Original; proto.handcraftProductCount = s.OriginalCount; }
            swaps.Remove(item);
        }

        public static void RestoreAll()
        {
            foreach (int item in new List<int>(swaps.Keys))
            {
                var proto = LDB.items?.Select(item);
                if (proto != null) Restore(item, proto);
                else swaps.Remove(item);
            }
            chosenIn.Clear();
            have.Clear();
            refinedChoice.Clear();
            candCache.Clear();
            singleCache.Clear();
            simUndo.Clear();
            planUndo.Clear();
            candCacheFrame = int.MinValue;
            candCacheUnlockCount = -1;
            lastVisitedCandGen = -1;
            lastRecipeId = 0;
            refinedRecipe = 0;
            QueueChangeSeq++;
            InvalidateCaches();
            depth = 0;
        }
    }
}

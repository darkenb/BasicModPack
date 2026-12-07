using System;
using System.Collections.Generic;

namespace BasicModPack
{
    // Joint stock-aware, multi-recipe chain planner for MechaForge.
    // Solves three vanilla MechaForge limitations with pure vanilla ForgeTask trees (100% save & CancelTask safe):
    //   1. Reserving direct stock for all sibling inputs of a recipe before crafting shortages (prevents an earlier
    //      input's sub-recipe from consuming direct stock needed by a later sibling when an alternative exists).
    //   2. Bounded DFS backtracking across competing alternative recipes of sibling inputs sharing scarce ingredients.
    //   3. Single-batch multi-recipe splitting (and self-byproduct feedback): satisfying one missing input using
    //      multiple alternative child ForgeTasks attached to the same parentTaskIndex.
    // Direct-parent byproducts are credited to the direct parent's unsatisfied slots first before entering the shared
    // leftover pool, mirroring MechaForge.GameTick's exact TaskFeed(child, parent) -> TaskFeedAfter(child, 1) order.
    public static class ChainPlanner
    {
        public const int MaxDepth = 20;
        public const int MaxSplitsPerInput = 12;
        public const int MaxBacktrackCandidates = 6;
        public const int DefaultPredictBudget = 640;
        public const int DefaultCommitBudget = 2048;

        public sealed class PlanNode
        {
            public RecipeProto Recipe;
            public int Count;
            public int[] TakeDirect;
            public List<PlanNode> Children;
        }

        internal struct StockUndo
        {
            public int Id;
            public long Prev;
            public bool Had;
        }

        internal struct SearchCtx
        {
            public Func<int, bool> Unlocked;
            public Func<int, List<RecipeProto>> CandidatesOf;
            public Func<int, RecipeProto> FallbackOf;
            public Dictionary<int, long> Stock;
            public List<StockUndo> Undo;
            public List<int> Above;
            public HashSet<int> OnPath;
            public int Budget;
            public bool BuildTree;
        }

        static long StockOf(Dictionary<int, long> stock, int id) => stock.TryGetValue(id, out long v) ? v : 0;

        static void SetStock(Dictionary<int, long> stock, int id, long value, List<StockUndo> undo)
        {
            if (undo != null)
            {
                bool had = stock.TryGetValue(id, out long prev);
                if (had && prev == value) return;
                undo.Add(new StockUndo { Id = id, Prev = prev, Had = had });
            }
            if (value == 0) stock.Remove(id);
            else stock[id] = value;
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

        static bool HasPathOverlap(RecipeProto r, HashSet<int> onPath)
        {
            if (r?.Items == null) return false;
            for (int i = 0; i < r.Items.Length; i++)
                if (onPath.Contains(r.Items[i])) return true;
            return false;
        }

        static List<RecipeProto> EligibleCandidates(int item, ref SearchCtx ctx)
        {
            var raw = ctx.CandidatesOf != null ? ctx.CandidatesOf(item) : null;
            List<RecipeProto> list = null;
            if (raw != null && raw.Count > 0)
            {
                for (int i = 0; i < raw.Count; i++)
                {
                    var r = raw[i];
                    if (r == null || !ctx.Unlocked(r.ID) || ChainRecipes.Made(r, item) <= 0
                        || !ChainRecipes.HasPositiveInput(r) || HasPathOverlap(r, ctx.OnPath))
                        continue;
                    if (list == null) list = new List<RecipeProto>(raw.Count + 1);
                    list.Add(r);
                }
            }
            // Always also keep the item's own vanilla handcraft recipe reachable (including unlocked 0-input
            // recipes when a mod enables all-handcraft) so the planner never under-counts vanilla MechaForge.
            if (ctx.FallbackOf != null)
            {
                var fb = ctx.FallbackOf(item);
                if (fb != null && ctx.Unlocked(fb.ID) && ChainRecipes.Made(fb, item) > 0 && !HasPathOverlap(fb, ctx.OnPath))
                {
                    bool dup = false;
                    if (list != null)
                        for (int i = 0; i < list.Count; i++)
                            if (list[i] == fb) { dup = true; break; }
                    if (!dup)
                    {
                        if (list == null) list = new List<RecipeProto>(1);
                        list.Add(fb);
                    }
                }
            }
            return list;
        }

        // Ranks candidates highest-score first using ChainRecipes.Scores (O(V + E)).
        // Drops 0-score alternates to keep search fast, except the item's own fallback handcraft recipe
        // (e.g. an unlocked 0-input recipe or a deep cyclic path bounded by softMemo).
        static List<RecipeProto> RankCandidates(int item, List<RecipeProto> cands, ref SearchCtx ctx)
        {
            if (cands == null || cands.Count == 0) return null;
            if (cands.Count == 1) return cands;
            var stock = ctx.Stock;
            var candsOf = ctx.CandidatesOf;
            var scores = ChainRecipes.Scores(cands, item, ctx.Above,
                id => StockOf(stock, id),
                id => candsOf != null ? (candsOf(id) ?? Empty) : Empty);
            var idx = new List<int>(cands.Count);
            var fb = ctx.FallbackOf != null ? ctx.FallbackOf(item) : null;
            int fbIdx = -1;
            for (int i = 0; i < cands.Count; i++)
            {
                if (scores[i] > 0) idx.Add(i);
                else if (fb != null && cands[i] == fb) fbIdx = i;
            }
            if (idx.Count == 0 && fbIdx < 0) return null;
            idx.Sort((a, b) => scores[b].CompareTo(scores[a]));
            var ranked = new List<RecipeProto>(idx.Count + (fbIdx >= 0 ? 1 : 0));
            for (int i = 0; i < idx.Count; i++) ranked.Add(cands[idx[i]]);
            if (fbIdx >= 0) ranked.Add(cands[fbIdx]);
            return ranked;
        }

        static readonly List<RecipeProto> Empty = new List<RecipeProto>(0);

        // Mirrors MechaForge.GameTick: a child's outputs feed its direct parent's unsatisfied input slots first
        // (TaskFeed), and only the surplus enters the ascending-index pool (TaskFeedAfter / stock).
        static bool ApplyChildOutputs(RecipeProto child, int batches, int[] parentItems, long[] parentShortage,
            Dictionary<int, long> stock, List<StockUndo> undo)
        {
            if (child.Results == null || child.ResultCounts == null) return true;
            int rLen = Math.Min(child.Results.Length, child.ResultCounts.Length);
            for (int k = 0; k < rLen; k++)
            {
                int outId = child.Results[k];
                int outPer = child.ResultCounts[k];
                if (outId <= 0 || outPer <= 0) continue;
                long qty = (long)batches * outPer;
                if (qty > int.MaxValue) return false;
                // Feed direct parent's first matching unsatisfied slot (matches MechaForge.TaskFeed break).
                for (int j = 0; j < parentItems.Length; j++)
                {
                    if (parentItems[j] == outId)
                    {
                        if (parentShortage[j] > 0)
                        {
                            long feed = qty < parentShortage[j] ? qty : parentShortage[j];
                            parentShortage[j] -= feed;
                            qty -= feed;
                        }
                        break;
                    }
                }
                if (qty > 0) SetStock(stock, outId, StockOf(stock, outId) + qty, undo);
            }
            return true;
        }

        static bool ValidateOutputBounds(RecipeProto recipe, int count)
        {
            if (recipe.ResultCounts == null) return true;
            for (int k = 0; k < recipe.ResultCounts.Length; k++)
                if (recipe.ResultCounts[k] > 0 && (long)count * recipe.ResultCounts[k] > int.MaxValue)
                    return false;
            return true;
        }

        static bool PlanRecipe(RecipeProto recipe, int count, int depth, ref SearchCtx ctx, out PlanNode node)
        {
            node = null;
            if (recipe == null || count <= 0 || depth > MaxDepth || ctx.Budget <= 0) return false;
            if (!ctx.Unlocked(recipe.ID)) return false;
            if (depth == 1 && (recipe.Items == null || recipe.ItemCounts == null)) return false;
            if (!ValidateOutputBounds(recipe, count)) return false;
            ctx.Budget--;

            int inLen = recipe.Items != null && recipe.ItemCounts != null ? Math.Min(recipe.Items.Length, recipe.ItemCounts.Length) : 0;
            int[] takeDirect = ctx.BuildTree ? new int[inLen] : null;
            long[] shortage = new long[inLen];
            int stockMark = ctx.Undo.Count;

            // Pass 1: reserve direct/existing stock for ALL inputs before crafting any shortage.
            bool anyShort = false;
            for (int i = 0; i < inLen; i++)
            {
                int item = recipe.Items[i];
                int per = recipe.ItemCounts[i];
                if (per <= 0) continue;
                long need = (long)count * per;
                if (need > int.MaxValue) { Rollback(ctx.Stock, ctx.Undo, stockMark); return false; }
                long avail = StockOf(ctx.Stock, item);
                long take = avail < need ? avail : need;
                if (take > 0) SetStock(ctx.Stock, item, avail - take, ctx.Undo);
                if (takeDirect != null) takeDirect[i] = (int)take;
                long rem = need - take;
                shortage[i] = rem;
                if (rem > 0) anyShort = true;
            }

            List<PlanNode> children = ctx.BuildTree ? new List<PlanNode>() : null;
            if (anyShort)
            {
                if (!SolveSiblings(recipe.Items, shortage, 0, depth, ref ctx, children))
                {
                    Rollback(ctx.Stock, ctx.Undo, stockMark);
                    return false;
                }
            }

            if (ctx.BuildTree)
            {
                node = new PlanNode
                {
                    Recipe = recipe,
                    Count = count,
                    TakeDirect = takeDirect,
                    Children = children
                };
            }
            return true;
        }

        static bool SolveSiblings(int[] parentItems, long[] shortage, int idx, int depth, ref SearchCtx ctx, List<PlanNode> children)
        {
            while (idx < parentItems.Length && shortage[idx] <= 0) idx++;
            if (idx >= parentItems.Length) return true;
            if (depth >= MaxDepth || ctx.Budget <= 0) return false;

            int item = parentItems[idx];
            int beforeGrabMark = ctx.Undo.Count;
            long savedSlotShortage = shortage[idx];

            // Claim any grandchild byproduct sitting in stock that arrived while solving earlier siblings.
            long extraAvail = StockOf(ctx.Stock, item);
            if (extraAvail > 0)
            {
                long grab = extraAvail < shortage[idx] ? extraAvail : shortage[idx];
                SetStock(ctx.Stock, item, extraAvail - grab, ctx.Undo);
                shortage[idx] -= grab;
                if (shortage[idx] <= 0)
                {
                    if (SolveSiblings(parentItems, shortage, idx + 1, depth, ref ctx, children)) return true;
                    shortage[idx] = savedSlotShortage;
                    Rollback(ctx.Stock, ctx.Undo, beforeGrabMark);
                    return false;
                }
            }

            var eligible = EligibleCandidates(item, ref ctx);
            var ranked = RankCandidates(item, eligible, ref ctx);
            if (ranked == null || ranked.Count == 0)
            {
                shortage[idx] = savedSlotShortage;
                Rollback(ctx.Stock, ctx.Undo, beforeGrabMark);
                return false;
            }

            bool addedPath = ctx.OnPath.Add(item);
            if (addedPath) ctx.Above.Add(item);
            try
            {
                long[] snapshot = (long[])shortage.Clone();
                int childMark = children != null ? children.Count : 0;

                // 1) Single-candidate path first (fewest queue tasks, with bounded backtracking across alternatives).
                int tryLimit = Math.Min(ranked.Count, MaxBacktrackCandidates);
                for (int ci = 0; ci < tryLimit && ctx.Budget > 0; ci++)
                {
                    var cand = ranked[ci];
                    int made = ChainRecipes.Made(cand, item);
                    if (made <= 0) continue;
                    long batchesLong = (snapshot[idx] + made - 1) / made;
                    if (batchesLong > int.MaxValue) continue;
                    int batches = (int)batchesLong;

                    int stepMark = ctx.Undo.Count;
                    if (PlanRecipe(cand, batches, depth + 1, ref ctx, out var childNode)
                        && ApplyChildOutputs(cand, batches, parentItems, shortage, ctx.Stock, ctx.Undo))
                    {
                        if (children != null) children.Add(childNode);
                        if (SolveSiblings(parentItems, shortage, idx + 1, depth, ref ctx, children))
                            return true;
                        if (children != null) children.RemoveRange(childMark, children.Count - childMark);
                    }
                    Array.Copy(snapshot, shortage, snapshot.Length);
                    Rollback(ctx.Stock, ctx.Undo, stepMark);
                }

                // 2) Multi-candidate split + self-byproduct feedback path for this single input shortage.
                if (ctx.Budget > 0)
                {
                    int splitMark = ctx.Undo.Count;
                    if (TrySplitShortage(item, ranked, parentItems, shortage, idx, depth, ref ctx, children))
                    {
                        if (SolveSiblings(parentItems, shortage, idx + 1, depth, ref ctx, children))
                            return true;
                    }
                    if (children != null) children.RemoveRange(childMark, children.Count - childMark);
                    Array.Copy(snapshot, shortage, snapshot.Length);
                    Rollback(ctx.Stock, ctx.Undo, splitMark);
                }
            }
            finally
            {
                if (addedPath)
                {
                    ctx.OnPath.Remove(item);
                    ctx.Above.RemoveAt(ctx.Above.Count - 1);
                }
            }

            shortage[idx] = savedSlotShortage;
            Rollback(ctx.Stock, ctx.Undo, beforeGrabMark);
            return false;
        }

        // Satisfies `shortage[idx]` by chaining up to MaxSplitsPerInput partial alternative recipe batches
        // (also capturing nested self-byproducts such as oilCrack -> tar + H feeding tarToH -> 3 H).
        static bool TrySplitShortage(int item, List<RecipeProto> initialRanked, int[] parentItems, long[] shortage,
            int idx, int depth, ref SearchCtx ctx, List<PlanNode> children)
        {
            for (int split = 0; split < MaxSplitsPerInput && shortage[idx] > 0 && ctx.Budget > 0; split++)
            {
                // Drain any newly surfaced grandchild byproduct first.
                long avail = StockOf(ctx.Stock, item);
                if (avail > 0)
                {
                    long grab = avail < shortage[idx] ? avail : shortage[idx];
                    SetStock(ctx.Stock, item, avail - grab, ctx.Undo);
                    shortage[idx] -= grab;
                    if (shortage[idx] <= 0) return true;
                }

                var cands = split == 0 ? initialRanked : RankCandidates(item, EligibleCandidates(item, ref ctx), ref ctx);
                if (cands == null || cands.Count == 0) return false;

                bool progressed = false;
                for (int ci = 0; ci < cands.Count && ctx.Budget > 0; ci++)
                {
                    var cand = cands[ci];
                    int made = ChainRecipes.Made(cand, item);
                    if (made <= 0) continue;
                    int maxNeedBatches = (int)Math.Min((shortage[idx] + made - 1) / made, (long)int.MaxValue);
                    int b = MaxFeasibleSubBatches(cand, maxNeedBatches, depth + 1, ref ctx);
                    if (b <= 0) continue;

                    int m = ctx.Undo.Count;
                    if (!PlanRecipe(cand, b, depth + 1, ref ctx, out var childNode)
                        || !ApplyChildOutputs(cand, b, parentItems, shortage, ctx.Stock, ctx.Undo))
                    {
                        Rollback(ctx.Stock, ctx.Undo, m);
                        continue;
                    }
                    if (children != null) children.Add(childNode);
                    progressed = true;
                    break;
                }
                if (!progressed) return false;
            }
            if (shortage[idx] > 0)
            {
                long avail = StockOf(ctx.Stock, item);
                if (avail > 0)
                {
                    long grab = avail < shortage[idx] ? avail : shortage[idx];
                    SetStock(ctx.Stock, item, avail - grab, ctx.Undo);
                    shortage[idx] -= grab;
                }
            }
            return shortage[idx] <= 0;
        }

        static int MaxFeasibleSubBatches(RecipeProto cand, int limit, int depth, ref SearchCtx ctx)
        {
            if (limit <= 0 || ctx.Budget <= 0) return 0;
            bool savedBuild = ctx.BuildTree;
            ctx.BuildTree = false;
            try
            {
                int m = ctx.Undo.Count;
                bool ok1 = PlanRecipe(cand, 1, depth, ref ctx, out _);
                Rollback(ctx.Stock, ctx.Undo, m);
                if (!ok1) return 0;
                if (limit == 1) return 1;

                int lo = 1, hi = 2;
                while (hi < limit && ctx.Budget > 0)
                {
                    m = ctx.Undo.Count;
                    bool ok = PlanRecipe(cand, hi, depth, ref ctx, out _);
                    Rollback(ctx.Stock, ctx.Undo, m);
                    if (!ok) break;
                    lo = hi;
                    hi = hi > limit / 2 ? limit : hi * 2;
                }
                if (hi == limit && ctx.Budget > 0)
                {
                    m = ctx.Undo.Count;
                    bool ok = PlanRecipe(cand, limit, depth, ref ctx, out _);
                    Rollback(ctx.Stock, ctx.Undo, m);
                    if (ok) return limit;
                }
                while (lo + 1 < hi && ctx.Budget > 0)
                {
                    int mid = lo + (hi - lo) / 2;
                    m = ctx.Undo.Count;
                    bool ok = PlanRecipe(cand, mid, depth, ref ctx, out _);
                    Rollback(ctx.Stock, ctx.Undo, m);
                    if (ok) lo = mid;
                    else hi = mid;
                }
                return lo;
            }
            finally
            {
                ctx.BuildTree = savedBuild;
            }
        }

        static SearchCtx MakeCtx(RecipeProto topRecipe, Dictionary<int, long> stock, List<StockUndo> undo,
            Func<int, bool> unlocked, Func<int, List<RecipeProto>> candidatesOf, Func<int, RecipeProto> fallbackOf,
            int budget, bool buildTree)
        {
            var above = new List<int>();
            var onPath = new HashSet<int>();
            if (topRecipe?.Results != null)
            {
                for (int i = 0; i < topRecipe.Results.Length; i++)
                {
                    int res = topRecipe.Results[i];
                    if (res > 0 && onPath.Add(res)) above.Add(res);
                }
            }
            return new SearchCtx
            {
                Unlocked = unlocked,
                CandidatesOf = candidatesOf,
                FallbackOf = fallbackOf,
                Stock = stock,
                Undo = undo,
                Above = above,
                OnPath = onPath,
                Budget = budget,
                BuildTree = buildTree
            };
        }

        public static bool CanPlan(RecipeProto topRecipe, int count, Dictionary<int, long> stock,
            Func<int, bool> unlocked, Func<int, List<RecipeProto>> candidatesOf, Func<int, RecipeProto> fallbackOf,
            int budget = DefaultPredictBudget)
        {
            if (topRecipe == null || count <= 0 || stock == null || unlocked == null || !ChainRecipes.HasPositiveInput(topRecipe))
                return false;
            var undo = new List<StockUndo>(64);
            var ctx = MakeCtx(topRecipe, stock, undo, unlocked, candidatesOf, fallbackOf, budget, false);
            bool ok = PlanRecipe(topRecipe, count, 1, ref ctx, out _);
            Rollback(stock, undo, 0);
            return ok;
        }

        public static PlanNode BuildPlan(RecipeProto topRecipe, int count, Dictionary<int, long> initialStock,
            Func<int, bool> unlocked, Func<int, List<RecipeProto>> candidatesOf, Func<int, RecipeProto> fallbackOf,
            int budget = DefaultCommitBudget)
        {
            if (topRecipe == null || count <= 0 || initialStock == null || unlocked == null || !ChainRecipes.HasPositiveInput(topRecipe))
                return null;
            var stock = new Dictionary<int, long>(initialStock);
            var undo = new List<StockUndo>(128);
            var ctx = MakeCtx(topRecipe, stock, undo, unlocked, candidatesOf, fallbackOf, budget, true);
            return PlanRecipe(topRecipe, count, 1, ref ctx, out var root) ? root : null;
        }

        internal static int MaxBatchesInternal(RecipeProto topRecipe, int cap, Dictionary<int, long> stock, List<StockUndo> undo,
            Func<int, bool> unlocked, Func<int, List<RecipeProto>> candidatesOf, Func<int, RecipeProto> fallbackOf,
            int perTrialBudget = DefaultPredictBudget, int totalBudget = 4000)
        {
            if (topRecipe == null || cap <= 0 || stock == null || unlocked == null || !ChainRecipes.HasPositiveInput(topRecipe))
                return 0;
            bool TryCount(int n)
            {
                if (totalBudget <= 0) return false;
                int allow = Math.Min(perTrialBudget, totalBudget);
                var ctx = MakeCtx(topRecipe, stock, undo, unlocked, candidatesOf, fallbackOf, allow, false);
                int mark = undo.Count;
                bool ok = PlanRecipe(topRecipe, n, 1, ref ctx, out _);
                Rollback(stock, undo, mark);
                totalBudget -= (allow - ctx.Budget);
                return ok;
            }
            if (!TryCount(1)) return 0;
            if (cap == 1) return 1;

            int lo = 1, hi = 2;
            while (hi < cap && totalBudget > 0)
            {
                if (!TryCount(hi)) break;
                lo = hi;
                hi = hi > cap / 2 ? cap : hi * 2;
            }
            if (hi == cap && totalBudget > 0 && TryCount(cap)) return cap;
            while (lo + 1 < hi && totalBudget > 0)
            {
                int mid = lo + (hi - lo) / 2;
                if (TryCount(mid)) lo = mid;
                else hi = mid;
            }
            return lo;
        }

        public static int PlanMaxBatches(RecipeProto topRecipe, int cap, Dictionary<int, long> initialStock,
            Func<int, bool> unlocked, Func<int, List<RecipeProto>> candidatesOf, Func<int, RecipeProto> fallbackOf,
            int perTrialBudget = DefaultPredictBudget, int totalBudget = 4000)
        {
            if (initialStock == null) return 0;
            var stock = new Dictionary<int, long>(initialStock);
            var undo = new List<StockUndo>(64);
            return MaxBatchesInternal(topRecipe, cap, stock, undo, unlocked, candidatesOf, fallbackOf, perTrialBudget, totalBudget);
        }

        // Computes total batches across up to maxRounds sequential joint PlanNodes (handles >MaxSplitsPerInput cases
        // and cross-round leftover byproducts).
        internal static int SimulateJointMultiRound(RecipeProto topRecipe, int cap, Dictionary<int, long> stock, List<StockUndo> undo,
            Func<int, bool> unlocked, Func<int, List<RecipeProto>> candidatesOf, Func<int, RecipeProto> fallbackOf,
            int maxRounds, int perTrialBudget = DefaultPredictBudget)
        {
            int total = 0;
            for (int r = 0; r < maxRounds && total < cap; r++)
            {
                int rem = cap - total;
                int n = MaxBatchesInternal(topRecipe, rem, stock, undo, unlocked, candidatesOf, fallbackOf, perTrialBudget, 4000);
                if (n <= 0) break;
                var ctx = MakeCtx(topRecipe, stock, undo, unlocked, candidatesOf, fallbackOf, Math.Max(perTrialBudget, 512), false);
                int mark = undo.Count;
                if (!PlanRecipe(topRecipe, n, 1, ref ctx, out _))
                {
                    Rollback(stock, undo, mark);
                    break;
                }
                undo.RemoveRange(mark, undo.Count - mark);
                total += n;
            }
            return total;
        }

        // Honest shared-stock input display for UIReplicatorWindow:
        //   - Reserves direct stock across ALL inputs for 1 batch first (never double-counting shared carried stock
        //     between direct needs and another input's chain production).
        //   - When 1 batch IS craftable: every input is marked enough (grey), showing direct + extra craftable from
        //     what remains (guaranteed >= need[i] using the actual feasible 1-batch plan when backtracking was needed).
        //   - When 1 batch is NOT craftable: allocates remaining shared pool across shortages so at least one input
        //     reflects the true shortage (< need[i], red) — never "all inputs grey while Craft is disabled".
        public static bool ComputeInputDisplay(RecipeProto topRecipe, Dictionary<int, long> initialStock,
            Func<int, bool> unlocked, Func<int, List<RecipeProto>> candidatesOf, Func<int, RecipeProto> fallbackOf,
            int[] outCounts, bool[] outEnough, out bool craftable)
        {
            craftable = false;
            if (topRecipe?.Items == null || topRecipe.ItemCounts == null || initialStock == null || unlocked == null)
                return false;
            int len = Math.Min(topRecipe.Items.Length, topRecipe.ItemCounts.Length);
            if (outCounts == null || outEnough == null || outCounts.Length < len || outEnough.Length < len)
                return false;

            var stock = new Dictionary<int, long>(initialStock);
            var undo = new List<StockUndo>(64);
            var planCtx = MakeCtx(topRecipe, stock, undo, unlocked, candidatesOf, fallbackOf, DefaultPredictBudget, false);
            craftable = PlanRecipe(topRecipe, 1, 1, ref planCtx, out _);
            Rollback(stock, undo, 0);

            long[] directAll = new long[len];
            long[] reserved = new long[len];
            long[] shortage = new long[len];
            for (int i = 0; i < len; i++)
            {
                int item = topRecipe.Items[i];
                int need = topRecipe.ItemCounts[i];
                long avail = StockOf(stock, item);
                directAll[i] = avail;
                if (need <= 0) { outCounts[i] = (int)Math.Min(avail, int.MaxValue); outEnough[i] = true; continue; }
                long take = avail < need ? avail : need;
                reserved[i] = take;
                shortage[i] = need - take;
                if (take > 0) SetStock(stock, item, avail - take, null);
            }

            if (craftable)
            {
                // Every input can be satisfied jointly; show direct + craftable from remaining stock after reserving
                // other inputs' 1-batch direct needs (using direct+planned need as lower bound when recipes backtrack).
                for (int i = 0; i < len; i++)
                {
                    int item = topRecipe.Items[i];
                    int need = topRecipe.ItemCounts[i];
                    if (need <= 0) continue;
                    // Fast path for raw ores / uncraftable items: avoid cloning the stock dictionary.
                    long extra = StockOf(stock, item);
                    var rawCands = candidatesOf != null ? candidatesOf(item) : null;
                    var fb = (rawCands == null || rawCands.Count == 0) && fallbackOf != null ? fallbackOf(item) : null;
                    bool hasMaker = (rawCands != null && rawCands.Count > 0)
                        || (fb != null && unlocked(fb.ID) && ChainRecipes.Made(fb, item) > 0 && ChainRecipes.HasPositiveInput(fb));
                    if (hasMaker && reserved[i] + extra < int.MaxValue)
                    {
                        var trial = new Dictionary<int, long>(stock);
                        extra = ChainRecipes.SimulateMultiRoundItem(item, topRecipe.Results, int.MaxValue, trial,
                            unlocked, candidatesOf ?? (_ => Empty), fallbackOf, ChainRecipes.MaxSimulationRounds);
                    }
                    long shown = reserved[i] + extra;
                    if (shown < need) shown = need;
                    outCounts[i] = (int)Math.Min(shown, int.MaxValue);
                    outEnough[i] = true;
                }
                return true;
            }

            // Not craftable: greedily fulfill shortages from the SAME shared remaining pool without double-counting.
            var above = new List<int>();
            var onPath = new HashSet<int>();
            if (topRecipe.Results != null)
                for (int r = 0; r < topRecipe.Results.Length; r++)
                    if (topRecipe.Results[r] > 0 && onPath.Add(topRecipe.Results[r])) above.Add(topRecipe.Results[r]);

            bool anyShort = false;
            for (int i = 0; i < len; i++)
            {
                int item = topRecipe.Items[i];
                int need = topRecipe.ItemCounts[i];
                if (need <= 0) continue;
                if (shortage[i] <= 0)
                {
                    // Direct stock covers this input's 1-batch requirement; show total carried (including reserved).
                    long remOwn = StockOf(stock, item);
                    outCounts[i] = (int)Math.Min(reserved[i] + remOwn, int.MaxValue);
                    outEnough[i] = true;
                    continue;
                }
                long gained = DrainPartialForItem(item, shortage[i], topRecipe.Items, shortage, i, stock, undo,
                    above, onPath, unlocked, candidatesOf, fallbackOf);
                long totalHave = reserved[i] + gained;
                bool ok = totalHave >= need;
                if (!ok) anyShort = true;
                outCounts[i] = (int)Math.Min(totalHave, int.MaxValue);
                outEnough[i] = ok;
            }

            // Safety guarantee: if 1 batch could not be planned (e.g., budget exhausted on an extreme graph),
            // never leave every input green/grey while Craft is disabled.
            if (!anyShort && len > 0)
            {
                int weakest = 0;
                for (int i = 1; i < len; i++)
                    if (topRecipe.ItemCounts[i] > 0 && outCounts[i] < outCounts[weakest]) weakest = i;
                outEnough[weakest] = false;
            }
            return true;
        }

        static long DrainPartialForItem(int item, long want, int[] parentItems, long[] shortage, int idx,
            Dictionary<int, long> stock, List<StockUndo> undo, List<int> above, HashSet<int> onPath,
            Func<int, bool> unlocked, Func<int, List<RecipeProto>> candidatesOf, Func<int, RecipeProto> fallbackOf)
        {
            long gained = 0;
            long existing = StockOf(stock, item);
            if (existing > 0)
            {
                long take = existing < want ? existing : want;
                SetStock(stock, item, existing - take, null);
                shortage[idx] -= take;
                want -= take;
                gained += take;
            }
            if (want <= 0) return gained;

            bool added = onPath.Add(item);
            if (added) above.Add(item);
            try
            {
                var ctx = new SearchCtx
                {
                    Unlocked = unlocked,
                    CandidatesOf = candidatesOf,
                    FallbackOf = fallbackOf,
                    Stock = stock,
                    Undo = undo,
                    Above = above,
                    OnPath = onPath,
                    Budget = DefaultPredictBudget,
                    BuildTree = false
                };
                for (int split = 0; split < MaxSplitsPerInput && want > 0 && ctx.Budget > 0; split++)
                {
                    var ranked = RankCandidates(item, EligibleCandidates(item, ref ctx), ref ctx);
                    if (ranked == null || ranked.Count == 0) break;
                    bool progressed = false;
                    for (int ci = 0; ci < ranked.Count && ctx.Budget > 0; ci++)
                    {
                        var cand = ranked[ci];
                        int made = ChainRecipes.Made(cand, item);
                        if (made <= 0) continue;
                        int limit = (int)Math.Min((want + made - 1) / made, (long)int.MaxValue);
                        int b = MaxFeasibleSubBatches(cand, limit, 2, ref ctx);
                        if (b <= 0) continue;
                        int m = undo.Count;
                        long beforeShort = shortage[idx];
                        if (!PlanRecipe(cand, b, 2, ref ctx, out _)
                            || !ApplyChildOutputs(cand, b, parentItems, shortage, stock, undo))
                        {
                            shortage[idx] = beforeShort;
                            Rollback(stock, undo, m);
                            continue;
                        }
                        undo.RemoveRange(m, undo.Count - m);
                        long fed = beforeShort - shortage[idx];
                        gained += fed;
                        want -= fed;
                        long extraNow = StockOf(stock, item);
                        if (extraNow > 0 && want > 0)
                        {
                            long grab = extraNow < want ? extraNow : want;
                            SetStock(stock, item, extraNow - grab, null);
                            shortage[idx] -= grab;
                            gained += grab;
                            want -= grab;
                        }
                        progressed = true;
                        break;
                    }
                    if (!progressed) break;
                }
            }
            finally
            {
                if (added)
                {
                    onPath.Remove(item);
                    above.RemoveAt(above.Count - 1);
                }
            }
            return gained;
        }

        // Pure ForgeTask list emitter — takes delegates for creating tasks and drawing items from player storage so
        // it can be tested end-to-end headless (including full GameTick TaskFeed/TaskFeedAfter & CancelTask refund checks).
        public static ForgeTask EmitToQueue(
            List<ForgeTask> tasks,
            Dictionary<int, long> extraPool,
            PlanNode root,
            Func<int, int, ForgeTask> createTask,
            Func<int, int, int> takeFromPlayer,
            Action<int, int> refundToPlayer)
        {
            if (tasks == null || extraPool == null || root == null || createTask == null || takeFromPlayer == null)
                return null;
            int startCount = tasks.Count;
            var takenLog = new List<KeyValuePair<int, int>>();
            bool ok = EmitNode(tasks, extraPool, root, true, createTask, takeFromPlayer, takenLog, out var rootTask);
            if (!ok || rootTask == null)
            {
                if (tasks.Count > startCount) tasks.RemoveRange(startCount, tasks.Count - startCount);
                if (refundToPlayer != null)
                    for (int i = 0; i < takenLog.Count; i++)
                        if (takenLog[i].Value > 0) refundToPlayer(takenLog[i].Key, takenLog[i].Value);
                return null;
            }
            return rootTask;
        }

        static bool EmitNode(
            List<ForgeTask> tasks,
            Dictionary<int, long> extraPool,
            PlanNode node,
            bool isRoot,
            Func<int, int, ForgeTask> createTask,
            Func<int, int, int> takeFromPlayer,
            List<KeyValuePair<int, int>> takenLog,
            out ForgeTask task)
        {
            task = createTask(node.Recipe.ID, node.Count);
            if (task == null || task.itemIds == null || task.itemCounts == null || task.served == null)
                return false;
            int inLen = Math.Min(task.itemIds.Length, task.itemCounts.Length);
            long[] unfed = new long[inLen];

            // Pass 1: exact mirror of PlanRecipe Pass 1 — claim from existing extraPool first, remainder from player.
            for (int i = 0; i < inLen; i++)
            {
                int itemId = task.itemIds[i];
                long totalNeed = (long)node.Count * task.itemCounts[i];
                if (totalNeed > int.MaxValue) return false;
                int direct = i < node.TakeDirect.Length ? node.TakeDirect[i] : 0;
                long availExtra = StockOf(extraPool, itemId);
                int fromExtra = direct > 0 && availExtra > 0 ? (int)Math.Min((long)direct, availExtra) : 0;
                if (fromExtra > 0) SetStock(extraPool, itemId, availExtra - fromExtra, null);
                int fromBag = direct - fromExtra;
                if (fromBag > 0)
                {
                    int got = takeFromPlayer(itemId, fromBag);
                    if (got > 0)
                    {
                        takenLog.Add(new KeyValuePair<int, int>(itemId, got));
                        task.served[i] += got;
                    }
                    if (got < fromBag) return false;
                }
                unfed[i] = totalNeed - direct;
            }

            // Pass 2: emit direct children in exact plan order (each recursive subtree stays contiguous before parent).
            var directChildren = new List<ForgeTask>(node.Children != null ? node.Children.Count : 0);
            if (node.Children != null)
            {
                for (int ci = 0; ci < node.Children.Count; ci++)
                {
                    var childPlan = node.Children[ci];
                    if (!EmitNode(tasks, extraPool, childPlan, false, createTask, takeFromPlayer, takenLog, out var childTask))
                        return false;
                    directChildren.Add(childTask);
                    if (!ApplyChildOutputs(childPlan.Recipe, childPlan.Count, task.itemIds, unfed, extraPool, null))
                        return false;
                }
            }

            // Pass 3: any remaining unfed need must have come from grandchild byproducts currently in extraPool.
            for (int i = 0; i < inLen; i++)
            {
                if (unfed[i] <= 0) continue;
                int itemId = task.itemIds[i];
                long availExtra = StockOf(extraPool, itemId);
                if (availExtra < unfed[i]) return false;
                SetStock(extraPool, itemId, availExtra - unfed[i], null);
                unfed[i] = 0;
            }

            // Mirror vanilla merge optimization for childless consecutive identical top-level tasks (overflow-safe).
            if (isRoot && directChildren.Count == 0 && tasks.Count > 0 && tasks[tasks.Count - 1].recipeId == task.recipeId)
            {
                var prev = tasks[tasks.Count - 1];
                bool canMerge = (long)prev.count + task.count <= int.MaxValue && prev.served.Length == task.served.Length;
                for (int k = 0; canMerge && k < prev.served.Length; k++)
                    if (prev.itemIds[k] != task.itemIds[k] || (long)prev.served[k] + task.served[k] > int.MaxValue)
                        canMerge = false;
                if (canMerge)
                {
                    prev.count += task.count;
                    for (int k = 0; k < prev.served.Length; k++) prev.served[k] += task.served[k];
                    task = prev;
                    return true;
                }
            }

            int parentIdx = tasks.Count;
            for (int i = 0; i < directChildren.Count; i++)
                directChildren[i].parentTaskIndex = parentIdx;
            tasks.Add(task);
            return true;
        }
    }
}

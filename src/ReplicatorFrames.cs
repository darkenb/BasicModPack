using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace BasicModPack
{
    // Replicator window, two marks for what the replicator can craft right now from what you carry (the answer the Craft
    // button gives: inputs made along the way, delivery slots and queue count, as do Best chain recipe and Multifunction's
    // "all items handcraftable"):
    //  - a green copy of the white selection frame around every craftable recipe of the open tab;
    //  - a green badge dot in the top-right corner of every tab that holds at least one craftable recipe.
    // Grid dimensions (14x8 vanilla, 17x7 GenesisBook, etc.) are read live from the replicator material/rect so frames
    // never shift onto empty cells or spill outside the grid. Nothing in the game or save is modified.
    public static class ReplicatorFrames
    {
        public static ConfigEntry<bool> Enabled;

        const float CellSize = 46f;
        const int EvaluationsPerFrame = 24;
        static readonly Color Green = new Color(0.25f, 0.95f, 0.4f, 1f);

        struct Entry { public bool Ok; public int Version; }

        static readonly Dictionary<int, Entry> known = new Dictionary<int, Entry>();
        static readonly Dictionary<int, List<RecipeProto>> tabRecipes = new Dictionary<int, List<RecipeProto>>();
        static readonly HashSet<int> tabHas = new HashSet<int>();
        static readonly Dictionary<int, GameObject> marks = new Dictionary<int, GameObject>();
        static readonly Dictionary<int, bool> markShown = new Dictionary<int, bool>();
        static readonly List<int> tabKeyScratch = new List<int>();

        static readonly FieldInfo protoField = AccessTools.Field(typeof(UIReplicatorWindow), "recipeProtoArray");
        static readonly FieldInfo indexField = AccessTools.Field(typeof(UIReplicatorWindow), "recipeIndexArray");
        static readonly FieldInfo selectedField = AccessTools.Field(typeof(UIReplicatorWindow), "selectedRecipe");
        static readonly FieldInfo currentTypeField = AccessTools.Field(typeof(UIReplicatorWindow), "currentType");

        static GameObject[] frames;
        static bool[] shown;
        static Transform framesParent;
        static int frameCols, frameRows;

        static UIReplicatorWindow marksWindow;
        static int marksTabCount;
        static Sprite dot;

        static RecipeProto[] indexedRecipes;
        static IconSet indexedIconSet;
        static int indexedUnlockCount = -1, indexedCols, indexedRows;
        static int lastExactCols;

        static Harmony harmony;
        static bool warned;

        // Set when the queue changes (Craft, cancel): the open tab is then evaluated in full on the next frame.
        static bool queueChanged;
        // Where the per-frame budget ran out on the open tab: the next frame starts there, so while crafting keeps
        // changing the inventory every recipe still gets its turn instead of only the first ones.
        static int scanStart;

        public static void Apply()
        {
            harmony = new Harmony(Plugin.Guid + ".Frames");
            harmony.PatchAll(typeof(ReplicatorFrames));
        }

        public static void Unapply()
        {
            harmony?.UnpatchSelf();
            harmony = null;
            Reset();
        }

        // New game or back to the menu: clear cached answers and destroy UI copies belonging to the old window.
        public static void Reset()
        {
            known.Clear();
            tabRecipes.Clear();
            tabHas.Clear();
            DestroyFrames();
            DestroyMarks();
            indexedRecipes = null;
            indexedIconSet = null;
            indexedUnlockCount = -1;
            indexedCols = 0;
            indexedRows = 0;
            lastExactCols = 0;
            queueChanged = false;
            scanStart = 0;
        }

        static void DestroyFrames()
        {
            if (frames != null)
                foreach (var f in frames)
                    if (f != null) UnityEngine.Object.Destroy(f);
            frames = null;
            shown = null;
            framesParent = null;
            frameCols = 0;
            frameRows = 0;
        }

        static void DestroyMarks()
        {
            foreach (var m in marks.Values)
                if (m != null) UnityEngine.Object.Destroy(m);
            marks.Clear();
            markShown.Clear();
            marksWindow = null;
            marksTabCount = 0;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.AddTask))]
        [HarmonyPatch(typeof(MechaForge), nameof(MechaForge.CancelTask))]
        static void AfterQueueChange() => queueChanged = true;

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UIReplicatorWindow), "_OnUpdate")]
        static void AfterUpdate(UIReplicatorWindow __instance)
        {
            try { Refresh(__instance); }
            catch (Exception e)
            {
                if (!warned) Plugin.Log.LogError("Craftable frames: " + e);
                warned = true;
                HideAll();
            }
        }

        // Read the actual grid dimensions (14x8 vanilla, 17x7 GenesisBook, etc.). The column count comes first from the
        // shown recipes themselves: the window put each at slot row * cols + col of its own GridIndex, so any recipe below
        // the first row gives cols exactly. The shader/rect guess alone returned 14 under GenesisBook in game and
        // shifted frames onto empty cells.
        static void ReadGridSize(UIReplicatorWindow w, RecipeProto[] protos, out int cols, out int rows)
        {
            ReadGridGuess(w, out cols, out rows);
            int exact = ColsFromShown(protos);
            if (exact > 0) lastExactCols = exact; else exact = lastExactCols;  // one-row tabs keep the last known width
            if (exact > 0 && exact != cols)
            {
                cols = exact;
                rows = Math.Max(1, protos.Length / exact);
            }
        }

        // 0 when the open tab has no recipe below its first row (then any cols places the first row the same).
        static int ColsFromShown(RecipeProto[] protos)
        {
            for (int i = 0; i < protos.Length; i++)
            {
                var p = protos[i];
                if (p == null) continue;
                int row = p.GridIndex % 1000 / 100 - 1, col = p.GridIndex % 100 - 1;
                if (row < 1 || col < 0 || i < col || (i - col) % row != 0) continue;
                int c = (i - col) / row;
                if (c > col) return c;
            }
            return 0;
        }

        static void ReadGridGuess(UIReplicatorWindow w, out int cols, out int rows)
        {
            cols = 14;
            rows = 8;
            var mat = w.recipeBg != null ? w.recipeBg.material : null;
            if (mat != null && mat.HasProperty("_Grid"))
            {
                var g = mat.GetVector("_Grid");
                int c = Mathf.RoundToInt(g.x);
                int r = Mathf.RoundToInt(g.y);
                if (c > 0 && r > 0 && c * r <= 256)
                {
                    cols = c;
                    rows = r;
                    return;
                }
            }
            if (w.recipeGroup != null)
            {
                int c = Mathf.RoundToInt(w.recipeGroup.sizeDelta.x / CellSize);
                int r = Mathf.RoundToInt(w.recipeGroup.sizeDelta.y / CellSize);
                if (c > 0 && r > 0 && c * r <= 256)
                {
                    cols = c;
                    rows = r;
                }
            }
        }

        static void Refresh(UIReplicatorWindow w)
        {
            var sel = w.recipeSelImage;
            var forge = GameMain.mainPlayer?.mecha?.forge;
            var protos = protoField?.GetValue(w) as RecipeProto[];
            var icons = indexField?.GetValue(w) as uint[];
            // Sandbox / Multifunction "obtain directly" spawns items without crafting: nothing to mark there.
            if (Enabled == null || !Enabled.Value || sel == null || forge?.player?.package?.grids == null || protos == null
                || icons == null || GameMain.history == null || w.isInstantItem)
            {
                HideAll();
                return;
            }

            ReadGridSize(w, protos, out int cols, out int rows);
            int cells = cols * rows;
            if (!EnsureFrames(sel, cols, rows)) return;
            EnsureMarks(w);
            EnsureTabRecipes(cols, rows, Math.Min(protos.Length, icons.Length));

            int stateVersion = ChainRecipes.SimStateVersion(forge);
            var selected = selectedField?.GetValue(w) as RecipeProto;
            int activeTab = currentTypeField != null ? (int)currentTypeField.GetValue(w) : 1;
            bool full = queueChanged;
            queueChanged = false;
            int budget = full ? int.MaxValue : EvaluationsPerFrame;
            int n = Math.Min(Math.Min(protos.Length, icons.Length), cells);

            bool activeTabAnyCraftable = false;
            if (scanStart >= cells) scanStart = 0;
            int nextStart = -1;
            for (int k = 0; k < cells; k++)
            {
                int i = (scanStart + k) % cells;
                bool frameOn = false;
                var r = i < n ? protos[i] : null;
                if (r != null && icons[i] != 0)
                {
                    if (r == selected)
                    {
                        // The window has just updated okButton from the game's own plan; keep the white frame crisp on top.
                        var ok = w.okButton;
                        bool canCraft = ok != null && ok.button != null && ok.button.interactable;
                        known[r.ID] = new Entry { Ok = canCraft, Version = stateVersion };
                        if (canCraft) activeTabAnyCraftable = true;
                        frameOn = false;
                    }
                    else
                    {
                        bool canCraft = EvaluateCached(forge, r, stateVersion, ref budget, out bool upToDate);
                        if (!upToDate && nextStart < 0) nextStart = i;
                        if (canCraft)
                        {
                            activeTabAnyCraftable = true;
                            frameOn = true;
                        }
                    }
                }
                if (shown[i] != frameOn)
                {
                    shown[i] = frameOn;
                    frames[i].SetActive(frameOn);
                }
            }

            scanStart = nextStart < 0 ? 0 : nextStart;
            if (full) budget = EvaluationsPerFrame;  // the other tabs' dots keep the normal pace

            // The dot follows the frames: while the queue keeps changing the inventory the tab is never "complete",
            // and waiting for that left a dot on tabs whose frames had all gone.
            if (activeTabAnyCraftable) tabHas.Add(activeTab);
            else tabHas.Remove(activeTab);

            UpdateOtherTabs(forge, activeTab, stateVersion, ref budget);
            ShowMarks();
        }

        // Returns cached craftable state for `r`, refreshing against `stateVersion` while frame budget lasts.
        // Non-handcraftable recipes short-circuit immediately without consuming planner budget.
        static bool EvaluateCached(MechaForge forge, RecipeProto r, int stateVersion, ref int budget, out bool upToDate)
        {
            if (!r.Handcraft || !GameMain.history.RecipeUnlocked(r.ID))
            {
                known[r.ID] = new Entry { Ok = false, Version = stateVersion };
                upToDate = true;
                return false;
            }
            bool have = known.TryGetValue(r.ID, out var e);
            if (have && e.Version == stateVersion)
            {
                upToDate = true;
                return e.Ok;
            }
            if (budget > 0)
            {
                budget--;
                e = new Entry { Ok = Craftable(forge, r), Version = stateVersion };
                known[r.ID] = e;
                upToDate = true;
                return e.Ok;
            }
            upToDate = false;
            return have && e.Ok;
        }

        // For every tab other than the active one, we only need to know if >= 1 recipe is craftable.
        // Short-circuits a tab immediately as soon as one craftable recipe is found for the current stateVersion.
        static void UpdateOtherTabs(MechaForge forge, int activeTab, int stateVersion, ref int budget)
        {
            tabKeyScratch.Clear();
            foreach (int k in marks.Keys) tabKeyScratch.Add(k);
            for (int ti = 0; ti < tabKeyScratch.Count; ti++)
            {
                int tab = tabKeyScratch[ti];
                if (tab == activeTab) continue;
                if (!tabRecipes.TryGetValue(tab, out var list) || list.Count == 0)
                {
                    tabHas.Remove(tab);
                    continue;
                }
                // Fast check: already have a fresh positive hit in this tab?
                bool foundFresh = false;
                for (int i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (known.TryGetValue(r.ID, out var e) && e.Version == stateVersion && e.Ok)
                    {
                        foundFresh = true;
                        break;
                    }
                }
                if (foundFresh)
                {
                    tabHas.Add(tab);
                    continue;
                }

                // Re-check last known "craftable" answers first (they alone keep a dot), then the rest, until one
                // craftable recipe turns up or the frame budget runs out. The dot is the last known answer, like the frames.
                bool staleOk = false;
                for (int pass = 0; pass < 2 && !foundFresh; pass++)
                    for (int i = 0; i < list.Count; i++)
                    {
                        var r = list[i];
                        bool wasOk = known.TryGetValue(r.ID, out var e) && e.Ok;
                        if (wasOk != (pass == 0)) continue;
                        bool canCraft = EvaluateCached(forge, r, stateVersion, ref budget, out bool upToDate);
                        if (canCraft && upToDate) { foundFresh = true; break; }
                        if (canCraft) staleOk = true;  // budget ran out before this one was re-checked
                    }
                if (foundFresh || staleOk) tabHas.Add(tab);
                else tabHas.Remove(tab);
            }
        }

        // Mirrors UIReplicatorWindow.RefreshRecipeIcons() across all tabs using live (cols, rows).
        static void EnsureTabRecipes(int cols, int rows, int arrayLen)
        {
            var all = LDB.recipes?.dataArray;
            var history = GameMain.history;
            var iconSet = GameMain.iconSet;
            if (all == null || history?.recipeUnlocked == null || iconSet?.recipeIconIndex == null) return;
            int unlockCount = history.recipeUnlocked.Count;
            if (indexedRecipes == all && indexedIconSet == iconSet && indexedUnlockCount == unlockCount
                && indexedCols == cols && indexedRows == rows)
                return;

            indexedRecipes = all;
            indexedIconSet = iconSet;
            indexedUnlockCount = unlockCount;
            indexedCols = cols;
            indexedRows = rows;

            int cells = Math.Min(cols * rows, arrayLen);
            var iconIdx = iconSet.recipeIconIndex;
            var perTabSlots = new Dictionary<int, RecipeProto[]>();
            for (int i = 0; i < all.Length; i++)
            {
                var r = all[i];
                if (r == null || r.GridIndex < 1101 || !history.RecipeUnlocked(r.ID)) continue;
                int type = r.GridIndex / 1000;
                int row = (r.GridIndex - type * 1000) / 100 - 1;
                int col = r.GridIndex % 100 - 1;
                if (type < 1 || row < 0 || col < 0 || row >= rows || col >= cols) continue;
                int slot = row * cols + col;
                if (slot < 0 || slot >= cells) continue;
                if (r.ID < 0 || r.ID >= iconIdx.Length || iconIdx[r.ID] == 0) continue;
                if (!perTabSlots.TryGetValue(type, out var slots))
                    perTabSlots[type] = slots = new RecipeProto[cells];
                slots[slot] = r;
            }

            tabRecipes.Clear();
            foreach (var kv in perTabSlots)
            {
                var list = new List<RecipeProto>();
                var slots = kv.Value;
                for (int i = 0; i < slots.Length; i++)
                    if (slots[i] != null) list.Add(slots[i]);
                tabRecipes[kv.Key] = list;
            }
        }

        static bool Craftable(MechaForge forge, RecipeProto r)
        {
            if (!r.Handcraft || !GameMain.history.RecipeUnlocked(r.ID)) return false;
            int batches = ChainRecipes.PredictTotalBatches(forge, r.ID, 1, false);
            return batches < 0 ? !ChainRecipes.HasPositiveInput(r) : batches >= 1;
        }

        static void HideAll()
        {
            if (frames != null)
                for (int i = 0; i < frames.Length; i++)
                {
                    if (shown[i] && frames[i] != null) frames[i].SetActive(false);
                    shown[i] = false;
                }
            tabKeyScratch.Clear();
            foreach (int k in markShown.Keys) tabKeyScratch.Add(k);
            for (int i = 0; i < tabKeyScratch.Count; i++)
            {
                int k = tabKeyScratch[i];
                if (markShown[k] && marks.TryGetValue(k, out var m) && m != null) m.SetActive(false);
                markShown[k] = false;
            }
        }

        // One copy of the selection frame per grid cell, tinted green, in the same parent and just under the selection frame.
        static bool EnsureFrames(Image sel, int cols, int rows)
        {
            var parent = sel.transform.parent;
            int cells = cols * rows;
            if (frames != null && frames.Length == cells && frames[0] != null && framesParent == parent
                && frameCols == cols && frameRows == rows)
                return true;
            DestroyFrames();
            if (parent == null || sel.gameObject == null) return false;
            frames = new GameObject[cells];
            shown = new bool[cells];
            framesParent = parent;
            frameCols = cols;
            frameRows = rows;
            int at = sel.transform.GetSiblingIndex();
            for (int i = 0; i < cells; i++)
            {
                var go = UnityEngine.Object.Instantiate(sel.gameObject, parent);
                go.name = "BUG craftable frame";
                foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                    if (!(mb is Graphic)) UnityEngine.Object.Destroy(mb);
                foreach (var g in go.GetComponentsInChildren<Graphic>(true))
                {
                    float a = g.color.a > 0.01f ? g.color.a : 1f;
                    g.color = new Color(Green.r, Green.g, Green.b, a);
                    g.raycastTarget = false;
                }
                var rect = (RectTransform)go.transform;
                rect.anchoredPosition = new Vector2((i % cols) * CellSize - 1f, -(i / cols) * CellSize + 1f);
                go.transform.SetSiblingIndex(at);
                at++;
                go.SetActive(false);
                frames[i] = go;
            }
            return true;
        }

        // Discover the game's two tab buttons (tabs 1 & 2) plus every CommonAPI UITabButton (tabs 3+).
        static void FindTabs(UIReplicatorWindow w, Dictionary<int, RectTransform> into)
        {
            if (w.typeButton1 != null && w.typeButton1.transform is RectTransform rt1) into[1] = rt1;
            if (w.typeButton2 != null && w.typeButton2.transform is RectTransform rt2) into[2] = rt2;
            foreach (var mb in w.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null || mb.GetType().Name != "UITabButton") continue;
                var idxField = mb.GetType().GetField("tabIndex");
                if (idxField == null) continue;
                int index = (int)idxField.GetValue(mb);
                if (index < 1) continue;
                RectTransform target = null;
                var btnField = mb.GetType().GetField("button");
                if (btnField?.GetValue(mb) is UIButton uiBtn && uiBtn != null && uiBtn.transform is RectTransform btnRt
                    && btnRt.rect.width >= 20f && btnRt.rect.height >= 20f)
                    target = btnRt;
                if (target == null) target = mb.transform as RectTransform;
                if (target != null) into[index] = target;
            }
        }

        // Crisp green circle with a subtle dark rim so it reads clearly on both unselected and highlighted tabs.
        static Sprite Dot()
        {
            if (dot != null) return dot;
            const int size = 32;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            float c = (size - 1) / 2f;
            const float outerR = 14.5f, innerR = 11.2f;
            var rim = new Color(0.04f, 0.22f, 0.08f, 0.92f);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float d = Mathf.Sqrt((x - c) * (x - c) + (y - c) * (y - c));
                    if (d <= innerR - 0.75f)
                        tex.SetPixel(x, y, Green);
                    else if (d <= innerR + 0.75f)
                    {
                        float t = Mathf.InverseLerp(innerR - 0.75f, innerR + 0.75f, d);
                        tex.SetPixel(x, y, Color.Lerp(Green, rim, t));
                    }
                    else
                    {
                        float a = Mathf.Clamp01((outerR - d) / 1.25f) * rim.a;
                        tex.SetPixel(x, y, new Color(rim.r, rim.g, rim.b, a));
                    }
                }
            tex.Apply();
            dot = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f));
            dot.hideFlags = HideFlags.HideAndDontSave;
            return dot;
        }

        static void EnsureMarks(UIReplicatorWindow w)
        {
            bool rebuild = marksWindow != w;
            if (!rebuild)
            {
                foreach (var m in marks.Values)
                    if (m == null) { rebuild = true; break; }
            }
            if (!rebuild && w.recipeGroup != null)
            {
                int childCount = w.recipeGroup.childCount;
                if (childCount != marksTabCount) rebuild = true;
            }
            if (!rebuild) return;

            DestroyMarks();
            marksWindow = w;
            var tabs = new Dictionary<int, RectTransform>();
            FindTabs(w, tabs);
            foreach (var kv in tabs)
            {
                var go = new GameObject("BUG craftable tab mark", typeof(RectTransform));
                var rt = (RectTransform)go.transform;
                rt.SetParent(kv.Value, false);
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 1f);
                rt.sizeDelta = new Vector2(11f, 11f);
                rt.anchoredPosition = new Vector2(-5f, -5f);
                rt.SetAsLastSibling();
                var img = go.AddComponent<Image>();
                img.sprite = Dot();
                img.color = Color.white;
                img.raycastTarget = false;
                go.SetActive(false);
                marks[kv.Key] = go;
                markShown[kv.Key] = false;
            }
            marksTabCount = w.recipeGroup != null ? w.recipeGroup.childCount : 0;
        }

        static void ShowMarks()
        {
            foreach (var kv in marks)
            {
                bool on = tabHas.Contains(kv.Key);
                if (markShown[kv.Key] != on)
                {
                    markShown[kv.Key] = on;
                    kv.Value.SetActive(on);
                }
            }
        }
    }
}

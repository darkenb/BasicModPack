# Changelog

## 1.3.2

- **Craftable frames**: a tab's green dot could stay on with no green frame in the tab while a long replicator queue kept changing the inventory, because the dot waited for every recipe of the tab to be re-checked first. The dot now follows the same last known answers as the frames, and on other tabs recipes last seen craftable are re-checked first.

## 1.3.1

- **Craftable frames**: with GenesisBook (17×7 grid) the green frames could land on empty cells because the grid width was read as 14. The width now comes from where the window itself placed the shown recipes, so frames always sit on their recipe.
- **Craftable frames**: pressing Craft (or cancelling a task) now re-evaluates every recipe of the open tab on the next frame, so frames of recipes that shared the used-up inputs update at once instead of after clicking elsewhere. While crafting keeps changing the inventory, the per-frame check also resumes where it stopped, so no recipe is left with an old answer.
- New, always on: **Pump side outputs**. GenesisBook's large water pump has two more belt ports on its sides that were only decoration. They are now real outputs: every connected port, main and sides, gets up to the game's one stack per tick, so three belts carry up to three times what one does (the pump stops filling at 50 stored items, so the belts set the real flow). Building a belt on a side port no longer takes over the main port's belt; pumps where it did are put right on load. Nothing is saved; the connections are read back from the game's own entity connections on load.

## 1.3.0

- New switch **Craftable frames** (ON by default): in the replicator window, every recipe you can craft right now from your inventory gets a green copy of the white selection frame, and every tab along the top that has at least one craftable recipe gets a green dot in its top-right corner. Reads the replicator's live grid size (`14×8` vanilla, `17×7` GenesisBook, etc.) so frames never shift onto empty cells or outside the grid. Uses the same planner as the Craft button (inputs made along the way, active delivery slots, queue leftovers, **Best chain recipe** alternatives) and follows live `RecipeProto.Handcraft`, so Multifunction's *all items handcraftable* mode is honoured. Evaluations are driven by live inventory/queue/handcraft state changes and spread over frames; nothing is drawn in sandbox *obtain directly* mode.

## 1.2.3

- **Best chain recipe**: added **Chain uses all recipes** switch (`ON` by default) so chain production covers every unlocked handcraftable alternative recipe (including `BUG_OreEnrichment` Enrichment / Catalysis / Au-Ag / Recycling, Dark Fog drop recipes, GenesisBook and MoreMegaStructure) for finished products as well; converter-only non-handcraft recipes (`BUG_Reclamation` Trash Converter) and zero-input recipes stay excluded.
- **Joint multi-recipe chain planner (`ChainPlanner`)**: solves single-batch multi-recipe splitting (attaching multiple alternative child `ForgeTask` entries to the same `parentTaskIndex`, 100% vanilla save & `CancelTask` compatible, including `DeliverySlotsTweaks` active delivery slots and full rollback/refund on failure), reserves direct stock for all sibling inputs before crafting shortages, runs bounded DFS backtracking across competing alternative recipes sharing scarce ingredients, mirrors `MechaForge.GameTick`'s direct-parent `TaskFeed` priority to prevent byproduct deadlocks, and hooks `MechaForge.TryAddTask` / `PredictTaskCount` / `AddTask` / `TryTaskWithTestPackage` postfixes so both the vanilla Craft button and `DSPReplicatorPlus` benefit.
- **Shared-stock input display API (`PredictInputDisplay`)**: consumed by `BUG_UIFix` so recipe inputs no longer double-count shared carried stock and never show all inputs grey while the Craft button is disabled; also verifies against native `MechaForge.TryAddTask(id, 1)` when `ComputeInputDisplay` reports uncraftable so unlocked 0-input/self-input recipes never show bogus red shortages while Craft is enabled.
- **Multi-round simulation & cache refresh**: added non-mutating `SimulateMultiRound` / `PredictTotalBatches` / `PredictTotalItem` helpers (used by `BUG_UIFix`) with `int` multiplication overflow guards and zero-copy undo-log trial consumption, raised `ObtainableCore` depth limit from `8` to `20` (matching vanilla `MechaForge.iterLevel <= 20`) while keeping strict `O(V + E)` Tarjan/bounded cycle memoization, preserved each item's own fallback `handcraft` recipe inside `ChainPlanner` (`DefaultPredictBudget = 640`, incl. unlocked 0-input recipes under all-handcraft), tracked live `RecipeProto.Handcraft` signatures + `candCacheGen` in simulation caches so `allhandcraft` toggles and new research invalidate stale `0` counts immediately, cached per-item candidate lists and `UsesDarkFog` flags, replaced `RefineDirectInputs`'s `StorageComponent` clones with in-memory undo-log checks, checked `DeliverySlotsTweaks.Plugin.UseLogisticSlots`, stopped invalidating caches on active craft `count--` ticks (using structural `QueueStamp` + `QueueChangeSeq`), and invalidated caches immediately after `MechaForge.AddTask` for sequential multi-round queueing (`BUG_ModsPatch`).

## 1.2.2

- **Best chain recipe**: stop memoizing cycle-truncated sub-results in `Obtainable`, and verify direct-input alternate recipes against real `MechaForge.TryAddTask` / `PredictTaskCount` (cached by inventory/queue/recipe signature) whenever another candidate's optimistic score could beat the heuristic winner — avoiding low-yield picks caused by shared-input double counting or `iterLevel > 20`.

## 1.2.1

- **Fuel generators in range**: prevented `short` overflow on `fuelCount` and `fuelInc` (e.g. with large stack multipliers), capped `BUG_Reclamation` Incinerator (`fuelMask == 32`) fill at 1000, added `fuelMask` bounds checks, called `SetNewFuel` whenever `fuelCount == 0`, and respected GenesisBook's airless-planet thermal fuel restriction.
- **Clear ruins in range**: worked around the game's `GetRemovableDFGBaseRuinIds()` early-`break` bug so multiple geothermal plants/prebuilds on Dark Fog base ruins are all protected, and cleared dangling `prebuildPool.ruinId` references.
- **Fill stations & Storage limit**: capped vessel fills to 64 (matching game limit), added null/bounds guards, called `NotifyStorageChange()` after setting storage limits, and parsed integers with `InvariantCulture`.
- **Upgrade & Pick up drops in range**: replaced `package.isFull` with exact per-item capacity tracking (partial stacks + filtered/unfiltered empty slots) so items no longer spill onto the ground, reused the capacity dictionary with an empty-trash early exit to eliminate periodic allocations; honored explicit `Pick none` (`0`) exclusion for soil pile (`1099`); switched periodic ticks to `Time.unscaledTime`.
- **Station templates**: keyed open station by `(planetId, stationId, protoId)`, hid window on pause, avoided overwriting the templates file after a transient read failure, applied every template slot directly (clearing slots left empty by the template and deduplicating any duplicate template slot IDs, returning replaced items via `SetStationStorage` as in 1.2.0), preserved template auto-replenish settings during `Apply()`, checked `Write()` success before confirming save, generated non-colliding default names, rejected `Infinity` positions, clamped windows to viewport, and saved position on close/hide.
- **Control panel copy/paste**: localized all tooltips and popups (EN/ZH/TR) with live language refresh, cached per-row button/icon references (zero per-frame scans), honored `Enabled` toggle immediately in `Update()`, prevented duplicate station storage slots when a stocked slot is kept, and used `new Button.ButtonClickedEvent()`.
- **Best chain recipe**: seeded top-level recipe outputs into `above`, scored candidates consuming any ancestor item `0` even when some is carried, isolated per-recipe choices within a frame, read the `test` package in `TryTaskWithTestPackage`, gated delivery slot counting on `DeliverySlotsTweaks` + active unlocked slots, guarded `depth` with `out bool __state`, checked `Made(r, item) > 0`, and wrapped patching in `try/catch`.
- **Alerts, Build counter, Auto replenish & Panel**: reset all session caches (`PanelCopy`, `PowerAlert`, `StationAlert` `GameData` ref, `StationTemplates`, `LootPickup`, `GameTweaks`, `ChainRecipes`) on menu/save transitions; replaced string alert keys with reusable packed `long` sets; clamped `Build counter` to viewport, hid it over UI, and cached formatted text; closed panel with `ESC`, guarded `Apply`/`Apply all` calls in `try/catch`, clamped negative storage-limit inputs, guarded `Lang.T` enum index, fixed `NextSlot` returning `0` on empty planets, and added `OnDestroy()` cleanup.

## 1.2.0

- New switch **Auto replenish**: the arrow button on drone, vessel and bot slots is on for every logistics station and distributor: new, copied and loaded. Only the planet you are on is filled from your inventory, one building after another.
- New switch **Distributor item from depot**: a copied distributor placed on a depot that holds items picks its item from the depot instead of keeping the copied one.
- New switch **Control panel copy/paste**: a copy/paste button on control panel rows of stations, distributors and advanced mining machines copies settings, item slots and filters onto other buildings of the same type, one by one; right click on any of these buttons cancels the copy.

## 1.1.2

- Best chain recipe: an input could be given a recipe that needs an item made from that input, for example tar from coal and hydrogen while the hydrogen was made from tar. The replicator could then not make the input at all: with GenesisBook, deuterium for plasma capsules showed 0 although it could be made from crude oil. Such loops are no longer chosen.

## 1.1.1

- Best chain recipe: inputs the replicator makes on the way now count when recipes are compared. Enriched stone bricks are chosen when you carry stone that can be crushed into dust, not only when you carry the dust itself.
- Storage limit in range: the slot box no longer shows the name of the last opened station.

## 1.1.0

- New switch **Best chain recipe** (Always on, ON by default): when the replicator makes a missing input along the way, it uses the recipe that can make the most of it from what you carry, among every recipe that makes it, other mods' included. Dark Fog drops are spent on basic materials only, never on finished products.

## 1.0.0

- First release: pack panel (Ctrl+Shift+B) in two parts.
- One-time actions, each with Apply, plus Apply all: upgrade belts and sorters, fill stations with drones, vessels and warpers, fuel generators, clear ruins, set storage limits, all within construction range.
- Always on, each with ON/OFF: pick up drops in range (Apply while off), station templates, power warning, station stock warning, build counter.
- Texts in English, Turkish and Chinese, chosen on the panel.

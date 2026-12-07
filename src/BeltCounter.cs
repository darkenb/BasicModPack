using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BasicModPack
{
    // While building, a line beside the cursor: how many of the held building you carry, and for a dragged belt line how many
    // pieces it takes.
    public static class BeltCounter
    {
        public static ConfigEntry<bool> Enabled;
        static Text label;
        static int lastItem = -1, lastCarried = -1, lastPlacing = -1;
        static Language lastLang = (Language)(-1);

        public static string Line(string item, int carried, int placing) =>
            placing > 0 ? Lang.F("{0}: {1} to place, {2} carried", item, placing, carried) + (placing > carried ? Lang.F(" ({0} short)", placing - carried) : "") : Lang.F("{0}: {1} carried", item, carried);

        public static void Tick()
        {
            if (!Enabled.Value || (EventSystem.current != null && EventSystem.current.IsPointerOverGameObject())
                || !TryCurrent(out var item, out int carried, out int placing))
            {
                Hide();
                return;
            }
            if (label == null) Build();
            if (item.ID != lastItem || carried != lastCarried || placing != lastPlacing || Lang.Current != lastLang)
            {
                lastItem = item.ID;
                lastCarried = carried;
                lastPlacing = placing;
                lastLang = Lang.Current;
                label.text = Line(item.name, carried, placing);
            }
            if (!label.gameObject.activeSelf)
            {
                label.gameObject.SetActive(true);
                label.transform.SetAsLastSibling();
            }
            var parent = (RectTransform)label.transform.parent;
            var cam = UIRoot.instance?.overlayCanvas != null ? UIRoot.instance.overlayCanvas.worldCamera : null;
            if (RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, Input.mousePosition, cam, out var local))
            {
                float w = Mathf.Max(80f, label.preferredWidth);
                float h = Mathf.Max(22f, label.preferredHeight);
                Rect area = parent.rect;
                float x = Mathf.Clamp(local.x + 24f, area.xMin + 8f, Mathf.Max(area.xMin + 8f, area.xMax - w - 8f));
                float y = Mathf.Clamp(local.y - 24f, area.yMin + h + 8f, area.yMax - 8f);
                label.rectTransform.localPosition = new Vector3(x, y, 0f);
            }
        }

        public static void Hide()
        {
            if (label != null && label.gameObject.activeSelf) label.gameObject.SetActive(false);
        }

        static bool TryCurrent(out ItemProto item, out int carried, out int placing)
        {
            item = null;
            carried = placing = 0;
            Player player = GameMain.mainPlayer;
            var build = player?.controller?.actionBuild;
            if (build == null || player.controller.cmd.mode != 1 || player.package == null) return false;
            item = LDB.items?.Select(player.controller.cmd.refId);
            if (item == null) return false;
            carried = player.package.GetItemCount(item.ID) + (player.inhandItemId == item.ID ? player.inhandItemCount : 0);
            if (build.activeTool is BuildTool_Path path && path.buildPreviews != null)
                foreach (var bp in path.buildPreviews) if (bp.item == item && bp.coverObjId == 0) placing++;
            return true;
        }

        static void Build()
        {
            var layer = UIRoot.instance.uiGame.generatorWindow.transform.parent;
            label = Ui.NewText(Ui.ValueTpl, layer, Vector2.zero, new Vector2(320f, 22f), TextAnchor.UpperLeft, "");
            label.name = "bug-build-counter";
            label.transform.SetAsLastSibling();
            label.color = Ui.Ink;
            label.fontSize = 14;
            label.horizontalOverflow = HorizontalWrapMode.Overflow;
            label.gameObject.AddComponent<Outline>().effectColor = new Color(0f, 0f, 0f, 0.85f);
            lastItem = -1;
        }
    }
}

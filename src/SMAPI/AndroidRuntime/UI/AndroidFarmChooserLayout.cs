using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI.Framework;
using StardewValley;
using StardewValley.GameData;
using StardewValley.Menus;

namespace StardewModdingAPI.AndroidRuntime.UI;

[HarmonyPatch]
internal static class AndroidFarmChooserLayout
{
    public static void ApplyPatches(Harmony h)
    {
        {
            var ctor = AccessTools.Constructor(typeof(MobileFarmChooser),
                [typeof(int), typeof(int), typeof(int), typeof(int),
            typeof(CharacterCustomization.Source), typeof(bool), typeof(bool)]);
            h.Patch(ctor,
                prefix: AccessTools.Method(typeof(AndroidFarmChooserLayout), nameof(Prefix_Ctor)),
                postfix: AccessTools.Method(typeof(AndroidFarmChooserLayout), nameof(Postfix_Ctor)));
        }

        {
            var method = AccessTools.Method(typeof(MobileFarmChooser), "optionButtonClick");
            h.Patch(method,
                prefix: AccessTools.Method(
                    typeof(AndroidFarmChooserLayout),
                    nameof(Prefix_optionButtonClick)));
        }


        var monitor = SCore.Instance.SMAPIMonitor;
        monitor.Log("MobileFarmChooserPatcher patched");
    }

    static Dictionary<string, ModFarmType> modFarmsLookup = new();
    const string MeadowlandsFarm_ID = "MeadowlandsFarm";
    static int selectFarmIndexCounter = 0;

    // Standalone screen (Co-op Host / multi-icon row) adaptive layout & paging state
    private static int standaloneCurrentPage = 0;
    private static int standalonePageSize = 8;
    private static int standalonePageCount = 1;
    private static ClickableTextureComponent? standalonePrevPageButton;
    private static ClickableTextureComponent? standaloneNextPageButton;
    private static ClickableComponent? savedLookupEntry;
    private static int savedLookupKey = -1;
    private static readonly ClickableComponent OffscreenSelectionPlaceholder = new(new Rectangle(-10000, -10000, 76, 76), "Offscreen");

    static void Prefix_Ctor(MobileFarmChooser __instance)
    {
        // force reset to Standard Farm
        Game1.whichFarm = 0;
        selectFarmIndexCounter = 0;
        standaloneCurrentPage = 0;
        standalonePageCount = 1;
        standalonePrevPageButton = null;
        standaloneNextPageButton = null;

        // setup first time
        if (modFarmsLookup.Count == 0)
        {
            var additionalFarms = DataLoader.AdditionalFarms(Game1.content);
            foreach (var farm in additionalFarms)
            {
                modFarmsLookup.TryAdd(farm.Id, farm);
            }
        }
    }

    static void Postfix_Ctor(MobileFarmChooser __instance,
        ref int ___startX,
        int ___buttonY,
        int ___farmButtonWidth,
        int ___farmButtonSpacing,
        bool ___isStandaloneScreen,
        Dictionary<int, ClickableComponent> ___farmTypeButtonLookup)
    {
        var menu = __instance;
        // check if is already added
        if (menu.farmTypeButtons.Count != 8)
            return;

        int startX = ___startX;
        int buttonY = ___buttonY;
        int buttonOffset = ___farmButtonWidth + ___farmButtonSpacing;

        int modFarmIndex = 7;
        foreach (var farm in modFarmsLookup.Values)
        {
            if (farm.Id == MeadowlandsFarm_ID)
                continue;

            modFarmIndex++;

            var texture = Game1.content.Load<Texture2D>(farm.IconTexture);
            var farmDetail = GetFarmTypeTooltip(farm.TooltipStringPath);

            int currentButtonIndex = menu.farmTypeButtons.Count;
            var farmButton = new ClickableTextureComponent(
                "ModFarm_" + farm.Id,
                new Rectangle(startX + currentButtonIndex * buttonOffset, buttonY, 76, 76),
                null,
                farmDetail,
                texture,
                new Rectangle(0, 0, 22, 20),
                4f);

            menu.farmTypeButtons.Add(farmButton);
            ___farmTypeButtonLookup.TryAdd(modFarmIndex, farmButton);
        }

        if (___isStandaloneScreen && menu.farmTypeButtons.Count > 0)
        {
            LayoutStandaloneFarmButtons(menu, ref ___startX, ___buttonY, ___farmButtonWidth, ___farmButtonSpacing);
        }
    }

    private static void LayoutStandaloneFarmButtons(
        MobileFarmChooser menu,
        ref int startX,
        int buttonY,
        int farmButtonWidth,
        int farmButtonSpacing)
    {
        var buttons = menu.farmTypeButtons;
        int total = buttons.Count;
        if (total == 0)
            return;

        // Visual width of each 22x20 @ 4f icon (88px) plus selection frame overhang
        int slotWidth = Math.Max(farmButtonWidth, 92);
        const int outerMargin = 56;
        const int minGap = 14;
        int usableWidth = Math.Max(slotWidth, menu.width - outerMargin * 2);

        int maxSinglePage = Math.Max(1, (usableWidth + minGap) / (slotWidth + minGap));
        if (total <= maxSinglePage)
        {
            standalonePageCount = 1;
            standalonePageSize = total;
            standaloneCurrentPage = 0;
            standalonePrevPageButton = null;
            standaloneNextPageButton = null;

            int gap = total > 1
                ? Math.Clamp(Math.Min(farmButtonSpacing, (usableWidth - total * slotWidth) / (total - 1)), minGap, Math.Max(minGap, farmButtonSpacing))
                : 0;
            int rowWidth = total * slotWidth + (total - 1) * gap;
            int rowStartX = menu.xPositionOnScreen + (menu.width - rowWidth) / 2;
            startX = rowStartX;

            for (int i = 0; i < total; i++)
            {
                buttons[i].visible = true;
                buttons[i].bounds = new Rectangle(rowStartX + i * (slotWidth + gap), buttonY, 76, 76);
            }
            return;
        }

        // More farm types than fit comfortably in one row -> enable left/right arrow paging
        const int arrowWidth = 64;
        const int arrowMargin = 20;
        int pagedUsableWidth = Math.Max(slotWidth, menu.width - (outerMargin + arrowWidth + arrowMargin) * 2);
        standalonePageSize = Math.Max(1, (pagedUsableWidth + minGap) / (slotWidth + minGap));
        standalonePageCount = (total + standalonePageSize - 1) / standalonePageSize;
        standaloneCurrentPage = Math.Clamp(standaloneCurrentPage, 0, standalonePageCount - 1);

        int arrowY = buttonY + 8;
        standalonePrevPageButton = new ClickableTextureComponent(
            "FarmPagePrev",
            new Rectangle(menu.xPositionOnScreen + outerMargin - 8, arrowY, 48, 44),
            null,
            "",
            Game1.mouseCursors,
            new Rectangle(352, 495, 12, 11),
            4f);
        standaloneNextPageButton = new ClickableTextureComponent(
            "FarmPageNext",
            new Rectangle(menu.xPositionOnScreen + menu.width - outerMargin - 40, arrowY, 48, 44),
            null,
            "",
            Game1.mouseCursors,
            new Rectangle(365, 495, 12, 11),
            4f);

        ApplyStandalonePageLayout(menu, ref startX, buttonY, slotWidth, farmButtonSpacing, pagedUsableWidth, minGap);
    }

    private static void ApplyStandalonePageLayout(
        MobileFarmChooser menu,
        ref int startX,
        int buttonY,
        int slotWidth,
        int farmButtonSpacing,
        int pagedUsableWidth,
        int minGap)
    {
        var buttons = menu.farmTypeButtons;
        int total = buttons.Count;
        int pageStart = standaloneCurrentPage * standalonePageSize;
        int pageEnd = Math.Min(total, pageStart + standalonePageSize);
        int visibleCount = Math.Max(0, pageEnd - pageStart);

        int gap = visibleCount > 1
            ? Math.Clamp(Math.Min(farmButtonSpacing, (pagedUsableWidth - visibleCount * slotWidth) / (visibleCount - 1)), minGap, Math.Max(minGap, farmButtonSpacing))
            : 0;
        int rowWidth = visibleCount > 0 ? visibleCount * slotWidth + (visibleCount - 1) * gap : 0;
        int rowStartX = menu.xPositionOnScreen + (menu.width - rowWidth) / 2;
        startX = rowStartX;

        for (int i = 0; i < total; i++)
        {
            if (i >= pageStart && i < pageEnd)
            {
                int localIdx = i - pageStart;
                buttons[i].visible = true;
                buttons[i].bounds = new Rectangle(rowStartX + localIdx * (slotWidth + gap), buttonY, 76, 76);
            }
            else
            {
                buttons[i].visible = false;
                buttons[i].bounds = new Rectangle(-10000, -10000, 76, 76);
            }
        }
    }

    static string GetFarmTypeTooltip(string translationKey)
    {
        string text = Game1.content.LoadString(translationKey);
        string[] parts = text.Split('_', 2);
        if (parts.Length == 1 || parts[1].Length == 0)
        {
            text = parts[0] + "_ ";
        }
        return text;
    }

    static string NormalizeFarmHoverText(string? hoverText, string? fallbackName)
    {
        if (string.IsNullOrEmpty(hoverText))
            return (fallbackName ?? "Farm") + "_ ";

        int underscore = hoverText.IndexOf('_');
        if (underscore >= 0)
            return underscore == hoverText.Length - 1 ? hoverText + " " : hoverText;

        int sep = hoverText.IndexOfAny(['＿', '\n', '：', ':']);
        if (sep > 0 && sep + 1 < hoverText.Length)
            return hoverText[..sep] + "_" + hoverText[(sep + 1)..].TrimStart();

        return hoverText + "_ ";
    }

    static bool Prefix_optionButtonClick(
        MobileFarmChooser __instance,
        CharacterCustomization.Source ___source,
        ref string ___nameString,
        ref string ___descString,
        ref Vector2 ___nameSize,
        ref Vector2 ___descSize,
        Dictionary<int, ClickableComponent> ___farmTypeButtonLookup,
        bool ___isStandaloneScreen,

        string name
    )
    {
        var menu = __instance;
        var farmTypeButtons = menu.farmTypeButtons;
        // check if you select any farm button
        var farmTypeButton = farmTypeButtons.SingleOrDefault(f => f.name == name);
        if (farmTypeButton == null)
            return true;

        // Guard vanilla & mod farm buttons whose hoverText (e.g. translated Strings/UI:Character_FarmStandard)
        // omits ASCII '_' so vanilla MobileFarmChooser.optionButtonClick's Split('_')[1] never throws IndexOutOfRangeException.
        farmTypeButton.hoverText = NormalizeFarmHoverText(farmTypeButton.hoverText, farmTypeButton.name);

        // not initialize
        if (modFarmsLookup.Count == 0)
            return true;

        int clickedIndex = farmTypeButtons.IndexOf(farmTypeButton);
        if (clickedIndex >= 0)
            selectFarmIndexCounter = clickedIndex;

        // ready
        // refresh first!!
        Game1.whichModFarm = null;
        // skip if not select any ModFarm type
        if (farmTypeButton.name.StartsWith("ModFarm_") == false)
            return true;

        var modFarmID = name.Replace("ModFarm_", "");
        if (modFarmsLookup.TryGetValue(modFarmID, out var pickModFarm) == false)
            return true;

        // assign current farm type mod

        var source = ___source;
        if (source == CharacterCustomization.Source.NewGame
            || source == CharacterCustomization.Source.HostNewFarm)
        {
            Game1.whichFarm = 7;
            Game1.whichModFarm = pickModFarm;
            Game1.spawnMonstersAtNight = pickModFarm.SpawnMonstersByDefault;
            Game1.playSound("coin");

            ___nameString = farmTypeButton.hoverText.Split('_')[0];
            ___descString = farmTypeButton.hoverText.Split('_')[1];
            ___nameSize = Game1.dialogueFont.MeasureString(___nameString);
            ___descSize = Game1.dialogueFont.MeasureString(___descString);

            SCore.Instance?.SMAPIMonitor?.Log($"Selected mod farm {pickModFarm.Id}.", LogLevel.Trace);

            return false;
        }

        return true;
    }

    // helper method
    static void optionButtonClick(this MobileFarmChooser menu, string name)
    {
        var method = AccessTools.Method(typeof(MobileFarmChooser), "optionButtonClick");
        method.Invoke(menu, [name]);
    }


    [HarmonyPrefix]
    [HarmonyPatch(typeof(MobileFarmChooser), nameof(MobileFarmChooser.receiveLeftClick))]
    static bool Prefix_receiveLeftClick(
        // my params
        MobileFarmChooser __instance,
        bool ___isStandaloneScreen,
        ref int ___startX,
        int ___buttonY,
        int ___farmButtonWidth,
        int ___farmButtonSpacing,
       ClickableTextureComponent ___leftSelectButton,
    ClickableTextureComponent ___rightSelectButton,
    TextBox ___farmnameBox,
    ClickableTextureComponent ___backButton,
    ClickableTextureComponent ___okButton,


        // original params
        int x, int y, bool playSound = true
    )
    {
        var menu = __instance;
        var farmTypeButtons = menu.farmTypeButtons;
        var leftSelectButton = ___leftSelectButton;
        var rightSelectButton = ___rightSelectButton;
        bool isStandaloneScreen = ___isStandaloneScreen;
        var farmnameBox = ___farmnameBox;


        if (isStandaloneScreen)
        {
            if (standalonePageCount > 1)
            {
                if (standalonePrevPageButton != null && standalonePrevPageButton.containsPoint(x, y))
                {
                    standaloneCurrentPage = (standaloneCurrentPage - 1 + standalonePageCount) % standalonePageCount;
                    int slotWidth = Math.Max(___farmButtonWidth, 92);
                    int pagedUsableWidth = Math.Max(slotWidth, menu.width - (56 + 64 + 20) * 2);
                    ApplyStandalonePageLayout(menu, ref ___startX, ___buttonY, slotWidth, ___farmButtonSpacing, pagedUsableWidth, 14);
                    Game1.playSound("shwip");
                    return false;
                }
                if (standaloneNextPageButton != null && standaloneNextPageButton.containsPoint(x, y))
                {
                    standaloneCurrentPage = (standaloneCurrentPage + 1) % standalonePageCount;
                    int slotWidth = Math.Max(___farmButtonWidth, 92);
                    int pagedUsableWidth = Math.Max(slotWidth, menu.width - (56 + 64 + 20) * 2);
                    ApplyStandalonePageLayout(menu, ref ___startX, ___buttonY, slotWidth, ___farmButtonSpacing, pagedUsableWidth, 14);
                    Game1.playSound("shwip");
                    return false;
                }
            }

            foreach (ClickableTextureComponent farmTypeButton in farmTypeButtons)
            {
                if (farmTypeButton.visible && farmTypeButton.containsPoint(x, y) && !farmTypeButton.name.Contains("Gray"))
                {
                    menu.optionButtonClick(farmTypeButton.name);
                }
            }
        }
        else
        {
            var oldSelectFarmIndex = selectFarmIndexCounter;
            if (leftSelectButton.containsPoint(x, y))
                selectFarmIndexCounter--;
            else if (rightSelectButton.containsPoint(x, y))
                selectFarmIndexCounter++;

            if (oldSelectFarmIndex != selectFarmIndexCounter)
            {
                if (selectFarmIndexCounter >= farmTypeButtons.Count)
                    selectFarmIndexCounter = 0;
                else if (selectFarmIndexCounter < 0)
                    selectFarmIndexCounter = farmTypeButtons.Count - 1;

                var currentSelectFarmType = farmTypeButtons[selectFarmIndexCounter];
                Game1.whichFarm = Math.Clamp(selectFarmIndexCounter, 0, 7);
                menu.optionButtonClick(currentSelectFarmType.name);
            }
        }

        if (isStandaloneScreen)
        {
            farmnameBox?.Update();
            if (___okButton.containsPoint(x, y) && menu.canLeaveMenu())
            {
                Game1.playSound("smallSelect");
            }
            if (___backButton.containsPoint(x, y))
            {
                Game1.playSound("smallSelect");
            }
        }

        return false;
    }

    // Fix FarmType button & selection highlight rendering on both Single Player and Co-op Host standalone screen
    [HarmonyPrefix]
    [HarmonyPatch(typeof(MobileFarmChooser), nameof(MobileFarmChooser.draw))]
    static void Prefix_draw(
        MobileFarmChooser __instance,
        Dictionary<int, ClickableComponent> ___farmTypeButtonLookup,
        bool ___isStandaloneScreen,
        CharacterCustomization.Source ___source,

        // original params
        SpriteBatch b
    )
    {
        savedLookupKey = -1;
        savedLookupEntry = null;

        if (___isStandaloneScreen)
        {
            if (selectFarmIndexCounter >= 0 && selectFarmIndexCounter < __instance.farmTypeButtons.Count)
            {
                var selectedBtn = __instance.farmTypeButtons[selectFarmIndexCounter];
                int key = Game1.whichFarm;
                if (___farmTypeButtonLookup.TryGetValue(key, out var orig))
                {
                    savedLookupKey = key;
                    savedLookupEntry = orig;
                    ___farmTypeButtonLookup[key] = selectedBtn.visible ? selectedBtn : OffscreenSelectionPlaceholder;
                }
            }
            return;
        }

        // Single Player carousel mode
        if (___source.HasFlag(CharacterCustomization.Source.HostNewFarm) is false)
        {
            if (Game1.whichModFarm?.Id != MeadowlandsFarm_ID)
            {
                Game1.whichFarm = selectFarmIndexCounter;
                ___farmTypeButtonLookup[7] = __instance.farmTypeButtons[selectFarmIndexCounter];
            }
        }
    }

    // Restore lookup table & draw standalone page arrows when needed
    [HarmonyPostfix]
    [HarmonyPatch(typeof(MobileFarmChooser), nameof(MobileFarmChooser.draw))]
    static void Postfix_draw(
        MobileFarmChooser __instance,
        Dictionary<int, ClickableComponent> ___farmTypeButtonLookup,
        bool ___isStandaloneScreen,
        CharacterCustomization.Source ___source,

        SpriteBatch b)
    {
        if (savedLookupKey >= 0 && savedLookupEntry != null)
        {
            ___farmTypeButtonLookup[savedLookupKey] = savedLookupEntry;
            savedLookupKey = -1;
            savedLookupEntry = null;
        }

        if (___isStandaloneScreen && standalonePageCount > 1)
        {
            standalonePrevPageButton?.draw(b);
            standaloneNextPageButton?.draw(b);
        }

        // restore to back correct type on Single Player carousel mode
        if (!___isStandaloneScreen && ___source.HasFlag(CharacterCustomization.Source.HostNewFarm) is false)
        {
            Game1.whichFarm = Math.Clamp(selectFarmIndexCounter, 0, 7);
            ___farmTypeButtonLookup[7] = __instance.farmTypeButtons[7];
        }
    }
}


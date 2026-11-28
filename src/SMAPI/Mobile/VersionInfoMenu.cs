using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI.Framework;
using StardewValley.Menus;
using StardewValley;
using Microsoft.Xna.Framework;
using StardewValley.Mods;
using StardewModdingAPI.Framework.Events;
using System.Diagnostics;

namespace StardewModdingAPI.Mobile;

internal static class VersionInfoMenu
{
    internal static void Init()
    {
        SCore.OnRenderedStepEvent += SCore_OnRenderedStepEvent;
    }

    static void SCore_OnRenderedStepEvent(RenderSteps step, SpriteBatch spriteBatch, RenderTarget2D? renderTarget)
    {
        if (step == RenderSteps.Menu)
        {
            RenderVerionInfo(spriteBatch);
        }

        else if (step == RenderSteps.Overlays)
        {
            var titleMenu = Game1.activeClickableMenu as TitleMenu;

            // WIP: fix bug stuck on white screen.
            if (titleMenu != null && TitleMenu.subMenu == null)
            {
                if (titleMenu.birds.Count > 0)
                    titleMenu.skipToTitleButtons();
            }
        }
    }


    static SpriteFont? font;
    static List<string>? texts;
    static float textLineHeight;
    static bool? hasKnownBottomLeftButtonMod;
    static Color shadowColor = Color.Black;

    // Fallback mod IDs known to draw a button at the bottom-left of TitleMenu
    // (in case a mod renders via Display.Rendered without adding a ClickableComponent to TitleMenu).
    static readonly string[] KnownBottomLeftTitleButtonMods =
    [
        "spacechase0.GenericModConfigMenu",
        "Cat.ModUpdateMenu",
        "aedenthorn.ModUpdateMenu",
        "SinZ.ModUpdateMenu",
        "mushymato.TitleMenuButtons"
    ];

    private static bool HasKnownBottomLeftButtonMod()
    {
        if (hasKnownBottomLeftButtonMod.HasValue)
            return hasKnownBottomLeftButtonMod.Value;

        if (!Context.IsGameLaunched)
            return false;

        try
        {
            IMobileFixRegistry? fixMgr = AndroidModFixManager.Instance;
            if (fixMgr != null)
            {
                foreach (string id in KnownBottomLeftTitleButtonMods)
                {
                    if (fixMgr.GetMod(id) != null)
                    {
                        hasKnownBottomLeftButtonMod = true;
                        return true;
                    }
                }
            }
            hasKnownBottomLeftButtonMod = false;
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static float ComputeBottomLeftClearance(TitleMenu titleMenu, int viewportHeight)
    {
        float bottomMargin = 20f;

        // 1. Generic detection: inspect any mod-injected ClickableComponent sitting in the bottom-left corner
        //    (e.g. GMCM adds myID=509800 at Y = viewport.Height - 100; ModUpdateMenu / other mods similarly).
        try
        {
            var components = titleMenu.allClickableComponents;
            if (components != null)
            {
                int leftZoneMaxX = 260;
                int bottomZoneMinY = Math.Max(0, viewportHeight - 260);
                for (int i = 0; i < components.Count; i++)
                {
                    ClickableComponent? cc = components[i];
                    if (cc == null || !cc.visible)
                        continue;

                    Rectangle b = cc.bounds;
                    if (b.Width <= 0 || b.Height <= 0)
                        continue;

                    // Ignore vanilla center TitleMenu buttons (New/Load/Co-op) and right-side buttons
                    if (titleMenu.buttons != null && titleMenu.buttons.Contains(cc))
                        continue;
                    if (ReferenceEquals(cc, titleMenu.aboutButton)
                        || ReferenceEquals(cc, titleMenu.languageButton)
                        || ReferenceEquals(cc, titleMenu.muteMusicButton)
                        || ReferenceEquals(cc, titleMenu.windowedButton))
                        continue;

                    if (b.X < leftZoneMaxX && b.Bottom > bottomZoneMinY && b.Y < viewportHeight)
                    {
                        float required = (viewportHeight - b.Y) + 18f;
                        if (required > bottomMargin)
                            bottomMargin = required;
                    }
                }
            }
        }
        catch { }

        // 2. Fallback for known bottom-left TitleMenu button mods before/without ClickableComponent registration
        if (bottomMargin < 118f && HasKnownBottomLeftButtonMod())
            bottomMargin = 118f;

        return Math.Min(bottomMargin, Math.Max(20f, viewportHeight * 0.45f));
    }

    private static void RenderVerionInfo(SpriteBatch spriteBatch)
    {
        //check if it's on customize character or other sub menu, so we don't should render
        var titleMenu = Game1.activeClickableMenu as TitleMenu;
        if (titleMenu == null || TitleMenu.subMenu != null)
            return;

        if (titleMenu.isTransitioningButtons)
            return;

        if (titleMenu.logoFadeTimer > 0)
            return;

        if (font == null && Game1.smallFont != null)
            font = Game1.smallFont;

        if (font == null)
            return;

        if (texts == null)
        {
            texts = new();
            textLineHeight = font.MeasureString("AAA").Y;

            texts.Add($"SMAPI: v{Constants.ApiVersionForAndroid}");
            texts.Add($"Build: {SMAPIAndroidBuild.BuildCode}");
            texts.Add($"Game: v{Constants.GameVersion}");
            texts.Add("QQ: 257141477");
            texts.Add("Github: qbhx224");
        }

        var viewport = Game1.viewport;
        float bottomMargin = ComputeBottomLeftClearance(titleMenu, viewport.Height);
        float posX = Math.Max(36f, Game1.xEdge > 0 ? Math.Min(50f, Game1.xEdge) : 36f);

        for (int i = 0; i < texts.Count; i++)
        {
            string text = texts[texts.Count - i - 1];
            var pos = new Vector2(
                posX,
                viewport.Height - (bottomMargin + textLineHeight + (textLineHeight * i))
            );

            //shadow
            spriteBatch.DrawString(font, text, pos + new Vector2(-2, 2), shadowColor);
            spriteBatch.DrawString(font, text, pos + new Vector2(2, 2), shadowColor);
            spriteBatch.DrawString(font, text, pos + new Vector2(-2, -2), shadowColor);
            spriteBatch.DrawString(font, text, pos + new Vector2(2, -2), shadowColor);
            //text
            spriteBatch.DrawString(font, text, pos, Color.White);
        }
    }
}

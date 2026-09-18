#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI.AndroidRuntime.Plugins;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Mods;

namespace StardewModdingAPI.AndroidRuntime.UI;

/// <summary>Renders SMAPI version metadata on the Android title screen while avoiding bottom-left mod buttons.</summary>
internal static class AndroidTitleScreenOverlay
{
    private static readonly string[] KnownBottomLeftButtonMods =
    [
        "spacechase0.GenericModConfigMenu",
        "Cat.ModUpdateMenu",
        "aedenthorn.ModUpdateMenu",
        "SinZ.ModUpdateMenu",
        "mushymato.TitleMenuButtons"
    ];

    private static SpriteFont? cachedFont;
    private static List<string>? cachedLines;
    private static float cachedLineHeight;
    private static bool? hasBottomLeftButtonMod;

    internal static void Initialize()
        => SCore.OnRenderedStepEvent += HandleRenderedStep;

    private static void HandleRenderedStep(RenderSteps step, SpriteBatch spriteBatch, RenderTarget2D? renderTarget)
    {
        if (step == RenderSteps.Menu)
        {
            DrawVersionLines(spriteBatch);
        }
        else if (step == RenderSteps.Overlays
            && Game1.activeClickableMenu is TitleMenu titleMenu
            && TitleMenu.subMenu is null
            && titleMenu.birds.Count > 0)
        {
            titleMenu.skipToTitleButtons();
        }
    }

    private static bool HasKnownBottomLeftButtonMod()
    {
        if (hasBottomLeftButtonMod.HasValue)
            return hasBottomLeftButtonMod.Value;

        if (!Context.IsGameLaunched)
            return false;

        try
        {
            IMobileFixRegistry? registry = ModFixPluginHost.Instance;
            if (registry is not null)
            {
                foreach (string id in KnownBottomLeftButtonMods)
                {
                    if (registry.GetMod(id) is not null)
                    {
                        hasBottomLeftButtonMod = true;
                        return true;
                    }
                }
            }

            hasBottomLeftButtonMod = false;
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

        try
        {
            if (titleMenu.allClickableComponents is { } components)
            {
                int leftZoneMaxX = 260;
                int bottomZoneMinY = Math.Max(0, viewportHeight - 260);
                for (int i = 0; i < components.Count; i++)
                {
                    ClickableComponent? cc = components[i];
                    if (cc is null || !cc.visible)
                        continue;

                    Rectangle bounds = cc.bounds;
                    if (bounds.Width <= 0 || bounds.Height <= 0)
                        continue;

                    if (cc is ClickableTextureComponent ctc && titleMenu.buttons is not null && titleMenu.buttons.Contains(ctc))
                        continue;
                    if (ReferenceEquals(cc, titleMenu.aboutButton)
                        || ReferenceEquals(cc, titleMenu.languageButton)
                        || ReferenceEquals(cc, titleMenu.muteMusicButton)
                        || ReferenceEquals(cc, titleMenu.windowedButton))
                        continue;

                    if (bounds.X < leftZoneMaxX && bounds.Bottom > bottomZoneMinY && bounds.Y < viewportHeight)
                    {
                        float required = (viewportHeight - bounds.Y) + 18f;
                        if (required > bottomMargin)
                            bottomMargin = required;
                    }
                }
            }
        }
        catch
        {
            // ignore transient title menu state
        }

        if (bottomMargin < 118f && HasKnownBottomLeftButtonMod())
            bottomMargin = 118f;

        return Math.Min(bottomMargin, Math.Max(20f, viewportHeight * 0.45f));
    }

    private static void DrawVersionLines(SpriteBatch spriteBatch)
    {
        if (Game1.activeClickableMenu is not TitleMenu titleMenu
            || TitleMenu.subMenu is not null
            || titleMenu.isTransitioningButtons
            || titleMenu.logoFadeTimer > 0)
            return;

        cachedFont ??= Game1.smallFont;
        if (cachedFont is not { } font)
            return;

        if (cachedLines is null)
        {
            cachedLineHeight = font.MeasureString("AAA").Y;
            cachedLines =
            [
                $"SMAPI: v{Constants.ApiVersionForAndroid}",
                $"Build: {SMAPIAndroidBuild.BuildCode}",
                $"Game: v{Constants.GameVersion}",
                "QQ: 257141477",
                "Github: qbhx224"
            ];
        }

        int viewportHeight = Game1.viewport.Height;
        float bottomMargin = ComputeBottomLeftClearance(titleMenu, viewportHeight);
        float posX = Math.Max(36f, Game1.xEdge > 0 ? Math.Min(50f, Game1.xEdge) : 36f);

        for (int i = 0; i < cachedLines.Count; i++)
        {
            string text = cachedLines[cachedLines.Count - i - 1];
            Vector2 pos = new(posX, viewportHeight - (bottomMargin + cachedLineHeight * (i + 1)));

            spriteBatch.DrawString(font, text, pos + new Vector2(-2, 2), Color.Black);
            spriteBatch.DrawString(font, text, pos + new Vector2(2, 2), Color.Black);
            spriteBatch.DrawString(font, text, pos + new Vector2(-2, -2), Color.Black);
            spriteBatch.DrawString(font, text, pos + new Vector2(2, -2), Color.Black);
            spriteBatch.DrawString(font, text, pos, Color.White);
        }
    }
}
#endif

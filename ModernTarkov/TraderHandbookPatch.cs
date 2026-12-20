using System;
using System.Collections.Generic;
using BepInEx.Logging;
using Comfort.Common;
using EFT.InventoryLogic;
using EFT.UI;
using HarmonyLib;

namespace ModernTarkov
{
    internal static class TraderHandbookPatch
    {
        internal static void Install(ManualLogSource log)
        {
            var harmony = new Harmony(Plugin.PluginId + ".trader-handbook");
            try
            {
                var panel = typeof(HandbookFilterPanel);
                var handbook = AccessTools.DeclaredField(panel, "handbookClass");
                var preInit = AccessTools.DeclaredMethod(panel, nameof(HandbookFilterPanel.PreInit),
                    new[] { typeof(TraderAssortmentControllerClass), typeof(IEnumerable<Item>) });
                var awake = AccessTools.DeclaredMethod(panel, nameof(HandbookFilterPanel.Awake), Type.EmptyTypes);
                if (handbook?.FieldType != typeof(HandbookClass) || handbook.IsStatic ||
                    preInit?.ReturnType != typeof(void) || preInit.IsStatic ||
                    awake?.ReturnType != typeof(void) || awake.IsStatic)
                    throw new MissingMemberException("Unexpected trader handbook filter panel signature.");

                harmony.Patch(preInit, prefix: new HarmonyMethod(typeof(TraderHandbookPatch), nameof(BeforePreInit)));
            }
            catch (Exception exception)
            {
                harmony.UnpatchSelf();
                log.LogWarning($"Could not enable trader handbook initialization: {exception.Message}");
            }
        }

        private static void BeforePreInit(HandbookFilterPanel __instance, IEnumerable<Item> __1,
            ref HandbookClass ___handbookClass)
        {
            // TradingGridView calls PreInit before Show, which normally initializes an inactive panel.
            if (__1 == null || ___handbookClass != null || !Singleton<HandbookClass>.Instantiated)
                return;

            __instance.Awake();
            if (___handbookClass != null)
                Plugin.ReportMarket("trader_handbook_initialized_before_preinit");
        }
    }
}

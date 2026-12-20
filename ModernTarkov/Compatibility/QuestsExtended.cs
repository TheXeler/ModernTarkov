using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using EFT.UI;
using HarmonyLib;

namespace ModernTarkov.Compatibility
{
    internal static class QuestsExtended
    {
        internal const string Id = "com.dirtbikercjandlotw.QuestsExtended";
        private static readonly Version MinimumVersion = new Version(4, 0, 3);
        private static readonly Version MaximumVersion = null; // Inclusive when set, otherwise unbounded.
        private static FieldInfo controller;
        private static FieldInfo mainMenu;
        private static Action<InventoryScreen, AbstractQuestControllerClass> initialize;
        private static ManualLogSource log;
        private static int warned;

        internal static void Install(ManualLogSource logger)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Id, out var plugin))
                return;

            var version = plugin.Metadata.Version;
            try
            {
                if (version < MinimumVersion || (MaximumVersion != null && version > MaximumVersion))
                {
                    logger.LogInfo($"Skipping Quests Extended hideout fix for version {version}.");
                    return;
                }

                var assembly = plugin.Instance.GetType().Assembly;
                const string ns = "QuestsExtended.Quests.";
                var type = assembly.GetType(ns + "HideoutQuestController", true);
                controller = AccessTools.DeclaredField(assembly.GetType(ns + "AbstractCustomQuestController", true), "_questController");
                if (controller == null || !controller.IsStatic || controller.FieldType != assembly.GetType(ns + "QuestExtendedController"))
                {
                    logger.LogWarning($"Skipping Quests Extended {version} hideout fix due to an unexpected controller signature.");
                    return;
                }

                log = logger;
                var harmony = new Harmony(Plugin.PluginId + ".compatibility.questsextended");
                foreach (var name in new[] { "CollectScavOrCultist", "CollectCyclicItemFromHideout", "CollectItemFromHideout" })
                    InstallCollectionGuard(harmony, type, name, version);
                InstallHideoutEntry(assembly, version);
            }
            catch (Exception exception)
            {
                logger.LogWarning($"Could not install Quests Extended {version} hideout fix: {exception}");
            }
        }

        private static void InstallCollectionGuard(Harmony harmony, Type type, string name, Version version)
        {
            try
            {
                var target = AccessTools.DeclaredMethod(type, name, new[] { typeof(EFT.EAreaType) });
                if (target == null || !target.IsStatic || target.ReturnType != typeof(void))
                {
                    log.LogWarning($"Skipping Quests Extended {version} {name} due to a signature mismatch.");
                    return;
                }

                harmony.Patch(target, prefix: new HarmonyMethod(typeof(QuestsExtended), nameof(Prefix)));
                log.LogInfo($"Quests Extended {version} {name} guard enabled.");
            }
            catch (Exception exception)
            {
                log.LogWarning($"Could not patch Quests Extended {version} {name}: {exception}");
            }
        }

        private static void InstallHideoutEntry(Assembly assembly, Version version)
        {
            const string patches = "QuestsExtended.Patches.";
            var click = AccessTools.DeclaredMethod(typeof(MenuScreen), "method_14", Type.EmptyTypes);
            var guard = AccessTools.DeclaredMethod(assembly.GetType(patches + "CheckForQECBeforeHideout", true),
                "Prefix", new[] { typeof(MenuScreen) });
            var setup = AccessTools.DeclaredMethod(assembly.GetType(patches + "CreateQEInMainMenuOnInventoryScreenClick", true),
                "Postfix", new[] { typeof(InventoryScreen), typeof(AbstractQuestControllerClass) });
            mainMenu = AccessTools.DeclaredField(assembly.GetType("QuestsExtended.Quests.OptionalConditionController", true),
                "mainMenuControllerClass");
            if (click == null || click.IsStatic || click.ReturnType != typeof(void) ||
                guard == null || !guard.IsStatic || guard.ReturnType != typeof(bool) ||
                setup == null || !setup.IsStatic || setup.ReturnType != typeof(void) ||
                mainMenu == null || !mainMenu.IsStatic || mainMenu.FieldType != typeof(MainMenuControllerClass) ||
                !typeof(UnityEngine.Component).IsAssignableFrom(controller.FieldType))
            {
                log.LogWarning($"Skipping Quests Extended {version} hideout entry fix due to a signature mismatch.");
                return;
            }

            // Only run on the button where QE actually installed its entry check.
            var check = Harmony.GetPatchInfo(click)?.Prefixes.FirstOrDefault(p => p.PatchMethod == guard);
            if (check == null)
            {
                log.LogInfo($"Skipping Quests Extended {version} hideout entry fix because the check is inactive.");
                return;
            }

            initialize = (Action<InventoryScreen, AbstractQuestControllerClass>)setup.CreateDelegate(
                typeof(Action<InventoryScreen, AbstractQuestControllerClass>));
            new Harmony(Plugin.PluginId + ".compatibility.questsextended.entry").Patch(click,
                prefix: new HarmonyMethod(typeof(QuestsExtended), nameof(BeforeHideout)) { before = new[] { check.owner } });
            log.LogInfo($"Quests Extended {version} hideout entry initialization enabled.");
        }

        private static void BeforeHideout()
        {
            try
            {
                var menu = MenuUI.Instance;
                if (menu == null || menu.GetComponent(controller.FieldType) != null)
                    return;

                // Use the current menu's quest data, never a controller cached before a raid.
                var quests = (mainMenu.GetValue(null) as MainMenuControllerClass)?.QuestController;
                var ui = CommonUI.Instance;
                if (quests != null && ui != null && ui.InventoryScreen != null)
                    initialize(ui.InventoryScreen, quests);
            }
            catch (Exception exception)
            {
                log.LogWarning($"Quests Extended hideout initialization failed: {exception}");
            }
        }

        private static bool Prefix()
        {
            // Rewards may be collected before the trader screen initializes Quests Extended.
            if (controller.GetValue(null) != null)
                return true;

            if (Interlocked.Exchange(ref warned, 1) == 0)
                log.LogWarning("Skipped Quests Extended hideout quest progress because its controller was not initialized.");
            return false;
        }
    }
}

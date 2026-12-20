using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using EFT.InventoryLogic;
using HarmonyLib;

namespace ModernTarkov.Compatibility
{
    internal static class UIFixes
    {
        internal const string Id = "Tyfon.UIFixes";
        private static readonly Version MinimumVersion = new Version(5, 3, 8);
        private static readonly Version MaximumVersion = null;
        private static Func<Item, bool> taggingEnabled;

        private static bool Supports(Version version, Version minimum, Version maximum) =>
            version >= minimum && (maximum == null || version <= maximum);

        internal static void Install(ManualLogSource logger)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Id, out var plugin))
                return;

            var version = plugin.Metadata.Version;
            if (!Supports(version, MinimumVersion, MaximumVersion))
            {
                logger.LogInfo($"Skipping {Id} {version} tag compatibility fix outside the supported version range.");
                return;
            }

            try
            {
                var assembly = plugin.Instance.GetType().Assembly;
                var patches = assembly.GetType("UIFixes.TagPatches", true);
                var enabled = patches.GetMethod("IsTaggingEnabled", BindingFlags.Static | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (enabled == null || !enabled.IsGenericMethodDefinition || enabled.GetGenericArguments().Length != 1 ||
                    enabled.ReturnType != typeof(bool) || enabled.GetParameters().Length != 1 ||
                    enabled.GetParameters()[0].ParameterType != enabled.GetGenericArguments()[0])
                    throw new MissingMethodException(patches.FullName, "bool IsTaggingEnabled<T>(T)");

                var parser = assembly.GetType("UIFixes.TagPatches+AddTagParsedItemPatch", true);
                var reader = AccessTools.DeclaredMethod(parser, "Postfix", new[] { typeof(Item), typeof(GClass846) });
                if (reader == null || !reader.IsStatic || reader.ReturnType != typeof(void))
                    throw new MissingMethodException(parser.FullName, "static void Postfix(Item, GClass846)");

                var target = AccessTools.DeclaredMethod(typeof(GClass1911), "GetItemProperties", new[] { typeof(Item) });
                if (target == null || !target.IsStatic || target.ReturnType != typeof(Dictionary<string, object>))
                    throw new MissingMethodException(typeof(GClass1911).FullName, "GetItemProperties(Item)");

                taggingEnabled = (Func<Item, bool>)enabled.MakeGenericMethod(typeof(Item)).CreateDelegate(typeof(Func<Item, bool>));
                new Harmony(Plugin.PluginId + ".compatibility.uifixes").Patch(target,
                    postfix: new HarmonyMethod(typeof(UIFixes), nameof(SaveTag)));
                logger.LogInfo($"{Id} {version} backpack and vest tag compatibility fix enabled.");
            }
            catch (Exception exception)
            {
                logger.LogWarning($"Could not install {Id} {version} tag compatibility fix: {exception}");
            }
        }

        private static void SaveTag(Item __0, Dictionary<string, object> __result)
        {
            // UIFixes adds a component without a corresponding item member. EFT skips it in GetDiff.
            if (!(__0 is BackpackItemClass || __0 is VestItemClass) || __result == null ||
                __result.ContainsKey("Tag") || !taggingEnabled(__0))
                return;

            foreach (var component in __0.Components)
            {
                if (!(component is TagComponent tag))
                    continue;
                if (!tag.IsEmpty)
                    __result["Tag"] = new Dictionary<string, object> { ["Name"] = tag.Name, ["Color"] = tag.Color };
                return;
            }
        }
    }
}

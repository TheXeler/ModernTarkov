using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using BepInEx.Logging;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Ragfair;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace ModernTarkov
{
    internal static class MarketUi
    {
        private sealed class Window
        {
            internal GridView View;
            internal RectTransform Viewport;
            internal ScrollRect Scroll;
            internal bool Async, Listing;
            internal Rect Previous;
        }

        // A listing can overlay an already open stash. Never transfer view ownership between them.
        private static readonly List<Window> Windows = new List<Window>();
        private static FieldInfo asyncAllowed;
        private static ManualLogSource log;
        private static bool listingEnabled, stashEnabled;

        internal static void Install(ManualLogSource logger, bool listing, bool stash)
        {
            var harmony = new Harmony(Plugin.PluginId + ".listing-grid");
            try
            {
                log = logger;
                listingEnabled = listing;
                stashEnabled = stash;
                var type = typeof(GridView);
                asyncAllowed = AccessTools.DeclaredField(type, "_isAsyncAllowed");
                var show = AccessTools.DeclaredMethod(type, "Show", new[] { typeof(StashGridClass),
                    typeof(ItemContextAbstractClass), typeof(TraderControllerClass), typeof(ItemUiContext),
                    typeof(FilterPanel), typeof(bool) });
                var close = AccessTools.DeclaredMethod(type, "Close", Type.EmptyTypes);
                var update = AccessTools.DeclaredMethod(type, "MagnifyIfPossible", new[] { typeof(Rect), typeof(bool) });
                if (asyncAllowed?.FieldType != typeof(bool) || asyncAllowed.IsStatic ||
                    show?.ReturnType != typeof(void) || show.IsStatic ||
                    close?.ReturnType != typeof(void) || close.IsStatic ||
                    update?.ReturnType != typeof(Task) || update.IsStatic)
                    throw new MissingMethodException("Unexpected GridView implementation.");
                harmony.Patch(close, prefix: new HarmonyMethod(typeof(MarketUi), nameof(BeforeClose)));
                harmony.Patch(show, prefix: new HarmonyMethod(typeof(MarketUi), nameof(BeforeShow)),
                    finalizer: new HarmonyMethod(typeof(MarketUi), nameof(AfterShow)));
                logger.LogInfo($"Grid virtualization: listing={listing}, stash={stash}");
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                logger.LogWarning($"Skipping grid optimization: {error.Message}");
            }
        }

        private static void BeforeShow(GridView __instance, StashGridClass __0, TraderControllerClass __2,
            ref bool __5, out Window __state)
        {
            __state = null;
            var view = __instance;
            BeforeClose(view);
            if (__0 == null || __0.GridHeight < 20 || view.GetType() != typeof(GridView) ||
                !(__2 is InventoryController owner) || owner.Inventory?.Stash == null ||
                !ReferenceEquals(__0.ParentItem, owner.Inventory.Stash)) return;

            var listing = view.GetComponentInParent<AddOfferWindow>(true) != null;
            var scope = listing ? "listing_grid_" : "stash_grid_";
            if (!(listing ? listingEnabled : stashEnabled)) return;
            if (__5 || view.IsMagnified || view.GetComponentInParent<GridViewMagnifier>(true) != null)
            {
                Plugin.ReportMarket(scope + "native");
                return;
            }

            var scroll = view.GetComponentInParent<ScrollRect>(true);
            var rect = scroll == null ? null : scroll.viewport != null ? scroll.viewport : scroll.transform as RectTransform;
            if (rect == null || !scroll.enabled || !scroll.vertical || scroll.content == null ||
                !view.transform.IsChildOf(scroll.content) || !view.transform.IsChildOf(rect) ||
                rect.rect.width <= 0 || rect.rect.height <= 0)
            {
                Plugin.ReportMarket(scope + "no_viewport");
                return;
            }

            var window = new Window { View = view, Viewport = rect, Scroll = scroll, Listing = listing,
                Async = (bool)asyncAllowed.GetValue(view) };
            // Show itself may refresh an old viewport during resize. Keep native refreshes synchronous
            // for this binding so they cannot resume after the grid has been closed and pooled.
            asyncAllowed.SetValue(view, false);
            Windows.Add(window);
            __state = window;
            __5 = true;
        }

        private static void AfterShow(Window __state, Exception __exception)
        {
            if (__state == null || !Windows.Contains(__state)) return;
            if (__exception != null || !__state.View.IsMagnified)
            {
                Stop(__state);
                return;
            }
            if (Refresh(__state, true))
                Plugin.ReportMarket(__state.Listing ? "listing_grid_visible" : "stash_grid_visible");
        }

        private static void BeforeClose(GridView __instance)
        {
            for (int i = Windows.Count - 1; i >= 0; --i)
                if (ReferenceEquals(Windows[i].View, __instance)) Stop(Windows[i]);
            // Original Close retains ownership of all remaining ItemViews and their subscriptions.
        }

        private static void Stop(Window window)
        {
            if (!Windows.Remove(window) || window.View == null) return;
            window.View.IsMagnified = false;
            asyncAllowed.SetValue(window.View, window.Async);
        }

        internal static void Update()
        {
            for (int i = Windows.Count - 1; i >= 0; --i)
            {
                if (i >= Windows.Count) continue;
                var window = Windows[i];
                var view = window.View;
                if (view == null || view.Grid == null) Stop(window);
                else if (view.gameObject.activeInHierarchy) Refresh(window, false);
            }
        }

        private static void Apply(GridView view, Rect bounds, bool force)
        {
            var task = view.MagnifyIfPossible(bounds, force);
            if (!task.IsCompleted) throw new InvalidOperationException("Unexpected asynchronous grid refresh");
            task.GetAwaiter().GetResult();
        }

        private static bool Refresh(Window window, bool force)
        {
            var view = window.View;
            var viewport = window.Viewport;
            try
            {
                if (viewport == null || window.Scroll == null || !window.Scroll.enabled ||
                    viewport.rect.width <= 0 || viewport.rect.height <= 0)
                    throw new InvalidOperationException("Grid viewport unavailable");
                var min = viewport.TransformPoint(viewport.rect.min);
                var max = viewport.TransformPoint(viewport.rect.max);
                var lo = view.transform.InverseTransformPoint(min);
                var hi = view.transform.InverseTransformPoint(max);
                var local = Rect.MinMaxRect(lo.x, lo.y, hi.x, hi.y);
                if (!force && local == window.Previous) return true;
                window.Previous = local;
                // One 63 px cell beyond the viewport covers partially visible rows during scrolling.
                var margin = view.transform.TransformVector(new Vector3(63, 63));
                Apply(view, Rect.MinMaxRect(min.x - margin.x, min.y - margin.y,
                    max.x + margin.x, max.y + margin.y), force);
                return true;
            }
            catch (Exception error)
            {
                if (window.Listing) listingEnabled = false;
                else stashEnabled = false;
                log.LogWarning($"Restoring full stash grid: {error.Message}");
                Plugin.ReportMarket(window.Listing ? "listing_grid_fallback" : "stash_grid_fallback");
                try
                {
                    var rect = (RectTransform)view.transform;
                    var a = rect.TransformPoint(rect.rect.min);
                    var b = rect.TransformPoint(rect.rect.max);
                    Apply(view, Rect.MinMaxRect(a.x, a.y, b.x, b.y), true);
                }
                finally { Stop(window); }
                return false;
            }
        }
    }
}

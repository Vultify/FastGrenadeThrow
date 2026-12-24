using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using BepInEx.Unity.IL2CPP.Configuration;
using Comfort.Common;
using HarmonyLib;
using EFT;
using EFT.InventoryLogic;
using EFT.UI.DragAndDrop;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace FastGrenadeThrow
{
    [BepInPlugin("com.vultify.fastgrenadethrow", "Fast Grenade Throw", "3.0.0")]
    [BepInDependency("com.sptushonka.core")]
    // loaded first when present, so the check in Load can see it
    [BepInDependency(UIA_GUID, BepInDependency.DependencyFlags.SoftDependency)]
    public class FastGrenadeThrowPlugin : BasePlugin
    {
        internal static new ManualLogSource Log;
        public static ConfigEntry<bool> Enabled;
        public static ConfigEntry<bool> DebugLogging;
        public static ConfigEntry<KeyboardShortcut> QuickThrowOverhand;
        public static ConfigEntry<KeyboardShortcut> QuickThrowUnderhand;
        internal static bool ForceLowThrow;
        private static bool _throwInProgress = false;

        private const string UIA_GUID = "com.cj.useFromAnywhere";

        public override void Load()
        {
            Log = base.Log;

            Enabled = Config.Bind(
                "Settings",
                "Enabled",
                true,
                "Enable fast grenade throw keybinds");

            DebugLogging = Config.Bind(
                "Settings",
                "Debug Logging",
                false,
                "Enable detailed debug logging to BepInEx/LogOutput.log — use when reporting bugs");

            QuickThrowOverhand = Config.Bind(
                "Keybinds",
                "Quick Throw (Overhand)",
                new KeyboardShortcut(KeyCode.G),
                "Press to instantly overhand throw your selected grenade");

            QuickThrowUnderhand = Config.Bind(
                "Keybinds",
                "Quick Throw (Underhand)",
                new KeyboardShortcut(KeyCode.H),
                "Press to instantly underhand throw your selected grenade");

            new ForceLowThrowPatch().Enable();
            new FlashbangThrowPositionPatch().Enable();

            if (IL2CPPChainloader.Instance.Plugins.ContainsKey(UIA_GUID))
            {
                Log.LogInfo("Use Items Anywhere detected — hooking into their grenade slot system.");
            }
            else
            {
                Log.LogInfo("Use Items Anywhere not detected — applying backpack grenade support.");
                new BackpackGrenadePatch().Enable();

                // paired with the patch above: the quick-slot only tracks rig and pockets, so the
                // slots we added need the icon resynced by hand
                new GrenadeRemovedRefreshPatch().Enable();
                new GrenadeAddedRefreshPatch().Enable();
            }

            AddComponent<QuickThrowInput>();

            Log.LogInfo("Fast Grenade Throw loaded.");
        }

        internal static void DebugLog(string message)
        {
            if (DebugLogging.Value)
                Log.LogInfo($"[FGT Debug] {message}");
        }

        internal static void CheckInput()
        {
            if (!Enabled.Value) return;

            var gameWorld = Singleton<GameWorld>.Instance;
            if (gameWorld == null) return;

            var player = gameWorld.MainPlayer;
            if (player == null || !player.IsYourPlayer) return;
            if (!player.HealthController.IsAlive) return;

            if (Input.GetKeyDown(QuickThrowOverhand.Value.MainKey))
                TryQuickThrow(player, lowThrow: false);
            else if (Input.GetKeyDown(QuickThrowUnderhand.Value.MainKey))
                TryQuickThrow(player, lowThrow: true);
        }

        private static void TryQuickThrow(Player player, bool lowThrow)
        {
            DebugLog($"Key pressed — lowThrow={lowThrow}, throwInProgress={_throwInProgress}, HandsController={player.HandsController?.GetType().Name ?? "null"}");

            if (_throwInProgress)
            {
                DebugLog("Blocked: throw already in progress.");
                return;
            }

            if (player.HandsController is Player.QuickGrenadeThrowHandsController)
            {
                DebugLog("Blocked: already in QuickGrenadeThrowHandsController.");
                return;
            }

            var grenadeItem = FindGrenade(player);
            if (grenadeItem == null)
            {
                Log.LogWarning("No grenade found in pockets or rig.");
                return;
            }

            if (player.HandsController?.Item == grenadeItem)
            {
                DebugLog("Blocked: grenade is already the active item in HandsController.");
                return;
            }

            ForceLowThrow = lowThrow;
            _throwInProgress = true;
            DebugLog($"Calling Proceed with grenade '{grenadeItem.LocalizedName()}' (templateId={grenadeItem.StringTemplateId})");

            player.Proceed(grenadeItem, delegate(Result<IQuickGrenadeThrowController> result)
            {
                if (result.Succeed)
                {
                    DebugLog("Proceed succeeded — waiting for throw callback.");
                    result.Value?.SetOnUsedCallback(delegate(Result<IQuickUseHandsController<ThrowWeap>> throwResult)
                    {
                        DebugLog($"Throw callback fired — success={throwResult.Succeed}{(throwResult.Succeed ? "" : $", error={throwResult.Error}")}");
                        ForceLowThrow = false;
                        _throwInProgress = false;
                        player.TrySetLastEquippedWeapon();
                        DebugLog("Throw complete — reverted to last weapon.");
                    });
                }
                else
                {
                    ForceLowThrow = false;
                    _throwInProgress = false;
                    Log.LogWarning($"Failed to proceed with quick throw: {result.Error}");
                    DebugLog($"Proceed failed: {result.Error}");
                    player.TrySetLastEquippedWeapon();
                }
            });
        }

        // Claymores looks this up by name on the plugin class and patches it to skip its own mines:
        // keep the name, the signature and the class
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ThrowWeap FindGrenade(Player player)
        {
            var list = InventoryExtension.GetThrowablePriorityGrenadesList(player.InventoryController);
            var grenade = list?.FirstOrDefault();
            DebugLog($"FindGrenade: found {list?.Count ?? 0} grenade(s), picking '{grenade?.LocalizedName() ?? "none"}' (templateId={grenade?.StringTemplateId ?? "null"})");
            return grenade;
        }
    }

    // BasePlugin isn't a MonoBehaviour, so the per-frame key check lives on its own component
    public class QuickThrowInput : MonoBehaviour
    {
        public QuickThrowInput(IntPtr pointer) : base(pointer)
        {
        }

        private void Update() => FastGrenadeThrowPlugin.CheckInput();
    }

    // only when Use Items Anywhere isn't installed, adds backpack to the grenade search
    internal sealed class BackpackGrenadePatch : ModulePatch
    {
        private static readonly EquipmentSlot[] SearchedSlots =
        {
            EquipmentSlot.TacticalVest,
            EquipmentSlot.Pockets,
            EquipmentSlot.ArmBand,
            EquipmentSlot.Backpack
        };

        protected override MethodBase GetTargetMethod() =>
            AccessTools.Method(typeof(InventoryExtension), nameof(InventoryExtension.GetThrowablePriorityGrenadesList));

        [PatchPrefix]
        private static bool Prefix(
            InventoryController inventoryController,
            ref Il2CppSystem.Collections.Generic.List<ThrowWeap> __result)
        {
            var equipment = inventoryController.Inventory.Equipment;

            __result = SearchedSlots
                .Select(slot => equipment.GetSlot(slot).ContainedItem)
                .OfType<CompoundItem>()
                .SelectMany(container => container.GetAllItems().ToManagedList())
                .OfType<ThrowWeap>()
                .Where(grenade => inventoryController.Examined(grenade))
                .OrderBy(grenade => grenade.ThrowType)
                .ToIl2CppList();

            return false;
        }
    }

    // The grenade quick-slot caches its own list and only refreshes it for grenades entering or
    // leaving the rig and pockets — Equipment.GrenadeThrowingSlots is hardcoded to those two. The
    // armband and backpack grenades BackpackGrenadePatch surfaces therefore never update the icon,
    // leaving it showing one that's already been thrown until the next throw puts something in hand.
    // Re-seed from the same priority list the throw itself picks from so the icon always names the
    // grenade that would actually come out next.
    internal static class GrenadeQuickSlot
    {
        internal static void Resync(FastAccessGrenadeItemView view, ItemEventArgs args)
        {
            try
            {
                if (!FastGrenadeThrowPlugin.Enabled.Value) return;
                if (args == null || args.Status != CommandStatus.Succeed) return;
                if (args.Item is not ThrowWeap) return;

                var controller = view.InventoryController;
                if (controller == null || controller.ID != args.OwnerId) return;

                var cached = view._sortedGrenadeList;
                if (cached == null) return;

                var fresh = InventoryExtension.GetThrowablePriorityGrenadesList(controller);
                if (fresh == null) return;

                cached.Clear();
                foreach (var grenade in fresh)
                    cached.Add(grenade);

                // only touch the icon when the answer actually changed, so ordinary rig throws
                // (which vanilla already handles) don't get rebuilt twice. == compares the game
                // objects; ReferenceEquals would only compare their wrappers
                var next = fresh.FirstOrDefault();
                if (view.TopPriorityGrenade == next) return;

                view.SetNewTopPriorityGrenade();
                FastGrenadeThrowPlugin.DebugLog(
                    $"Quick-slot resynced — {fresh.Count} grenade(s) left, now showing '{next?.LocalizedName() ?? "none"}'");
            }
            catch (Exception ex)
            {
                FastGrenadeThrowPlugin.Log.LogError($"Grenade quick-slot resync failed: {ex}");
            }
        }
    }

    internal sealed class GrenadeRemovedRefreshPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.Method(typeof(FastAccessGrenadeItemView), nameof(FastAccessGrenadeItemView.OnItemRemoved));

        [PatchPostfix]
        private static void Postfix(FastAccessGrenadeItemView __instance, RemoveItemEventArgs obj) =>
            GrenadeQuickSlot.Resync(__instance, obj);
    }

    internal sealed class GrenadeAddedRefreshPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.Method(typeof(FastAccessGrenadeItemView), nameof(FastAccessGrenadeItemView.OnItemAdded));

        [PatchPostfix]
        private static void Postfix(FastAccessGrenadeItemView __instance, AddItemEventArgs obj) =>
            GrenadeQuickSlot.Resync(__instance, obj);
    }

    internal sealed class ForceLowThrowPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.Method(typeof(Player.BaseGrenadeHandsController), nameof(Player.BaseGrenadeHandsController.Throw));

        [PatchPrefix]
        private static void Prefix(Player.BaseGrenadeHandsController __instance, ref bool low)
        {
            if (!FastGrenadeThrowPlugin.Enabled.Value) return;
            if (!FastGrenadeThrowPlugin.ForceLowThrow) return;
            if (__instance is not Player.QuickGrenadeThrowHandsController) return;

            var player = __instance._player;
            if (player != null && player.IsYourPlayer)
                low = true;
        }
    }

    internal sealed class FlashbangThrowPositionPatch : ModulePatch
    {
        private const string M7290_ID = "619256e5f8af2c1a4e1f5d92";

        protected override MethodBase GetTargetMethod() =>
            AccessTools.Method(typeof(Player.BaseGrenadeHandsController), nameof(Player.BaseGrenadeHandsController.FindThrowPosition));

        [PatchPostfix]
        private static void Postfix(Player.BaseGrenadeHandsController __instance, ref Vector3 __result)
        {
            if (!FastGrenadeThrowPlugin.Enabled.Value) return;
            if (__instance is not Player.QuickGrenadeThrowHandsController) return;

            var player = __instance._player;
            if (player == null || !player.IsYourPlayer) return;

            if (__instance.Item?.StringTemplateId == M7290_ID)
            {
                __result += player.Transform.up * 1.2f;
                __result += player.Transform.forward * 0.2f;
            }
        }
    }
}

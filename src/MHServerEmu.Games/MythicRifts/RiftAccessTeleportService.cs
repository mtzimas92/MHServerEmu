using System;
using Gazillion;
using MHServerEmu.Core.Memory;
using MHServerEmu.Games.AgeOfDoom;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Regions;

namespace MHServerEmu.Games.MythicRifts
{
    /// <summary>
    /// Map entries for rifts, Age of Doom and Omega content, and the Omega Trial access checks.
    /// </summary>
    public static class RiftAccessTeleportService
    {
        private const string AgeOfDoomEntryTargetPrototypeName = "Regions/Custom/AgeOfDoom/AgeOfDoomTarget.prototype";
        private static readonly PrototypeId MidtownPatrolTargetCosmicRef = (PrototypeId)10267419782939942783;
        private static readonly PrototypeId ICPPatrolTargetCosmicRef = (PrototypeId)1301013882718790217;
        private static readonly PrototypeId HightownPatrolTargetCosmicRef = (PrototypeId)3715467830624070844;
        private static readonly PrototypeId Tier3SuperheroicRef = (PrototypeId)586640101754933627;
        private static readonly PrototypeId Tier5Omega1Ref = (PrototypeId)424700179461639950;

        private const string AgeOfDoomWaypointPrototypeName = "Waypoints/Endgame/Challenges/AgeOfDoom/AgeOfDoomWP.prototype";

        /// <summary>
        /// Handles the Age of Doom entry in the waypoint (Challenges) list. Returns true when the waypoint was ours, so the caller skips the native warp.
        /// </summary>
        public static bool TryHandleAgeOfDoomWaypoint(Player player, PrototypeId waypointProtoRef)
        {
            if (player == null || waypointProtoRef == PrototypeId.Invalid)
                return false;

            if (waypointProtoRef != GameDatabase.GetPrototypeRefByName(AgeOfDoomWaypointPrototypeName))
                return false;

            if (AgeOfDoomGameMode.IsEnabled == false)
                return true;

            TeleportDialogPlayerToDedicatedAgeOfDoom(player.Game, player.DatabaseUniqueId);
            return true;
        }

        private const string RiftWaypointPath = "Waypoints/Endgame/Terminals/Rifts/";

        /// <summary>
        /// Handles the entries of the Rifts category in the Terminals tab. Returns true when the waypoint was ours.
        /// </summary>
        public static bool TryHandleRiftWaypoint(Player player, PrototypeId waypointProtoRef)
        {
            if (player == null || waypointProtoRef == PrototypeId.Invalid)
                return false;

            string beacon = GameDatabase.GetPrototypeName(waypointProtoRef) switch
            {
                RiftWaypointPath + "InfiniteRiftWP.prototype" => MythicRiftLauncherService.CosmicRiftBeaconPrototypeName,
                RiftWaypointPath + "OmegaRiftWP.prototype" => MythicRiftLauncherService.EndlessRiftBeaconPrototypeName,
                RiftWaypointPath + "BossGauntletWP.prototype" => MythicRiftLauncherService.BossGauntletRiftBeaconPrototypeName,
                _ => null
            };

            if (beacon == null)
                return false;

            player.Game.MythicRiftLauncherService.LaunchWithoutItem(player, beacon);
            return true;
        }

        private static void TeleportDialogPlayerToDedicatedAgeOfDoom(Game game, ulong playerGuid)
        {
            Player player = game.EntityManager.GetEntityByDbGuid<Player>(playerGuid);
            PrototypeId targetRef = GameDatabase.GetPrototypeRefByName(AgeOfDoomEntryTargetPrototypeName);
            if (player == null || targetRef == PrototypeId.Invalid)
                return;

            using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
            teleporter.Initialize(player, TeleportContextEnum.TeleportContext_Debug);
            teleporter.DifficultyTierRef = Tier3SuperheroicRef;
            teleporter.BypassRegionDifficultyConstraint = true;
            teleporter.BypassQueueRegionForRift = true;
            teleporter.ForcePrivateRegion = true;
            teleporter.TeleportToTarget(targetRef);
        }

        public static bool HasOmegaPatrolAccessForCurrentAvatar(Player player)
        {
            return HasOmegaPatrolAccess(player, player?.CurrentAvatar);
        }

        public static bool CanUseAvatarInCurrentOmegaPatrol(Player player, Avatar avatar)
        {
            Region region = player?.GetRegion();
            if (IsOmegaPatrolRegion(region) == false)
                return true;

            return HasOmegaPatrolAccess(player, avatar);
        }

        public static bool CanEnterOmegaPatrol(Player player, PrototypeId regionRef, PrototypeId difficultyTierRef)
        {
            if (difficultyTierRef != Tier5Omega1Ref || IsOmegaPatrolRegion(regionRef) == false)
                return true;

            return HasOmegaPatrolAccess(player, player?.CurrentAvatar);
        }

        public static bool CanEnterOmegaPatrol(Player player, Region region)
        {
            if (IsOmegaPatrolRegion(region) == false)
                return true;

            return HasOmegaPatrolAccess(player, player?.CurrentAvatar);
        }

        internal static bool IsOmegaPatrolRegion(Region region)
        {
            if (region == null || region.DifficultyTierRef != Tier5Omega1Ref)
                return false;

            return IsOmegaPatrolRegion(region.PrototypeDataRef);
        }

        private static bool IsOmegaPatrolRegion(PrototypeId regionRef)
        {
            return IsTargetRegion(MidtownPatrolTargetCosmicRef, regionRef)
                || IsTargetRegion(ICPPatrolTargetCosmicRef, regionRef)
                || IsTargetRegion(HightownPatrolTargetCosmicRef, regionRef)
                || Array.IndexOf(CustomOmegaRegions, GameDatabase.GetPrototypeName(regionRef)) >= 0;
        }

        // Custom regions and panel entries (patch.sip) that need the Omega Trial like the stock Omega patrols.
        private static readonly string[] CustomOmegaRegions =
        {
            "Regions/Custom/Panel/MidtownPatrolOmegaRegion.prototype",
            "Regions/Custom/Fimbulwinter/FimbulwinterRegion.prototype",
        };

        private static readonly string[] OmegaPatrolWaypoints =
        {
            "Waypoints/Endgame/Challenges/Custom/MidtownPatrolOmegaWP.prototype",
            "Waypoints/Endgame/Challenges/Custom/IndustryCityPatrolOmegaWP.prototype",
            "Waypoints/Endgame/Challenges/Custom/HightownPatrolOmegaWP.prototype",
            "Waypoints/Endgame/Challenges/Custom/FimbulwinterOmegaWP.prototype",
            "Waypoints/Endgame/Challenges/Custom/MuspelheimRaidOmegaWP.prototype",
            "Waypoints/Endgame/Challenges/Custom/LimboOmegaWP.prototype",
        };

        /// <summary>Shows the Omega patrol and raid entries to a hero who has passed the Omega Trial.</summary>
        public static void UnlockOmegaPatrolWaypoints(Player player)
        {
            if (HasOmegaPatrolAccess(player, player?.CurrentAvatar) == false)
                return;

            foreach (string name in OmegaPatrolWaypoints)
            {
                PrototypeId waypointRef = GameDatabase.GetPrototypeRefByName(name);
                if (waypointRef != PrototypeId.Invalid)
                    player.UnlockWaypoint(waypointRef);
            }
        }

        private static bool IsTargetRegion(PrototypeId targetRef, PrototypeId regionRef)
        {
            RegionConnectionTargetPrototype targetProto = targetRef.As<RegionConnectionTargetPrototype>();
            return targetProto != null && targetProto.Region == regionRef;
        }

        public static bool GrantOmegaPatrolAccessForCurrentAvatar(Player player)
        {
            Avatar avatar = player?.CurrentAvatar;
            if (avatar == null)
                return false;

            player.MythicRiftProgress.SetOmegaPatrolAccess(avatar);
            UnlockOmegaPatrolWaypoints(player);
            return player.MythicRiftProgress.HasOmegaPatrolAccess(avatar);
        }

        private static bool HasOmegaPatrolAccess(Player player, Avatar avatar)
        {
            return player?.MythicRiftProgress != null &&
                avatar != null &&
                player.MythicRiftProgress.HasOmegaPatrolAccess(avatar);
        }

    }
}

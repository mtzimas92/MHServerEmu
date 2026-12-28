using Gazillion;
using System.Text.Json;
using MHServerEmu.Core.Helpers;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Memory;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.LiveTuning;
using MHServerEmu.Games.GameData.Prototypes;

namespace MHServerEmu.Games.Regions
{
    /// <summary>
    /// Maps entries added to the Challenges waypoint list by the region builder (sipbuild/regiontool) to the start
    /// target of their custom region. The client only sends a warp request for waypoints whose destination it already
    /// knows, so these waypoints point at a stock target and the real destination is resolved here.
    /// Config: Data/Game/CustomRegions/CustomRegionWaypoints.json  { "waypoints": [ { "waypoint": "...", "target": "...", "difficulty": "..." } ] }
    /// "difficulty" is optional and replaces the one picked in the panel.
    /// "levelBand": true makes a band target resolve to the band's per-level region (only for entries that need it; regular patrols use the native waypoint path).
    /// "minDifficulty" is optional: a pick of Normal (Green) is raised to this tier.
    /// When the client sends a region that is one of the target region's AltRegions (the per-level region it picked for a band), that region is used instead of the band.
    /// </summary>
    public static class CustomRegionWaypoints
    {
        private const string RelativeConfigPath = "Game/CustomRegions/CustomRegionWaypoints.json";
        private static readonly Logger Logger = LogManager.CreateLogger();

        private static Dictionary<string, Entry> _map;

        private sealed class ConfigFile { public List<Entry> Waypoints { get; set; } = new(); }
        private sealed class Entry { public string Waypoint { get; set; } public string Target { get; set; } public string Difficulty { get; set; } public string MinDifficulty { get; set; } public bool LevelBand { get; set; } }

        private static Dictionary<string, Entry> GetMap()
        {
            if (_map != null) return _map;

            _map = new(StringComparer.OrdinalIgnoreCase);
            string path = Path.Combine(FileHelper.DataDirectory, RelativeConfigPath);
            if (File.Exists(path) == false) return _map;

            try
            {
                ConfigFile config = FileHelper.DeserializeJson<ConfigFile>(path, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (config?.Waypoints != null)
                    foreach (Entry e in config.Waypoints)
                        if (string.IsNullOrWhiteSpace(e?.Waypoint) == false && string.IsNullOrWhiteSpace(e.Target) == false)
                            _map[e.Waypoint.Trim()] = e;
                Logger.Info($"Loaded {_map.Count} custom region waypoint(s)");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to load {path}: {ex.Message}");
            }

            return _map;
        }

        /// <summary>Returns true when the waypoint belongs to a custom region (the caller must then skip the native warp).</summary>
        public static bool TryHandle(Player player, PrototypeId waypointProtoRef, PrototypeId difficultyProtoRef, PrototypeId regionOverrideProtoRef = PrototypeId.Invalid)
        {
            if (player == null || waypointProtoRef == PrototypeId.Invalid) return false;

            var map = GetMap();
            if (map.Count == 0) return false;

            if (map.TryGetValue(GameDatabase.GetPrototypeName(waypointProtoRef), out Entry entry) == false)
                return false;

            // The client hides an entry while its own region is turned off in live tuning. Refuse it here too.
            RegionPrototype entryRegionProto = waypointProtoRef.As<WaypointPrototype>()?.Destination.As<RegionConnectionTargetPrototype>()?.Region.As<RegionPrototype>();
            if (entryRegionProto != null && LiveTuningManager.GetLiveRegionTuningVar(entryRegionProto, RegionTuningVar.eRTV_Enabled) == 0f)
            {
                player.SendBannerMessage(GameDatabase.UIGlobalsPrototype.MessageRegionDisabledPortalFail);
                return true;
            }

            string targetName = entry.Target.Trim();
            if (string.IsNullOrWhiteSpace(entry.Difficulty) == false)
            {
                PrototypeId forcedRef = GameDatabase.GetPrototypeRefByName(entry.Difficulty.Trim());
                if (forcedRef == PrototypeId.Invalid)
                {
                    Logger.Warn($"[CustomRegion] unknown difficulty {entry.Difficulty}");
                    return true;
                }

                difficultyProtoRef = forcedRef;
            }

            if (string.IsNullOrWhiteSpace(entry.MinDifficulty) == false)
            {
                PrototypeId minRef = GameDatabase.GetPrototypeRefByName(entry.MinDifficulty.Trim());
                string pickedName = difficultyProtoRef != PrototypeId.Invalid ? GameDatabase.GetPrototypeName(difficultyProtoRef) : string.Empty;
                if (minRef != PrototypeId.Invalid && (difficultyProtoRef == PrototypeId.Invalid || pickedName.Contains("Tier1Normal")))
                    difficultyProtoRef = minRef;
            }

            PrototypeId targetRef = GameDatabase.GetPrototypeRefByName(targetName);
            Logger.Trace($"[CustomRegion] waypoint={GameDatabase.GetPrototypeName(waypointProtoRef)} target={targetName} resolved={targetRef != PrototypeId.Invalid} difficulty={GameDatabase.GetPrototypeName(difficultyProtoRef)}");
            if (targetRef == PrototypeId.Invalid) return true;

            using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
            teleporter.Initialize(player, TeleportContextEnum.TeleportContext_Waypoint);
            teleporter.DifficultyTierRef = difficultyProtoRef;
            teleporter.KeepRequestedDifficulty = string.IsNullOrWhiteSpace(entry.Difficulty) == false;

            // A band region is only a template: the client sends the per-level region it picked, which is one of the band's AltRegions.
            RegionConnectionTargetPrototype targetProto = targetRef.As<RegionConnectionTargetPrototype>();
            RegionPrototype targetRegionProto = targetProto?.Region.As<RegionPrototype>();
            RegionPrototype overrideRegionProto = regionOverrideProtoRef != PrototypeId.Invalid ? regionOverrideProtoRef.As<RegionPrototype>() : null;
            Logger.Trace($"[CustomRegion] region override={GameDatabase.GetPrototypeName(regionOverrideProtoRef)} targetRegion={GameDatabase.GetPrototypeName(targetProto?.Region ?? PrototypeId.Invalid)}");
            if (entry.LevelBand && targetProto != null && targetRegionProto != null && overrideRegionProto != null
                && overrideRegionProto != targetRegionProto && RegionPrototype.Equivalent(targetRegionProto, overrideRegionProto))
            {
                teleporter.TeleportToTarget(regionOverrideProtoRef, targetProto.Area, GameDatabase.GetDataRefByAsset(targetProto.Cell), targetProto.Entity);
                return true;
            }

            // The client's pick was a custom stub region, not a level region: choose the band's level region from the player's level (and Cosmic for Cosmic).
            if (entry.LevelBand && targetProto != null && targetRegionProto != null && targetRegionProto.AltRegions != null && targetRegionProto.AltRegions.Length > 0)
            {
                PrototypeId levelRegionRef = PickLevelRegion(player, targetRegionProto, GameDatabase.GetPrototypeName(difficultyProtoRef));
                if (levelRegionRef != PrototypeId.Invalid)
                {
                    Logger.Trace($"[CustomRegion] band {GameDatabase.GetPrototypeName(targetRegionProto.DataRef)} -> level region {GameDatabase.GetPrototypeName(levelRegionRef)}");
                    teleporter.TeleportToTarget(levelRegionRef, targetProto.Area, GameDatabase.GetDataRefByAsset(targetProto.Cell), targetProto.Entity);
                    return true;
                }
            }

            teleporter.TeleportToTarget(targetRef);
            return true;
        }

        /// <summary>The band's AltRegion for the player's level: the lowest level that covers it (the highest if none does); the Cosmic variant for Cosmic difficulty.</summary>
        private static PrototypeId PickLevelRegion(Player player, RegionPrototype bandProto, string difficultyName)
        {
            int level = player.CurrentAvatar?.CharacterLevel ?? 1;
            bool cosmic = difficultyName != null && (difficultyName.Contains("Superheroic") || difficultyName.Contains("Tier3"));

            PrototypeId best = PrototypeId.Invalid;
            int bestLevel = 0;
            bool bestIsCosmic = false;
            foreach (PrototypeId altRef in bandProto.AltRegions)
            {
                RegionPrototype alt = altRef.As<RegionPrototype>();
                if (alt == null) continue;

                bool altCosmic = GameDatabase.GetPrototypeName(altRef).Contains("Cosmic");
                if (altCosmic != cosmic && (altCosmic || cosmic == false)) continue;     // plain tiers use plain regions; Cosmic uses the Cosmic one when there is one

                bool covers = alt.Level >= level;
                bool bestCovers = bestLevel >= level;
                if (best == PrototypeId.Invalid || (covers && (bestCovers == false || alt.Level < bestLevel)) || (covers == false && bestCovers == false && alt.Level > bestLevel))
                {
                    best = altRef; bestLevel = alt.Level; bestIsCosmic = altCosmic;
                }
            }

            // Cosmic asked for but no Cosmic variant exists: fall back to the plain pick.
            if (best == PrototypeId.Invalid && cosmic)
                return PickLevelRegion(player, bandProto, string.Empty);

            return best;
        }
    }
}

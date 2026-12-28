using MHServerEmu.Commands.Attributes;
using MHServerEmu.Core.Network;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.MythicRifts;
using MHServerEmu.Games.Network;
using MHServerEmu.Games.Properties;

namespace MHServerEmu.Commands.Implementations
{
    [CommandGroup("commendations")]
    [CommandGroupDescription("Shows weekly commendation drop progress.")]
    [CommandGroupFlags(CommandGroupFlags.SingleCommand)]
    public class CommendationCommands : CommandGroup
    {
        [DefaultCommand]
        [CommandInvokerType(CommandInvokerType.Client)]
        public string Commendations(string[] @params, NetClient client)
        {
            Player player = ((PlayerConnection)client).Player;
            if (player == null)
                return "Player not found.";

            List<string> lines = new() { "Weekly commendation drops:" };

            foreach ((string displayName, string prototypeName) in MythicRiftManager.WeeklyCommendationChannels)
            {
                PrototypeId channelRef = GameDatabase.GetPrototypeRefByName(prototypeName);
                LootCooldownChannelCountPrototype channelProto = GameDatabase.GetPrototype<LootCooldownChannelCountPrototype>(channelRef);
                if (channelProto == null)
                {
                    lines.Add($"{displayName}: unavailable");
                    continue;
                }

                channelProto.UpdateCooldown(player, PrototypeId.Invalid);

                int count = player.Properties[PropertyEnum.LootCooldownCount, channelRef];
                int remaining = Math.Max(channelProto.MaxDrops - count, 0);
                lines.Add($"{displayName}: {count}/{channelProto.MaxDrops} ({remaining} remaining)");
            }

            return string.Join('\n', lines);
        }
    }
}

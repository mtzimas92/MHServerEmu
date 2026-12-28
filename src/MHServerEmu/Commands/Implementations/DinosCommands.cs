using MHServerEmu.Commands.Attributes;
using MHServerEmu.Core.Network;
using MHServerEmu.Core.System.Time;
using MHServerEmu.DatabaseAccess.Models;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Network;
using MHServerEmu.Games.Properties;

namespace MHServerEmu.Commands.Implementations
{
    [CommandGroup("dinos")]
    [CommandGroupDescription("Commands for Dinos Invade Manhattan event diagnostics.")]
    public class DinosCommands : CommandGroup
    {
        private const string CooldownChannelName = "Loot/Cooldowns/Channels/Custom/DinosBossCooldown.prototype";

        [Command("cooldown")]
        [CommandDescription("Shows when the Dinos final-boss once-daily loot cooldown expires.")]
        [CommandUsage("dinos cooldown")]
        [CommandUserLevel(AccountUserLevel.User)]
        [CommandInvokerType(CommandInvokerType.Client)]
        public string Cooldown(string[] @params, NetClient client)
        {
            PlayerConnection playerConnection = (PlayerConnection)client;
            Player player = playerConnection?.Player;
            if (player?.Game == null)
                return "Game or player not found.";

            PrototypeId channelRef = GameDatabase.GetPrototypeRefByName(CooldownChannelName);
            LootCooldownChannelTimePrototype channelProto = channelRef.As<LootCooldownChannelTimePrototype>();
            if (channelProto == null)
                return $"{CooldownChannelName} is missing. Is patch.sip installed?";

            TimeSpan cooldownDuration = TimeSpan.FromMinutes(channelProto.DurationMinutes);
            TimeSpan currentGameTime = player.Game.CurrentTime;
            List<string> lines = new()
            {
                $"Dinos final-boss once-daily loot cooldown ({FormatDuration(cooldownDuration)}):"
            };

            // The boss rewards are limited per account.
            TimeSpan cooldownEnd = (TimeSpan)player.Properties[PropertyEnum.LootCooldownTimeStartChannel, channelRef] + cooldownDuration;
            TimeSpan remaining = cooldownEnd - currentGameTime;
            lines.Add(remaining > TimeSpan.Zero
                ? $"ready=false | remaining={FormatDuration(remaining)} | expires={Clock.GameTimeToDateTime(cooldownEnd):yyyy-MM-dd HH:mm:ss} UTC"
                : "ready=true");

            CommandHelper.SendMessages(client, lines);
            return string.Empty;
        }

        private static string FormatDuration(TimeSpan duration)
        {
            if (duration <= TimeSpan.Zero)
                return "0s";

            if (duration.TotalDays >= 1)
                return $"{(int)duration.TotalDays}d {duration.Hours}h {duration.Minutes}m";

            if (duration.TotalHours >= 1)
                return $"{(int)duration.TotalHours}h {duration.Minutes}m";

            if (duration.TotalMinutes >= 1)
                return $"{(int)duration.TotalMinutes}m {duration.Seconds}s";

            return $"{duration.Seconds}s";
        }
    }
}

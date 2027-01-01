using MHServerEmu.Core.Memory;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Regions;

namespace MHServerEmu.Games.Missions.Actions
{
    public class MissionActionShowTeamSelectDialog : MissionAction
    {
        private readonly MissionActionShowTeamSelectDialogPrototype _proto;

        public MissionActionShowTeamSelectDialog(IMissionActionOwner owner, MissionActionPrototype prototype) : base(owner, prototype)
        {
            // CivilWarEventProgressionMissionPhase02
            _proto = prototype as MissionActionShowTeamSelectDialogPrototype;
        }

        public override void Run()
        {
            PublicEventPrototype eventProto = _proto.PublicEvent.As<PublicEventPrototype>();

            using var participantsHandle = ListPool<Player>.Get(out List<Player> participants);
            if (Mission.GetParticipants(participants))
            {
                foreach (Player player in participants)
                {
                    // Don't open the dialog in the middle of a fight
                    if (player.GetRegion()?.Behavior == RegionBehavior.Town)
                        player.ShowPublicEventTeamSelectDialog(eventProto);
                }
            }
        }
    }
}

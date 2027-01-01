using MHServerEmu.Core.Helpers;
using MHServerEmu.Core.Logging;
using MHServerEmu.Games.GameData.Prototypes;

namespace MHServerEmu.Games.GameData.LiveTuning
{
    /// <summary>
    /// Meta states that live tuning can switch on and off without a restart (Data/Game/EventMetaStates.json).
    /// Each state is paired with a mission or world entity: the state may run only while that prototype is enabled in live tuning.
    /// </summary>
    public static class EventMetaStates
    {
        private static readonly Logger Logger = LogManager.CreateLogger();
        private static readonly Dictionary<PrototypeId, PrototypeId> Switches = Load();

        public static IEnumerable<PrototypeId> States { get => Switches.Keys; }

        /// <summary>
        /// Returns <see langword="false"/> if the meta state has a switch and it is off. States without a switch are always allowed.
        /// </summary>
        public static bool IsAllowed(PrototypeId stateRef)
        {
            if (Switches.TryGetValue(stateRef, out PrototypeId switchRef) == false)
                return true;

            return GameDatabase.GetPrototype<Prototype>(switchRef) switch
            {
                MissionPrototype missionProto         => missionProto.IsLiveTuningEnabled(),
                WorldEntityPrototype worldEntityProto => worldEntityProto.IsLiveTuningEnabled(),
                _                                     => true,
            };
        }

        private static Dictionary<PrototypeId, PrototypeId> Load()
        {
            Dictionary<PrototypeId, PrototypeId> switches = new();

            string path = Path.Combine(FileHelper.DataDirectory, "Game", "EventMetaStates.json");
            if (File.Exists(path) == false)
                return switches;

            Dictionary<string, string> entries = FileHelper.DeserializeJson<Dictionary<string, string>>(path);
            if (entries == null)
                return switches;

            foreach ((string stateName, string switchName) in entries)
            {
                PrototypeId stateRef = GameDatabase.GetPrototypeRefByName(stateName);
                PrototypeId switchRef = GameDatabase.GetPrototypeRefByName(switchName);

                if (GameDatabase.GetPrototype<Prototype>(stateRef) is not MetaStatePrototype ||
                    GameDatabase.GetPrototype<Prototype>(switchRef) is not (MissionPrototype or WorldEntityPrototype))
                {
                    Logger.Warn($"Load(): Skipped {stateName} (switch {switchName})");
                    continue;
                }

                switches[stateRef] = switchRef;
            }

            Logger.Info($"Loaded {switches.Count} event meta states");
            return switches;
        }
    }
}

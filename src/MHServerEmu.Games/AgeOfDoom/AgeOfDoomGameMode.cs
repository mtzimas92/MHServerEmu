using Gazillion;
using System.Collections.Concurrent;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Memory;
using MHServerEmu.Core.VectorMath;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.Entities.Items;
using MHServerEmu.Games.Events;
using MHServerEmu.Games.Events.Templates;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Loot;
using MHServerEmu.Games.MetaGames;
using MHServerEmu.Games.MetaGames.GameModes;
using MHServerEmu.Games.Missions;
using MHServerEmu.Games.MythicRifts;
using MHServerEmu.Games.OmegaTierItems;
using MHServerEmu.Games.Properties;
using MHServerEmu.Games.Regions;
using MHServerEmu.Games.UI.Widgets;

namespace MHServerEmu.Games.AgeOfDoom;

public sealed class AgeOfDoomGameMode : MetaGameMode
{
    private const string FirstCompletionClaimId = "age-of-doom:first-completion";
    private const long LifetimeClaimPeriod = 0;
    private static readonly PrototypeId FallbackObjectiveWidgetRef = (PrototypeId)1488507445230442250;
    private static readonly HashSet<PrototypeId> NativeLokiMissionRefs = new()
    {
        (PrototypeId)7078023648787242956, // LokiPhase1Controller
        (PrototypeId)1811770737411497933  // LokiPhase2Controller
    };
    private static readonly HashSet<PrototypeId> NativeLokiBossRefs = new()
    {
        (PrototypeId)9321313401906992235,  // LokiPhase1
        (PrototypeId)1781616919301592172   // LokiPhase2
    };
    private enum Stage { Cinematic, Incursion, Council, MidtownDooms, DoomAssault, Complete, Failed }
    private enum DoomAssault { Solo, Red, Blue }
    private enum CinematicTransition { None, BeginIncursion, BeginCouncil, BeginMidtownDooms, Complete }

    private static readonly Logger Logger = LogManager.CreateLogger();
    private static readonly AgeOfDoomTuning Tuning = AgeOfDoomTuning.Load();
    private static readonly Dictionary<(ulong, ulong), RunState> Runs = new();
    private static readonly ConcurrentDictionary<string, PrototypeId[]> CompletionItemPoolCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly Event<EntityDeadGameEvent>.Action _entityDeadAction;
    private readonly Event<EntityEnteredWorldGameEvent>.Action _entityEnteredWorldAction;
    private readonly Event<CinematicFinishedGameEvent>.Action _cinematicFinishedAction;
    private readonly EventPointer<TickEvent> _tickEvent = new();
    private readonly EventPointer<TimeoutEvent> _timeoutEvent = new();
    private readonly EventPointer<CinematicTimeoutEvent> _cinematicTimeoutEvent = new();
    private readonly EventPointer<NativeLokiCleanupEvent> _nativeLokiCleanupEvent = new();
    private readonly HashSet<ulong> _pendingNativeLokiBossIds = new();
    private RunState _run;
    public static bool IsEnabled => Tuning.Enabled;
    private bool IsPlayableInstance => IsPlayableRegion(Region);

    public AgeOfDoomGameMode(MetaGame metaGame, MetaGameModePrototype proto) : base(metaGame, proto)
    {
        _entityDeadAction = OnEntityDead;
        _entityEnteredWorldAction = OnEntityEnteredWorld;
        _cinematicFinishedAction = OnCinematicFinished;
    }

    public static void TryAttachToRegion(Region region)
    {
        if (IsPlayableRegion(region) == false)
            return;

        PrototypeId metaGameRef = (PrototypeId)Tuning.MetaGamePrototypeId;
        foreach (ulong metaGameId in region.MetaGames)
        {
            MetaGame existing = region.Game.EntityManager.GetEntity<MetaGame>(metaGameId);
            if (existing?.PrototypeDataRef == metaGameRef)
                return;
        }

        using var settingsHandle = EntitySettingsPool.Get(out EntitySettings settings);
        settings.RegionId = region.Id;
        settings.EntityRef = metaGameRef;

        if (region.Game.EntityManager.CreateEntity(settings) == null)
            Logger.Warn($"[AgeOfDoom] Failed to attach the event shell to region 0x{region.Id:X}.");
    }

    public static bool ShouldReplace(MetaGame metaGame)
    {
        return metaGame != null &&
            metaGame.PrototypeDataRef == (PrototypeId)Tuning.MetaGamePrototypeId &&
            IsPlayableRegion(metaGame.Region);
    }

    public static bool TryHandleDeathRelease(Avatar avatar, DeathReleaseRequestType requestType)
    {
        if (avatar == null || requestType != DeathReleaseRequestType.Checkpoint)
            return false;

        Region region = avatar.Region;
        Player player = avatar.GetOwnerOfType<Player>();
        if (player == null || IsPlayableRegion(region) == false)
            return false;

        // A region transfer is already in flight (e.g. duplicate release request); don't start a
        // second one and don't fall through to the native path, which would also teleport.
        if (player.PlayerConnection == null || player.PlayerConnection.HasPendingRegionTransfer)
            return true;

        PrototypeId targetRef = GameDatabase.GetPrototypeRefByName(Tuning.RespawnTargetPrototype);
        RegionConnectionTargetPrototype targetProto = targetRef.As<RegionConnectionTargetPrototype>();
        if (targetProto == null)
        {
            Logger.Warn($"[AgeOfDoom] respawn target '{Tuning.RespawnTargetPrototype}' is invalid; falling back to native death release for {player}.");
            return false;
        }

        Vector3 position = Vector3.Zero;
        Orientation orientation = Orientation.Zero;
        PrototypeId cellRef = GameDatabase.GetDataRefByAsset(targetProto.Cell);
        if (region.FindTargetLocation(ref position, ref orientation, targetProto.Area, cellRef, targetProto.Entity) == false)
        {
            Logger.Warn($"[AgeOfDoom] respawn target location not found in region 0x{region.Id:X}; falling back to native death release for {player}.");
            return false;
        }

        position = RegionLocation.ProjectToFloor(region, position);

        using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
        teleporter.Initialize(player, TeleportContextEnum.TeleportContext_Resurrect);
        teleporter.DifficultyTierRef = region.DifficultyTierRef;
        return teleporter.TeleportToRegionLocation(region.Id, position);
    }

    private static bool IsPlayableRegion(Region region) =>
        Tuning.Enabled &&
        region != null &&
        region.PrototypeDataRef == (PrototypeId)Tuning.RegionPrototypeId &&
        region.DifficultyTierRef == (PrototypeId)Tuning.DifficultyTierPrototypeId &&
        region.Settings.ParentRegionId == 0;

    public override void OnActivate()
    {
        // The Loki region is also used for Rift reward rooms and story instances. Always
        // intercept the attached AoU shell, but activate Doom only for its standalone
        // Cosmic instance so native AoU logic cannot leak into those other uses.
        if (IsPlayableInstance == false)
            return;

        MetaGame.Properties[PropertyEnum.MetaGameIgnoreDeathLimits] = true;
        SuspendNativeLokiMissions();
        Region.EntityEnteredWorldEvent.RemoveAction(_entityEnteredWorldAction);
        Region.EntityEnteredWorldEvent.AddActionBack(_entityEnteredWorldAction);
        RemoveNativeLokiBosses();

        // Do not call the native mode activation. Its ApplyStates/EventHandler chain is the
        // Age of Ultron mission sequencer that this mode intentionally replaces.
        _startTime = Game.CurrentTime;
        var key = (Game.Id, MetaGame.Id);
        if (Runs.TryGetValue(key, out _run) && _run.Started)
        {
            // The mode was recreated for a run that is already going: reschedule its timeout.
            if (_run.TimerRunning)
            {
                _run.TimeRemaining -= Game.CurrentTime - _run.TimerResumedAt;
                _run.TimerRunning = false;
                ResumeRunTimer();
            }

            Region.EntityDeadEvent.RemoveAction(_entityDeadAction);
            Region.EntityDeadEvent.AddActionBack(_entityDeadAction);
            Region.CinematicFinishedEvent.RemoveAction(_cinematicFinishedAction);
            Region.CinematicFinishedEvent.AddActionBack(_cinematicFinishedAction);
            foreach (Player player in MetaGame.Players)
            {
                RegisterParticipant(player);
                SuppressNativeLokiMissions(player);
            }
            RefreshUI();
            if (_run.CurrentStage == Stage.Cinematic)
            {
                if (_run.CinematicStarted)
                    ScheduleCinematicTimeout();
                else
                    StartPendingCinematic();
            }
            ScheduleTick();
            return;
        }

        _run = new() { Started = true, CurrentStage = Stage.Cinematic, StartedAt = Game.CurrentTime };
        Runs[key] = _run;
        Region.EntityDeadEvent.AddActionBack(_entityDeadAction);
        Region.CinematicFinishedEvent.AddActionBack(_cinematicFinishedAction);
        foreach (Player player in MetaGame.Players)
        {
            RegisterParticipant(player);
            SuppressNativeLokiMissions(player);
        }
        LocaleStringId modeName = Tuning.ModeNameLocaleStringId != 0
            ? (LocaleStringId)Tuning.ModeNameLocaleStringId
            : Prototype.Name;
        SetModeText(modeName);
        LogRun("start", $"timeLimitMinutes={Tuning.TimeLimitMinutes}");
        BeginCinematicTransition(0, CinematicTransition.BeginIncursion);
        ScheduleTick();
    }

    public override void OnAddPlayer(Player player)
    {
        if (IsPlayableInstance == false)
            return;

        SuspendNativeLokiMissions();
        RemoveNativeLokiBosses();
        SuppressNativeLokiMissions(player);
        if (_run?.CurrentStage == Stage.Cinematic && _run.CinematicStarted == false)
            StartPendingCinematic();
        RefreshUI();
    }

    private void SuppressNativeLokiMissions(Player player)
    {
        if (player == null || IsPlayableInstance == false)
            return;

        SuppressNativeLokiMissions(player, Region?.MissionManager);
    }

    private void SuspendNativeLokiMissions()
    {
        MissionManager missionManager = Region?.MissionManager;
        if (missionManager == null)
            return;

        foreach (PrototypeId missionRef in NativeLokiMissionRefs)
        {
            Mission mission = missionManager.FindMissionByDataRef(missionRef);
            if (mission?.IsSuspended == false)
                mission.SetSuspendedState(true);
        }
    }

    private void RemoveNativeLokiBosses()
    {
        if (Region == null)
            return;

        Agent[] nativeLokiBosses = Region.Entities
            .OfType<Agent>()
            .Where(agent => NativeLokiBossRefs.Contains(agent.PrototypeDataRef))
            .ToArray();

        foreach (Agent nativeLoki in nativeLokiBosses)
        {
            if (nativeLoki.IsInWorld)
                nativeLoki.Destroy();
            else
                QueueNativeLokiBossCleanup(nativeLoki.Id);
        }
    }

    private void OnEntityEnteredWorld(in EntityEnteredWorldGameEvent evt)
    {
        if (evt.Entity is Agent agent && NativeLokiBossRefs.Contains(agent.PrototypeDataRef))
            QueueNativeLokiBossCleanup(agent.Id);

        if (_run == null || evt.Entity is not Avatar avatar)
            return;

        Player player = avatar.GetOwnerOfType<Player>();
        if (player == null)
            return;

        // Anyone who enters while the run is live is part of it, including a player coming back
        // from a respawn transfer. Entering after completion never makes a player a participant.
        if (_run.IsFinished == false)
        {
            RegisterParticipant(player);
            return;
        }

        // Late claim: a participant who was respawning (out of world) when the run completed is
        // paid as soon as their avatar re-enters the region. GrantCompletionRewards enforces
        // participation and RewardedPlayers prevents double payment.
        if (_run.CurrentStage == Stage.Complete)
            GrantCompletionRewards(player);
    }

    private void QueueNativeLokiBossCleanup(ulong entityId)
    {
        _pendingNativeLokiBossIds.Add(entityId);
        Schedule(_nativeLokiCleanupEvent, TimeSpan.Zero);
    }

    private void RemovePendingNativeLokiBosses()
    {
        if (_pendingNativeLokiBossIds.Count == 0)
            return;

        foreach (ulong entityId in _pendingNativeLokiBossIds.ToArray())
        {
            Agent nativeLoki = Game?.EntityManager?.GetEntity<Agent>(entityId);
            if (nativeLoki == null || nativeLoki.IsDestroyed)
            {
                _pendingNativeLokiBossIds.Remove(entityId);
                continue;
            }

            if (nativeLoki.IsInWorld && NativeLokiBossRefs.Contains(nativeLoki.PrototypeDataRef))
            {
                nativeLoki.Destroy();
                _pendingNativeLokiBossIds.Remove(entityId);
            }
        }

        if (_pendingNativeLokiBossIds.Count > 0)
            Schedule(_nativeLokiCleanupEvent, TimeSpan.FromMilliseconds(1));
    }

    private void ScheduledNativeLokiCleanup()
    {
        _nativeLokiCleanupEvent.Set(null);
        RemovePendingNativeLokiBosses();
    }

    private static void SuppressNativeLokiMissions(Player player, MissionManager missionManager)
    {
        if (player == null || missionManager == null)
            return;

        foreach (PrototypeId missionRef in NativeLokiMissionRefs)
        {
            Mission mission = missionManager.FindMissionByDataRef(missionRef);
            if (mission == null)
                continue;

            if (mission.IsSuspended == false)
                mission.SetSuspendedState(true);

            NetMessageMissionUpdate missionMessage = NetMessageMissionUpdate.CreateBuilder()
                .SetMissionPrototypeId((ulong)missionRef)
                .SetMissionState((uint)MissionState.Inactive)
                .SetSuppressNotification(true)
                .SetSuspendedState(true)
                .Build();
            player.SendMessage(missionMessage);

            foreach (MissionObjective objective in mission.Objectives)
            {
                NetMessageMissionObjectiveUpdate objectiveMessage = NetMessageMissionObjectiveUpdate.CreateBuilder()
                    .SetMissionPrototypeId((ulong)missionRef)
                    .SetObjectiveIndex(objective.PrototypeIndex)
                    .SetObjectiveState((uint)MissionObjectiveState.Invalid)
                    .SetCurrentCount(0)
                    .SetRequiredCount(0)
                    .SetFailCurrentCount(0)
                    .SetFailRequiredCount(0)
                    .SetSuppressNotification(true)
                    .SetSuspendedState(true)
                    .Build();
                player.SendMessage(objectiveMessage);
            }
        }
    }

    public override void OnDeactivate()
    {
        Region?.EntityDeadEvent.RemoveAction(_entityDeadAction);
        Region?.EntityEnteredWorldEvent.RemoveAction(_entityEnteredWorldAction);
        Region?.CinematicFinishedEvent.RemoveAction(_cinematicFinishedAction);
        Game?.GameEventScheduler?.CancelAllEvents(_pendingEvents);
        _pendingNativeLokiBossIds.Clear();
    }

    public override void OnDestroy()
    {
        Region?.EntityDeadEvent.RemoveAction(_entityDeadAction);
        Region?.EntityEnteredWorldEvent.RemoveAction(_entityEnteredWorldAction);
        Region?.CinematicFinishedEvent.RemoveAction(_cinematicFinishedAction);
        _pendingNativeLokiBossIds.Clear();
        Runs.Remove((Game.Id, MetaGame.Id));
        base.OnDestroy();
    }

    private void OnEntityDead(in EntityDeadGameEvent evt)
    {
        if (_run == null || _run.IsFinished || evt.Defender == null || _run.Entities.Remove(evt.Defender.Id) == false)
            return;

        if (_run.CurrentStage == Stage.DoomAssault && _run.DoomTargetSlots.Remove(evt.Defender.Id, out int slot))
            _run.CompletedDoomSlots.Add(slot);
        _run.Progress++;
        RefreshUI();
        if (_run.Progress >= _run.Required)
            AdvanceStage();
    }

    private void AdvanceStage()
    {
        if (_run.CurrentStage == Stage.DoomAssault)
        {
            if (_run.DoomPhaseIndex + 1 < Tuning.DoomPhasePrototypes.Count)
            {
                _run.DoomPhaseIndex++;
                _run.Progress = 0;
                _run.Entities.Clear();
                _run.DoomTargetSlots.Clear();
                _run.CompletedDoomSlots.Clear();
                SpawnCurrentDoomPhase();
            }
            else
            {
                switch (_run.StageAfterDoom)
                {
                    case Stage.Council:
                        BeginCinematicTransition(1, CinematicTransition.BeginCouncil);
                        break;
                    case Stage.MidtownDooms:
                        BeginCinematicTransition(2, CinematicTransition.BeginMidtownDooms);
                        break;
                    case Stage.Complete:
                        BeginCinematicTransition(3, CinematicTransition.Complete);
                        break;
                }
            }

            RefreshUI();
            return;
        }

        switch (_run.CurrentStage)
        {
            case Stage.Incursion:
                BeginDoomAssault(DoomAssault.Solo, Stage.Council);
                break;
            case Stage.Council:
                BeginDoomAssault(DoomAssault.Red, Stage.MidtownDooms);
                break;
            case Stage.MidtownDooms:
                BeginDoomAssault(DoomAssault.Blue, Stage.Complete);
                break;
        }

        RefreshUI();
    }

    private void BeginStage(Stage stage)
    {
        _run.Progress = 0;
        _run.Entities.Clear();

        switch (stage)
        {
            case Stage.Council:
                _run.CurrentStage = Stage.Council;
                _run.Required = Math.Max(1, Tuning.CouncilBosses);
                LogRun("stage", "stage=Council");
                SpawnCouncil();
                break;
            case Stage.MidtownDooms:
                _run.CurrentStage = Stage.MidtownDooms;
                _run.Required = Math.Max(1, Tuning.MidtownDoomBosses);
                LogRun("stage", "stage=MidtownDooms");
                SpawnMidtownDooms();
                break;
            case Stage.Complete:
                CompleteRun();
                break;
        }
    }

    private void BeginDoomAssault(DoomAssault assault, Stage stageAfterDoom)
    {
        _run.CurrentStage = Stage.DoomAssault;
        _run.StageAfterDoom = stageAfterDoom;
        _run.Assault = assault;
        _run.DoomPhaseIndex = 0;
        _run.Progress = 0;
        _run.Required = assault == DoomAssault.Solo ? 1 : 2;
        _run.Entities.Clear();
        _run.DoomTargetSlots.Clear();
        _run.CompletedDoomSlots.Clear();
        LogRun("stage", $"stage=DoomAssault assault={assault} next={stageAfterDoom}");
        SpawnCurrentDoomPhase();
    }

    private void BeginKillStage(int killsPerPlayer)
    {
        _run.CurrentStage = Stage.Incursion;
        _run.Required = Math.Max(1, killsPerPlayer * CountPlayers());
        LogRun("stage", $"stage=Incursion required={_run.Required}");
        SpawnWave();
        RefreshUI();
    }

    private void BeginCinematicTransition(int cinematicIndex, CinematicTransition transition)
    {
        _run.CurrentStage = Stage.Cinematic;
        _run.PendingTransition = transition;
        _run.PendingCinematicPlayers.Clear();
        _run.PendingCinematicRef = PrototypeId.Invalid;
        _run.CinematicStarted = false;
        _run.Progress = 0;
        _run.Required = 1;
        LogRun("stage", $"stage=Cinematic index={cinematicIndex} next={transition}");

        if (cinematicIndex < 0 || cinematicIndex >= Tuning.CinematicPrototypes.Count)
        {
            CompleteCinematicTransition();
            return;
        }

        string cinematicName = Tuning.CinematicPrototypes[cinematicIndex];
        PrototypeId cinematicRef = GameDatabase.GetPrototypeRefByName(cinematicName);
        if (cinematicRef.As<FullscreenMoviePrototype>() == null)
        {
            Logger.Warn($"[AgeOfDoom] invalid cinematic prototype '{cinematicName}'.");
            CompleteCinematicTransition();
            return;
        }

        _run.PendingCinematicRef = cinematicRef;
        StartPendingCinematic();
    }

    private void StartPendingCinematic()
    {
        if (_run?.CurrentStage != Stage.Cinematic || _run.CinematicStarted ||
            _run.PendingCinematicRef == PrototypeId.Invalid)
            return;

        foreach (Player player in MetaGame.Players)
        {
            if (player?.CurrentAvatar?.IsInWorld != true || player.CurrentAvatar.Region != Region)
                continue;

            _run.PendingCinematicPlayers.Add(player.Id);
            player.QueueFullscreenMovie(_run.PendingCinematicRef);
        }

        if (_run.PendingCinematicPlayers.Count == 0)
            return;

        _run.CinematicStarted = true;
        ScheduleCinematicTimeout();
    }

    private void OnCinematicFinished(in CinematicFinishedGameEvent evt)
    {
        if (_run?.CurrentStage != Stage.Cinematic || evt.MovieRef != _run.PendingCinematicRef || evt.Player == null)
            return;

        if (_run.PendingCinematicPlayers.Remove(evt.Player.Id) && _run.PendingCinematicPlayers.Count == 0)
            CompleteCinematicTransition();
    }

    private void CompleteCinematicTransition()
    {
        if (_run == null || _run.CurrentStage != Stage.Cinematic)
            return;

        if (_cinematicTimeoutEvent.IsValid)
            Game?.GameEventScheduler?.CancelEvent(_cinematicTimeoutEvent);

        CinematicTransition transition = _run.PendingTransition;
        _run.PendingTransition = CinematicTransition.None;
        _run.PendingCinematicRef = PrototypeId.Invalid;
        _run.CinematicStarted = false;
        _run.PendingCinematicPlayers.Clear();

        switch (transition)
        {
            case CinematicTransition.BeginIncursion:
                StartRunTimer();
                BeginKillStage(Tuning.IncursionKillsPerPlayer);
                break;
            case CinematicTransition.BeginCouncil:
                BeginStage(Stage.Council);
                break;
            case CinematicTransition.BeginMidtownDooms:
                BeginStage(Stage.MidtownDooms);
                break;
            case CinematicTransition.Complete:
                CompleteRun();
                break;
        }
    }

    private void StartRunTimer()
    {
        if (_run.TimerStarted || Tuning.TimeLimitMinutes <= 0)
            return;

        _run.TimerStarted = true;
        _run.TimeRemaining = TimeSpan.FromMinutes(Tuning.TimeLimitMinutes);
        ResumeRunTimer();
    }

    private void ResumeRunTimer()
    {
        if (_run == null || _run.TimerStarted == false || _run.TimerRunning || _run.IsFinished)
            return;

        if (_run.TimeRemaining < TimeSpan.FromSeconds(1))
            _run.TimeRemaining = TimeSpan.FromSeconds(1);

        _run.TimerRunning = true;
        _run.TimerResumedAt = Game.CurrentTime;
        SendStartPvPTimer(_run.TimeRemaining, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        Schedule(_timeoutEvent, _run.TimeRemaining);
    }

    private void PauseRunTimer()
    {
        if (_run == null || _run.TimerRunning == false)
            return;

        _run.TimeRemaining -= Game.CurrentTime - _run.TimerResumedAt;
        _run.TimerRunning = false;
        if (_timeoutEvent.IsValid)
            Game?.GameEventScheduler?.CancelEvent(_timeoutEvent);
        SendStopPvPTimer();
    }

    private void OnRunTimeout()
    {
        _timeoutEvent.Set(null);
        if (_run == null || _run.IsFinished)
            return;

        // A run whose final cutscene has started is not failed; it completes when the cutscene ends.
        if (_run.CurrentStage == Stage.Cinematic && _run.PendingTransition == CinematicTransition.Complete)
        {
            _run.TimerRunning = false;
            _run.TimeRemaining = TimeSpan.Zero;
            LogRun("timeout-ignored", "reason=final-cutscene");
            return;
        }

        _run.TimerRunning = false;
        _run.TimeRemaining = TimeSpan.Zero;
        LogRun("timeout", $"stage={_run.CurrentStage} progress={_run.Progress}/{_run.Required}");
        foreach (Player player in MetaGame.Players)
            Game.ChatManager?.SendChatFromCustomSystem(player,
                $"[Age of Doom] Time is up ({Tuning.TimeLimitMinutes} minutes). The run has failed and no rewards will be granted.", showSender: false);
        FailRun();
    }

    private void ScheduleCinematicTimeout() =>
        Schedule(_cinematicTimeoutEvent, TimeSpan.FromSeconds(Math.Max(1, Tuning.CinematicTimeoutSeconds)));

    private void ScheduledCinematicTimeout()
    {
        _cinematicTimeoutEvent.Set(null);
        CompleteCinematicTransition();
    }

    private void ScheduledTick()
    {
        _tickEvent.Set(null);
        if (_run == null || _run.IsFinished) return;

        _run.Entities.RemoveWhere(id =>
        {
            if (Game.EntityManager.GetEntity<WorldEntity>(id) != null)
                return false;
            _run.DoomTargetSlots.Remove(id);
            return true;
        });
        if (_run.CurrentStage == Stage.Cinematic)
        {
            if (_run.CinematicStarted == false)
                StartPendingCinematic();
            _run.PendingCinematicPlayers.RemoveWhere(id =>
            {
                Player player = Game.EntityManager.GetEntity<Player>(id);
                return player?.CurrentAvatar?.IsInWorld != true || player.CurrentAvatar.Region != Region;
            });
            if (_run.CinematicStarted && _run.PendingCinematicPlayers.Count == 0)
                CompleteCinematicTransition();
            if (_run.CurrentStage == Stage.Cinematic)
            {
                ScheduleTick();
                return;
            }
        }
        if (_run.CurrentStage == Stage.DoomAssault)
        {
            SpawnCurrentDoomPhase();
            EnsureDoomTargets();
        }

        if (_run.CurrentStage == Stage.Incursion)
        {
            int cap = Math.Max(3, Tuning.MaximumLivingEnemiesPerPlayer * CountPlayers());
            if (_run.Entities.Count < cap) SpawnWave();
        }
        else if (_run.Entities.Count == 0)
        {
            if (_run.CurrentStage == Stage.Council) SpawnCouncil();
            if (_run.CurrentStage == Stage.MidtownDooms) SpawnMidtownDooms();
        }
        ScheduleTick();
    }

    private void SpawnWave()
    {
        IReadOnlyList<string> pool = Tuning.MinionPrototypes;
        int count = CountPlayers() * 4;
        for (int i = 0; i < count && _run.Progress + _run.Entities.Count < _run.Required; i++) SpawnRandom(pool);
    }

    private void SpawnCouncil()
    {
        int missing = Math.Max(0, _run.Required - _run.Progress - _run.Entities.Count);
        for (int i = 0; i < missing; i++) SpawnRandom(Tuning.CouncilBossPrototypes);
    }

    private void SpawnMidtownDooms()
    {
        int missing = Math.Max(0, _run.Required - _run.Progress - _run.Entities.Count);
        for (int i = 0; i < missing; i++) SpawnAgent(Tuning.MidtownDoomPrototype);
    }

    private void SpawnCurrentDoomPhase()
    {
        if (_run.DoomPhaseIndex >= Tuning.DoomPhasePrototypes.Count)
        {
            BeginStage(_run.StageAfterDoom);
            return;
        }

        for (int slot = 0; slot < _run.Required; slot++)
        {
            if (_run.CompletedDoomSlots.Contains(slot) || _run.DoomTargetSlots.ContainsValue(slot))
                continue;

            string prototype = slot == 0
                ? Tuning.DoomPhasePrototypes[_run.DoomPhaseIndex]
                : Tuning.DoomPhasePrototypes[_run.Assault == DoomAssault.Red ? 1 : 2];
            SpawnAgent(prototype, slot);
        }
    }

    private void SpawnRandom(IReadOnlyList<string> pool)
    {
        if (pool?.Count > 0) SpawnAgent(pool[Game.Random.Next(0, pool.Count)]);
    }

    private readonly HashSet<string> _spawnFailureWarned = new();

    private bool SpawnAgent(string name, int doomSlot = -1)
    {
        AgentPrototype proto = GameDatabase.GetPrototypeRefByName(name).As<AgentPrototype>();
        if (proto == null)
        {
            // Bad prototype name in the config: warn once per prototype instead of every tick.
            if (_spawnFailureWarned.Add(name))
                Logger.Warn($"[AgeOfDoom] spawn-failed prototype={name} reason=prototype-not-found");
            return false;
        }

        // No avatar is in the world (everyone is loading, respawning or gone), so there is nothing to spawn around.
        Avatar anchor = GetRandomAvatar();
        if (anchor == null)
            return false;

        Bounds spawnBounds = new();
        spawnBounds.InitializeFromPrototype(proto.Bounds);
        spawnBounds.Center = anchor.RegionLocation.Position;
        PositionCheckFlags positionFlags = PositionCheckFlags.CanBeBlockedEntity | PositionCheckFlags.CanPathTo;
        if (Region.ChooseRandomPositionNearPoint(
                ref spawnBounds,
                anchor.Locomotor.PathFlags,
                positionFlags,
                BlockingCheckFlags.CheckSpawns,
                Tuning.SpawnRadius * 0.35f,
                Tuning.SpawnRadius,
                out Vector3 position,
                maxPositionTests: 64) == false)
        {
            return false;
        }

        Cell cell = Region.GetCellAtPosition(position);
        if (cell == null)
            return false;

        position = RegionLocation.ProjectToFloor(Region, cell, position);
        if (proto.Bounds != null)
            position.Z += proto.Bounds.GetBoundHalfHeight();

        using var settingsHandle = EntitySettingsPool.Get(out EntitySettings settings);
        settings.EntityRef = proto.DataRef;
        settings.RegionId = Region.Id;
        settings.Cell = cell;
        settings.Position = position;
        settings.Orientation = Orientation.FromDeltaVector2D(anchor.RegionLocation.Position - position);
        settings.IsPopulation = true;
        using var propsHandle = PropertyCollectionPool.Get(out PropertyCollection props);
        int level = cell.Area.GetCharacterLevel(proto);
        props[PropertyEnum.CharacterLevel] = level;
        props[PropertyEnum.CombatLevel] = level;
        props[PropertyEnum.DifficultyTier] = Region.DifficultyTierRef;
        props[PropertyEnum.Rank] = proto.Rank?.DataRef ?? PrototypeId.Invalid;
        props[PropertyEnum.MissionXEncounterHostilityOk] = true;
        settings.Properties = props;

        Agent agent = Game.EntityManager.CreateEntity(settings) as Agent;
        if (agent?.IsInWorld != true)
        {
            agent?.Destroy();
            return false;
        }
        _run.Entities.Add(agent.Id);
        if (doomSlot >= 0)
            _run.DoomTargetSlots.Add(agent.Id, doomSlot);
        MythicRiftStandaloneBossFixups.Apply(agent, allowMissingAffixSettingsFallback: true);
        if (_run.CurrentStage is Stage.DoomAssault or Stage.MidtownDooms or Stage.Council)
            AssignNearestAvatarTarget(agent);
        MetaGame.DiscoverEntity(agent);
        return true;
    }

    private void EnsureDoomTargets()
    {
        foreach (ulong entityId in _run.Entities)
        {
            Agent doom = Game.EntityManager.GetEntity<Agent>(entityId);
            if (doom?.IsInWorld == true && doom.IsDead == false && doom.AIController?.TargetEntity == null)
                AssignNearestAvatarTarget(doom);
        }
    }

    private void AssignNearestAvatarTarget(Agent agent)
    {
        Avatar nearest = null;
        float nearestDistanceSq = float.MaxValue;
        foreach (Player player in MetaGame.Players)
        {
            Avatar avatar = player?.CurrentAvatar;
            if (avatar?.IsInWorld != true || avatar.IsDead)
                continue;

            float distanceSq = Vector3.DistanceSquared(agent.RegionLocation.Position, avatar.RegionLocation.Position);
            if (distanceSq >= nearestDistanceSq)
                continue;

            nearest = avatar;
            nearestDistanceSq = distanceSq;
        }

        if (nearest == null)
            return;

        agent.SetDormant(false);
        agent.AIController?.SetTargetEntity(nearest);
    }

    private void CompleteRun()
    {
        if (_run == null || _run.IsFinished)
            return;

        _run.CurrentStage = Stage.Complete;
        LogRun("complete", "");
        RefreshUI();
        foreach (Player player in MetaGame.Players)
        {
            RegisterParticipant(player);
            player.OnScoringEvent(new(ScoringEventType.MetaGameModeComplete, Prototype));
            GrantCompletionRewards(player);
        }
    }

    private void RegisterParticipant(Player player)
    {
        if (player != null)
            _run?.ParticipantIds.Add(player.DatabaseUniqueId);
    }

    private void GrantCompletionRewards(Player player)
    {
        Avatar avatar = player?.CurrentAvatar;
        if (avatar?.IsInWorld != true || avatar.Region != Region ||
            _run.ParticipantIds.Contains(player.DatabaseUniqueId) == false ||
            _run.RewardedPlayers.Add(player.DatabaseUniqueId) == false)
            return;

        bool isFirstCompletion = player.OmegaContentRewardProgress.GetClaimedAmount(FirstCompletionClaimId, LifetimeClaimPeriod) == 0;
        int groundRecipientId = 1;
        List<string> granted = new();
        foreach (AgeOfDoomCompletionRewardTuning reward in Tuning.CompletionRewards)
        {
            if (reward?.Enabled != true)
                continue;

            float chancePercent = isFirstCompletion && reward.FirstCompletionChancePercent.HasValue
                ? reward.FirstCompletionChancePercent.Value
                : reward.ChancePercent;
            if (Game.Random.NextFloat() * 100f >= chancePercent)
                continue;

            if (string.IsNullOrWhiteSpace(reward.LootTablePrototype) == false)
            {
                GrantCompletionLootTable(player, avatar, reward, ref groundRecipientId);
                granted.Add(reward.Id);
                continue;
            }

            if (string.IsNullOrWhiteSpace(reward.ItemPrototype) == false || reward.ItemPrototypeDirectoryPrefixes.Count > 0)
                granted.Add(GrantCompletionItem(player, avatar, reward, ref groundRecipientId) ? reward.Id : $"{reward.Id}:FAILED");
        }

        LogRun("reward", $"player={player.GetName()} firstCompletion={isFirstCompletion} granted=[{string.Join(",", granted)}]");

        if (isFirstCompletion)
            player.OmegaContentRewardProgress.AddClaimedAmount(FirstCompletionClaimId, LifetimeClaimPeriod, 1);
    }

    private void GrantCompletionLootTable(
        Player player,
        Avatar avatar,
        AgeOfDoomCompletionRewardTuning reward,
        ref int groundRecipientId)
    {
        PrototypeId lootTableRef = GameDatabase.GetPrototypeRefByName(reward.LootTablePrototype);
        if (lootTableRef.As<LootTablePrototype>() == null)
        {
            Logger.Warn($"[AgeOfDoom] completion reward '{reward.Id}' has invalid loot table '{reward.LootTablePrototype}'.");
            return;
        }

        int itemLevel = reward.ItemLevel > 0 ? reward.ItemLevel : avatar.CharacterLevel;
        for (int roll = 0; roll < reward.Rolls; roll++)
        {
            using var inputSettingsHandle = LootInputSettingsPool.Get(out LootInputSettings inputSettings);
            inputSettings.Initialize(LootContext.Drop, player, avatar, itemLevel);
            if (reward.Delivery == "inventory")
                Game.LootManager.GiveLootFromTable(lootTableRef, inputSettings);
            else
                Game.LootManager.SpawnLootFromTable(lootTableRef, inputSettings, groundRecipientId++);
        }
    }

    private bool GrantCompletionItem(
        Player player,
        Avatar avatar,
        AgeOfDoomCompletionRewardTuning reward,
        ref int groundRecipientId)
    {
        PrototypeId itemRef = ResolveCompletionItemPrototype(reward);
        ItemPrototype itemProto = itemRef.As<ItemPrototype>();
        if (itemProto == null)
        {
            Logger.Warn($"[AgeOfDoom] completion reward '{reward.Id}' has no valid item candidates.");
            return false;
        }

        PrototypeId rarityRef = string.IsNullOrWhiteSpace(reward.RarityPrototype)
            ? PrototypeId.Invalid
            : GameDatabase.GetPrototypeRefByName(reward.RarityPrototype);
        if (string.IsNullOrWhiteSpace(reward.RarityPrototype) == false && rarityRef == PrototypeId.Invalid)
        {
            Logger.Warn($"[AgeOfDoom] completion reward '{reward.Id}' has invalid rarity '{reward.RarityPrototype}'.");
            return false;
        }

        int itemLevel = reward.ItemLevel > 0 ? reward.ItemLevel : avatar.CharacterLevel;
        int maximumStack = Math.Max(itemProto.StackSettings?.MaxStacks ?? 1, 1);
        int remaining = reward.Quantity;
        using var summaryHandle = LootResultSummaryPool.Get(out LootResultSummary summary);
        while (remaining > 0)
        {
            ItemSpec itemSpec = rarityRef != PrototypeId.Invalid
                ? OmegaTierItemFactory.CreateItemSpec(Game, itemRef, rarityRef, reward.ResolvedLootContext, player, itemLevel)
                : Game.LootManager.CreateItemSpec(itemRef, reward.ResolvedLootContext, player, itemLevel);
            if (itemSpec == null)
            {
                Logger.Warn($"[AgeOfDoom] completion reward '{reward.Id}' failed to create item '{itemRef.GetName()}' (lootContext={reward.ResolvedLootContext}).");
                return false;
            }

            itemSpec.StackCount = Math.Min(remaining, maximumStack);
            remaining -= itemSpec.StackCount;
            summary.Add(new LootResult(itemSpec));
        }

        if (reward.Delivery == "inventory")
        {
            Game.LootManager.GiveLootFromSummary(summary, player, PrototypeId.Invalid);
            return true;
        }

        using var inputSettingsHandle = LootInputSettingsPool.Get(out LootInputSettings inputSettings);
        inputSettings.Initialize(LootContext.Drop, player, avatar, itemLevel);
        Game.LootManager.SpawnLootFromSummary(summary, inputSettings, groundRecipientId++);
    
        return true;
    }

    private PrototypeId ResolveCompletionItemPrototype(AgeOfDoomCompletionRewardTuning reward)
    {
        if (string.IsNullOrWhiteSpace(reward.ItemPrototype) == false)
            return GameDatabase.GetPrototypeRefByName(reward.ItemPrototype);

        if (reward.ItemPrototypeDirectoryPrefixes.Count == 0)
            return PrototypeId.Invalid;

        string cacheKey = string.IsNullOrWhiteSpace(reward.Id)
            ? string.Join('|', reward.ItemPrototypeDirectoryPrefixes)
            : reward.Id;
        PrototypeId[] candidates = CompletionItemPoolCache.GetOrAdd(cacheKey, _ => BuildCompletionItemPool(reward));
        return candidates.Length == 0
            ? PrototypeId.Invalid
            : candidates[Game.Random.Next(0, candidates.Length)];
    }

    private static PrototypeId[] BuildCompletionItemPool(AgeOfDoomCompletionRewardTuning reward)
    {
        HashSet<string> excluded = new(reward.ExcludedItemPrototypes, StringComparer.OrdinalIgnoreCase);
        List<PrototypeId> candidates = new();

        foreach (PrototypeId costumeRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<CostumePrototype>(PrototypeIterateFlags.NoAbstract))
        {
            string prototypeName = GameDatabase.GetPrototypeName(costumeRef);
            if (string.IsNullOrWhiteSpace(prototypeName) || excluded.Contains(prototypeName))
                continue;
            if (reward.ItemPrototypeDirectoryPrefixes.Any(prefix => prototypeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) == false)
                continue;

            CostumePrototype costume = costumeRef.As<CostumePrototype>();
            if (costume == null || reward.RequireLiveDesignState && costume.DesignState != DesignWorkflowState.Live)
                continue;

            candidates.Add(costumeRef);
        }

        return candidates.ToArray();
    }

    private void FailRun()
    {
        if (_run == null || _run.IsFinished) return;
        _run.CurrentStage = Stage.Failed;
        PauseRunTimer();
        foreach (ulong id in _run.Entities) Game.EntityManager.GetEntity<WorldEntity>(id)?.Destroy();
        _run.Entities.Clear();
        RefreshUI();
    }

    private void LogRun(string runEvent, string details)
    {
        if (_run == null)
            return;

        List<string> names = new();
        foreach (Player player in MetaGame.Players)
            if (player != null) names.Add(player.GetName());

        TimeSpan elapsed = Game.CurrentTime - _run.StartedAt;
        TimeSpan timeLeft = _run.TimerRunning ? _run.TimeRemaining - (Game.CurrentTime - _run.TimerResumedAt) : _run.TimeRemaining;
        Logger.Info($"[AgeOfDoom] run=0x{Region?.Id:X} event={runEvent} players=[{string.Join(",", names)}] " +
            $"elapsed={(int)elapsed.TotalMinutes}m{elapsed.Seconds:D2}s timeLeft={(int)timeLeft.TotalMinutes}m{timeLeft.Seconds:D2}s {details}".TrimEnd());
    }

    private Avatar GetRandomAvatar()
    {
        using var handle = ListPool<Avatar>.Get(out List<Avatar> avatars);
        foreach (Player player in MetaGame.Players)
            if (player?.CurrentAvatar?.IsInWorld == true) avatars.Add(player.CurrentAvatar);
        return avatars.Count > 0 ? avatars[Game.Random.Next(0, avatars.Count)] : null;
    }

    private int CountPlayers()
    {
        int count = 0;
        foreach (Player player in MetaGame.Players)
            if (player?.CurrentAvatar?.IsInWorld == true) count++;
        return Math.Max(1, count);
    }

    private void RefreshUI()
    {
        if (_run == null) return;
        PrototypeId widgetRef = GameDatabase.GetPrototypeRefByName(Tuning.ObjectiveWidgetPrototype);
        if (widgetRef == PrototypeId.Invalid)
            widgetRef = FallbackObjectiveWidgetRef;
        MetaGame.GetWidget<UIWidgetGenericFraction>(widgetRef)?.SetCount(_run.Progress, Math.Max(1, _run.Required));
    }

    private void ScheduleTick() => Schedule(_tickEvent, TimeSpan.FromSeconds(Math.Max(1, Tuning.SpawnIntervalSeconds)));

    private void Schedule<T>(EventPointer<T> pointer, TimeSpan delay) where T : CallMethodEvent<AgeOfDoomGameMode>, new()
    {
        if (pointer.IsValid || Game?.GameEventScheduler == null) return;
        Game.GameEventScheduler.ScheduleEvent(pointer, delay, _pendingEvents);
        pointer.Get().Initialize(this);
    }

    private sealed class RunState
    {
        public bool Started;
        public bool TimerStarted;
        public bool TimerRunning;
        public TimeSpan TimeRemaining;
        public TimeSpan TimerResumedAt;
        public TimeSpan StartedAt;
        public Stage CurrentStage;
        public int Progress;
        public int Required;
        public int DoomPhaseIndex;
        public DoomAssault Assault;
        public Stage StageAfterDoom;
        public CinematicTransition PendingTransition;
        public PrototypeId PendingCinematicRef;
        public bool CinematicStarted;
        public readonly HashSet<ulong> PendingCinematicPlayers = new();
        public readonly HashSet<ulong> Entities = new();
        public readonly Dictionary<ulong, int> DoomTargetSlots = new();
        public readonly HashSet<int> CompletedDoomSlots = new();
        public readonly HashSet<ulong> ParticipantIds = new();
        public readonly HashSet<ulong> RewardedPlayers = new();
        public bool IsFinished => CurrentStage is Stage.Complete or Stage.Failed;
    }

    public sealed class TickEvent : CallMethodEvent<AgeOfDoomGameMode>
    {
        protected override CallbackDelegate GetCallback() => mode => mode.ScheduledTick();
    }

    public sealed class TimeoutEvent : CallMethodEvent<AgeOfDoomGameMode>
    {
        protected override CallbackDelegate GetCallback() => mode => mode.OnRunTimeout();
    }

    public sealed class CinematicTimeoutEvent : CallMethodEvent<AgeOfDoomGameMode>
    {
        protected override CallbackDelegate GetCallback() => mode => mode.ScheduledCinematicTimeout();
    }

    public sealed class NativeLokiCleanupEvent : CallMethodEvent<AgeOfDoomGameMode>
    {
        protected override CallbackDelegate GetCallback() => mode => mode.ScheduledNativeLokiCleanup();
    }
}
